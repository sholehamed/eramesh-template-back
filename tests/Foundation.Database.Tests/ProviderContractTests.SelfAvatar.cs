using Application.Shared.Exceptions;
using Infrastructure.Shared.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Infrastructure.MediaProcessing;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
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
    public async Task Self_avatar_binding_checks_live_scope_version_and_preserves_previous_on_failure()
    {
        var identityDatabase = CreateDisposableDatabase();
        var mediaDatabase = CreateDisposableDatabase();
        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>();
        identityDatabase.ConfigureContext(identityOptions, "Identity", typeof(IdentityDbContext),
            typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        identityOptions.UseOpenIddict();
        var tenant = new Tenant(Guid.NewGuid(), null, "Avatar workspace", "avatar-own", "avatar-own.test") { IsActive = true };
        var other = new Tenant(Guid.NewGuid(), null, "Other workspace", "avatar-other", "avatar-other.test") { IsActive = true };
        var actor = new User(Guid.NewGuid(), tenant.Id, "avatar.member", null, "Test", "Member", UserType.Tenant)
        { NormalizedUserName = "AVATAR.MEMBER", PasswordHash = "fixture" };
        var foreign = new User(Guid.NewGuid(), other.Id, "avatar.foreign", null, "Test", "Foreign", UserType.Tenant)
        { NormalizedUserName = "AVATAR.FOREIGN", PasswordHash = "fixture" };
        identityOptions.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(actor.Id, tenant.Id)));
        var mediaOptions = new DbContextOptionsBuilder<AppDbContext>();
        mediaDatabase.ConfigureContext(mediaOptions, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var setup = new IdentityDbContext(identityOptions.Options, new TenantContext());
        await using var mediaDb = new AppDbContext(mediaOptions.Options);
        try
        {
            await setup.Database.MigrateAsync();
            await mediaDb.Database.MigrateAsync();
            setup.Tenants.AddRange(tenant, other);
            setup.Users.AddRange(actor, foreign);
            await setup.SaveChangesAsync();
            setup.ChangeTracker.Clear();

            var current = new TenantContext();
            void ResetScope() => current.InitializeTenant(actor.Id, tenant.Id, [tenant.Id], [tenant.Id], tenant.Id);
            ResetScope();
            var trusted = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var scopedOptions = new DbContextOptionsBuilder<IdentityDbContext>(identityOptions.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(current, trusted));
            await using var db = new IdentityDbContext(scopedOptions.Options, current);
            var owners = new IdentityMediaOwnerContext(current);
            var repository = new MediaRepository(mediaDb);
            var bridge = new IdentityUserAvatarMediaWriter(new AvatarMediaWriter(repository, owners), owners);
            var writer = new ObservedAvatarPreparation(bridge);
            var png = CreateAvatarFixture(64, 64, SKEncodedImageFormat.Png);
            Task<TenantSelfProfileWriter.AvatarBinding?> Read() =>
                TenantSelfProfileWriter.ReadAvatarBindingAsync(current, db, default);
            Task<TenantSelfProfileWriter.AvatarBinding?> Replace(string? version, byte[] input) =>
                TenantSelfProfileWriter.ReplaceAvatarAsync(current, db, writer, input, "image/png", version, default);
            Task<Guid?> Persisted() => setup.Users.AsNoTracking().Where(u => u.Id == actor.Id)
                .Select(u => u.ImageId).SingleAsync();
            async Task ChangeAccount(Action<User> change)
            {
                await using var independent = new IdentityDbContext(identityOptions.Options, new TenantContext());
                var row = await independent.Users.SingleAsync(u => u.Id == actor.Id);
                change(row);
                await independent.SaveChangesAsync();
            }

            var before = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Read());
            Assert.True(before.Profile.CanEdit);
            Assert.Null(before.MediaId);
            Assert.Equal(actor.Id, before.Profile.Id);
            await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
                bridge.PrepareAsync(foreign.Id, other.Id, png, "image/png", default));
            await Assert.ThrowsAsync<TenantMemberProfileValidationException>(() => Replace("invalid", png));
            current.InitializeTenant(actor.Id, tenant.Id, [tenant.Id], [], tenant.Id);
            Assert.False((await Read())!.Profile.CanEdit);
            Assert.Null(await Replace(before.Profile.Version, png));
            current.InitializeTenant(actor.Id, tenant.Id, [other.Id], [other.Id], other.Id);
            Assert.Null(await Read());
            Assert.Null(await Replace(before.Profile.Version, png));
            current.InitializeSystem(actor.Id, true);
            Assert.Null(await Replace(before.Profile.Version, png));
            ResetScope();
            using (current.DisableFilter())
            {
                Assert.Null(await Read());
                Assert.Null(await Replace(before.Profile.Version, png));
            }
            Assert.Equal(0, writer.Calls);
            Assert.Empty(await mediaDb.Media.AsNoTracking().ToListAsync());

            var first = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Replace(before.Profile.Version, png));
            var firstId = Assert.IsType<Guid>(first.MediaId);
            Assert.Equal(firstId, await Persisted());
            Assert.Equal(firstId, (await Read())!.MediaId);
            Assert.NotEqual(before.Profile.Version, first.Profile.Version);
            Assert.Equal(before.Profile.UserName, first.Profile.UserName);
            Assert.Equal(before.Profile.FirstName, first.Profile.FirstName);
            var reader = new IdentityUserAvatarMediaReader(repository);
            var preview = await reader.OpenThumbnailAsync(firstId, actor.Id, tenant.Id, default);
            Assert.NotNull(preview);
            await preview!.Content.DisposeAsync();
            Assert.Null(await reader.OpenThumbnailAsync(firstId, foreign.Id, other.Id, default));
            Assert.Equal(1, writer.Calls);

            await Assert.ThrowsAsync<TenantMemberProfileConflictException>(() => Replace(before.Profile.Version, png));
            Assert.Equal(1, writer.Calls);
            await Assert.ThrowsAsync<UserAvatarMediaRejectedException>(() => Replace(first.Profile.Version, [1, 2, 3]));
            Assert.Equal(firstId, await Persisted());
            Assert.Equal(1, await mediaDb.Media.CountAsync());

            // A concurrent names edit after the new image is durable invalidates
            // the version before any Identity write or audit, retaining old bytes.
            writer.AfterPrepare = () => ChangeAccount(u => u.FirstName = "Concurrent");
            await Assert.ThrowsAsync<TenantMemberProfileConflictException>(() => Replace(first.Profile.Version, png));
            Assert.Equal(firstId, await Persisted());
            Assert.Equal(2, await mediaDb.Media.CountAsync());
            var latest = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Read());
            Assert.Equal("Concurrent", latest.Profile.FirstName);
            writer.AfterPrepare = null;
            var replacement = Assert.IsType<TenantSelfProfileWriter.AvatarBinding>(await Replace(latest.Profile.Version, png));
            var newId = Assert.IsType<Guid>(replacement.MediaId);
            Assert.NotEqual(firstId, newId);
            Assert.Equal(newId, await Persisted());
            Assert.Equal("Concurrent", replacement.Profile.FirstName);
            Assert.Equal(3, await mediaDb.Media.CountAsync());

            // A live disable during preparation cannot bind even when the
            // request's earlier writable scope is still present.
            writer.AfterPrepare = () => ChangeAccount(u => u.IsActive = false);
            Assert.Null(await Replace(replacement.Profile.Version, png));
            Assert.Null(await Read());
            Assert.Equal(newId, await Persisted());
            Assert.Equal(4, await mediaDb.Media.CountAsync());
            Assert.Equal(12, await mediaDb.MediaBinaries.CountAsync());
            var audit = await TenantMemberAuditReader.ReadAsync(setup, tenant.Id, 1, actor.Id);
            Assert.Equal(2, audit.Items.Count(e => e.Action == "update" &&
                e.ActorUserId == actor.Id && e.TargetUserId == actor.Id));
            Assert.Null(await setup.Users.AsNoTracking().Where(u => u.Id == foreign.Id)
                .Select(u => u.ImageId).SingleAsync());
        }
        finally
        {
            await mediaDb.Database.EnsureDeletedAsync();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private sealed class ObservedAvatarPreparation(IUserAvatarMediaWriter inner) : IUserAvatarMediaWriter
    {
        public int Calls { get; private set; }
        public Func<Task>? AfterPrepare { get; set; }
        public async Task<Guid> PrepareAsync(Guid userId, Guid tenantId, byte[] input, string? contentType,
            CancellationToken cancellationToken)
        {
            Calls++;
            var id = await inner.PrepareAsync(userId, tenantId, input, contentType, cancellationToken);
            if (AfterPrepare is not null) await AfterPrepare();
            return id;
        }
    }
}
