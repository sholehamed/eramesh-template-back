using System.Data.Common;
using Dapper;
using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.MediaProcessing;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.Identity.Web.Util;
using OpenIddict.Abstractions;
using Server.Media;
using SkiaSharp;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Avatar_cleanup_reclaims_only_aged_terminal_unreferenced_media_in_bounded_batches()
    {
        var identityDatabase = CreateDisposableDatabase();
        var mediaDatabase = CreateDisposableDatabase();
        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>();
        identityDatabase.ConfigureContext(identityOptions, "Identity", typeof(IdentityDbContext),
            typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        identityOptions.UseOpenIddict();
        var tenant = new Tenant(Guid.NewGuid(), null, "Cleanup workspace", "cleanup-own", "cleanup-own.test") { IsActive = true };
        var other = new Tenant(Guid.NewGuid(), null, "Other workspace", "cleanup-other", "cleanup-other.test") { IsActive = true };
        var actor = new User(Guid.NewGuid(), tenant.Id, "cleanup.member", null, "Test", "Member", UserType.Tenant)
        { NormalizedUserName = "CLEANUP.MEMBER", PasswordHash = "fixture" };
        var foreign = new User(Guid.NewGuid(), other.Id, "cleanup.foreign", null, "Test", "Foreign", UserType.Tenant)
        { NormalizedUserName = "CLEANUP.FOREIGN", PasswordHash = "fixture", IsActive = false };
        identityOptions.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(actor.Id, tenant.Id)));
        var mediaOptions = new DbContextOptionsBuilder<AppDbContext>();
        mediaDatabase.ConfigureContext(mediaOptions, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var identity = new IdentityDbContext(identityOptions.Options, new TenantContext());
        await using var media = new AppDbContext(mediaOptions.Options);
        try
        {
            await identity.Database.MigrateAsync();
            await media.Database.MigrateAsync();
            var owner = new AvatarTestOwnerContext { Write = new(actor.Id, tenant.Id) };
            var writer = new AvatarMediaWriter(new AvatarMediaStore(media, owner), owner);
            var png = CreateAvatarFixture(64, 64, SKEncodedImageFormat.Png);
            Task<Guid> Create() => writer.CreateAsync(png, "image/png");
            var active = await Create();
            var unknown = await Create();
            var recent = await Create();
            var referenced = await Create();
            var free1 = await Create();
            var free2 = await Create();
            var generic = Media.CreateOwned(Guid.NewGuid(), "avatar.png", "image/png", png.LongLength,
                MediaType.Image, actor.Id, null);
            generic.MarkReady(64, 64, null);
            media.Media.Add(generic);
            await media.SaveChangesAsync();
            media.ChangeTracker.Clear();
            actor.ImageId = active;
            foreign.ImageId = referenced;
            identity.Tenants.AddRange(tenant, other);
            identity.Users.AddRange(actor, foreign);
            await identity.SaveChangesAsync();
            identity.ChangeTracker.Clear();

            var reader = new IdentityUserAvatarMediaReader(new MediaRepository(media));
            var preview = await reader.OpenThumbnailAsync(active, actor.Id, tenant.Id, default);
            Assert.NotNull(preview);
            await preview!.Content.DisposeAsync();

            // Fixture-only SQL ages records and creates terminal markers, including
            // an inconsistent historical reference that must still prevent deletion.
            string Q(string name) => mediaDatabase.Provider == DatabaseProvider.PostgreSql ? $"\"{name}\"" : $"[{name}]";
            var now = DateTime.UtcNow;
            using (var connection = mediaDatabase.CreateConnection())
            {
                async Task Age(Guid id, DateTime? released)
                {
                    Assert.Equal(1, await connection.ExecuteAsync(
                        $"UPDATE {Q("Media")} SET {Q("CreatedAt")}=@Created, {Q("AvatarReleasedAtUtc")}=@Released WHERE {Q("Id")}=@Id",
                        new { Id = id, Created = now.AddDays(-4), Released = released }));
                }
                await Age(unknown, null);
                await Age(recent, now.AddHours(-1));
                await Age(referenced, now.AddDays(-3));
                await Age(free1, now.AddDays(-2));
                await Age(free2, now.AddDays(-2));
            }
            Assert.Null(await reader.OpenThumbnailAsync(recent, actor.Id, tenant.Id, default));
            Assert.Null(await reader.OpenThumbnailAsync(free1, actor.Id, tenant.Id, default));

            var candidates = new AvatarRetentionCandidateReader(media);
            var deletes = new AvatarRetentionDeleteWriter(media);
            var cleanup = new AvatarRetentionCleanup(candidates, deletes, identity);
            var cutoff = now.AddHours(-24);
            var all = await candidates.ListAsync(cutoff, 100);
            Assert.Equal(3, all.Count);
            var freeCandidate = all.Single(x => x.MediaId == free1);
            Assert.False(await deletes.DeleteAsync(freeCandidate with { OwnerTenantId = other.Id }, cutoff));
            Assert.False(await deletes.DeleteAsync(freeCandidate with { ReleasedAtUtc = freeCandidate.ReleasedAtUtc.AddSeconds(-1) }, cutoff));
            await Assert.ThrowsAsync<ArgumentException>(() => deletes.DeleteAsync(freeCandidate, now));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cleanup.RunBatchAsync(101));

            // The Identity read must succeed; an outage is not proof of no reference.
            await using (var unavailable = new IdentityDbContext(
                new DbContextOptionsBuilder<IdentityDbContext>(identityOptions.Options)
                    .AddInterceptors(new FailAvatarReferenceRead()).Options, new TenantContext()))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new AvatarRetentionCleanup(candidates, deletes, unavailable).RunBatchAsync(100));
            }
            Assert.Equal(7, await media.Media.CountAsync());
            var first = await cleanup.RunBatchAsync(1);
            Assert.Equal(1, first.Scanned);
            Assert.Equal(1, first.Referenced);
            Assert.Equal(0, first.Deleted);
            Assert.Equal(referenced, first.NextAfter!.MediaId);
            var second = await cleanup.RunBatchAsync(1, first.NextAfter);
            Assert.Equal(1, second.Deleted);
            var third = await cleanup.RunBatchAsync(1, second.NextAfter);
            Assert.Equal(1, third.Deleted);
            // Equal timestamps must not skip the next ID, even after deleting
            // the prior page's last row. Provider ordering determines ID order.
            Assert.Contains(second.NextAfter!.MediaId, new[] { free1, free2 });
            Assert.Contains(third.NextAfter!.MediaId, new[] { free1, free2 });
            Assert.NotEqual(second.NextAfter.MediaId, third.NextAfter.MediaId);
            var end = await cleanup.RunBatchAsync(1, third.NextAfter);
            Assert.Equal(0, end.Scanned);
            Assert.Null(end.NextAfter);
            Assert.False(await deletes.DeleteAsync(freeCandidate, cutoff));
            Assert.Equal(5, await media.Media.CountAsync());
            Assert.Equal(12, await media.MediaBinaries.CountAsync());
            Assert.False(await media.MediaBinaries.AnyAsync(b => b.MediaId == free1 || b.MediaId == free2));
            foreach (var id in new[] { active, unknown, recent, referenced, generic.Id })
                Assert.True(await media.Media.AnyAsync(m => m.Id == id));
            Assert.Null(await reader.OpenThumbnailAsync(free1, actor.Id, tenant.Id, default));
            var stillActive = await reader.OpenThumbnailAsync(active, actor.Id, tenant.Id, default);
            Assert.NotNull(stillActive);
            await stillActive!.Content.DisposeAsync();
            var repeat = await cleanup.RunBatchAsync(100);
            Assert.Equal(1, repeat.Referenced);
            Assert.Equal(0, repeat.Deleted);
            Assert.Null(repeat.NextAfter);
        }
        finally
        {
            await media.Database.EnsureDeletedAsync();
            await identity.Database.EnsureDeletedAsync();
        }
    }

    private sealed class FailAvatarReferenceRead : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Synthetic unavailable Identity reference check.");
    }
}
