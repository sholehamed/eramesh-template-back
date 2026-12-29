using System.Data.Common;
using Dapper;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.MediaProcessing;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Migrations.PostgreSql;
using SkiaSharp;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Avatar_retention_schema_preserves_old_media_and_only_inventories_explicit_releases()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var db = new AppDbContext(options.Options);
        try
        {
            // Previous owner schema, with a filename indistinguishable from a
            // dedicated avatar. The upgrade must never infer purpose from it.
            var previous = db.Database.GetMigrations().Single(m => m.EndsWith("_MediaOwnerScope"));
            await db.GetService<IMigrator>().MigrateAsync(previous);
            var oldId = Guid.NewGuid();
            var actor = Guid.NewGuid();
            var tenant = Guid.NewGuid();
            var bytes = CreateAvatarFixture(64, 64, SKEncodedImageFormat.Png);
            string Q(string name) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{name}\"" : $"[{name}]";
            string Columns(params string[] names) => string.Join(",", names.Select(Q));
            var created = DateTime.UtcNow.AddDays(-7);
            using (var connection = database.CreateConnection())
            {
                await connection.ExecuteAsync(
                    $"INSERT INTO {Q("Media")} ({Columns("Id","OriginalFileName","ContentType","FileSize","MediaType","ProcessingStatus","CreatedAt","OwnerKind","OwnerUserId","OwnerTenantId")}) " +
                    "VALUES (@Id,'avatar.png','image/png',@FileSize,1,2,@Created,2,@Actor,@Tenant)",
                    new { Id = oldId, FileSize = bytes.LongLength, Created = created, Actor = actor, Tenant = tenant });
                await connection.ExecuteAsync(
                    $"INSERT INTO {Q("MediaBinary")} ({Columns("Id","MediaId","VariantType","FileName","ContentType","Extension","Data","FileSize","CreatedAt")}) " +
                    "VALUES (@Id,@MediaId,1,'avatar.png','image/png','.png',@Data,@FileSize,@Created)",
                    new { Id = Guid.NewGuid(), MediaId = oldId, Data = bytes, FileSize = bytes.LongLength, Created = created });
            }
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var historical = await db.Media.AsNoTracking().SingleAsync(m => m.Id == oldId);
            Assert.Equal(MediaPurpose.General, historical.Purpose);
            Assert.Null(historical.AvatarReleasedAtUtc);
            Assert.True(historical.IsOwnedBy(actor, tenant));
            Assert.Equal(bytes, await db.MediaBinaries.AsNoTracking().Where(b => b.MediaId == oldId)
                .Select(b => b.Data).SingleAsync());

            var owner = new AvatarTestOwnerContext { Write = new(actor, tenant) };
            var writer = new AvatarMediaWriter(new AvatarMediaStore(db, owner), owner);
            var retained = await writer.CreateAsync(bytes, "image/png");
            var released1 = await writer.CreateAsync(bytes, "image/png");
            var released2 = await writer.CreateAsync(bytes, "image/png");
            var generic = Media.CreateOwned(Guid.NewGuid(), "avatar.png", "image/png", bytes.LongLength,
                MediaType.Image, actor, null);
            generic.MarkReady(64, 64, null);
            db.Media.Add(generic);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Assert.Equal(MediaPurpose.General, (await db.Media.AsNoTracking().SingleAsync(m => m.Id == generic.Id)).Purpose);

            var releaseWriter = new AvatarRetentionReleaseWriter(db, owner);
            Assert.False(await releaseWriter.MarkReleasedAsync(oldId, new(actor, tenant), default));
            Assert.False(await releaseWriter.MarkReleasedAsync(retained, new(Guid.NewGuid(), tenant), default));
            Assert.False(await releaseWriter.MarkReleasedAsync(retained, new(actor, Guid.NewGuid()), default));
            Assert.False(await releaseWriter.MarkReleasedAsync(generic.Id, new(actor, tenant), default));
            var candidates = new AvatarRetentionCandidateReader(db);
            var now = DateTime.UtcNow;
            Assert.Empty(await candidates.ListAsync(now, 10));
            await Assert.ThrowsAsync<ArgumentException>(() => candidates.ListAsync(DateTime.SpecifyKind(now, DateTimeKind.Unspecified), 1));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => candidates.ListAsync(now, 0));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => candidates.ListAsync(now, 101));
            using (var connection = database.CreateConnection())
            {
                string releaseSql = $"UPDATE {Q("Media")} SET {Q("AvatarReleasedAtUtc")}=@Released WHERE {Q("Id")}=@Id";
                // General, including old owner-migrated images, cannot be released.
                await Assert.ThrowsAnyAsync<DbException>(() => connection.ExecuteAsync(releaseSql,
                    new { Id = oldId, Released = now }));
                await Assert.ThrowsAnyAsync<DbException>(() => connection.ExecuteAsync(releaseSql,
                    new { Id = retained, Released = created }));
                await Assert.ThrowsAnyAsync<DbException>(() => connection.ExecuteAsync(
                    $"UPDATE {Q("Media")} SET {Q("Purpose")}=1 WHERE {Q("Id")}=@Id", new { Id = generic.Id }));
                await Assert.ThrowsAnyAsync<DbException>(() => connection.ExecuteAsync(
                    $"UPDATE {Q("Media")} SET {Q("Purpose")}=99 WHERE {Q("Id")}=@Id", new { Id = retained }));
                await Assert.ThrowsAnyAsync<DbException>(() => connection.ExecuteAsync(
                    $"UPDATE {Q("Media")} SET {Q("ProcessingStatus")}=0 WHERE {Q("Id")}=@Id", new { Id = retained }));

                // Fixture-only SQL simulates a future trusted terminal release.
                // Runtime code has no setter or deletion operation yet.
                Assert.Equal(1, await connection.ExecuteAsync(releaseSql, new { Id = released1, Released = now }));
                Assert.Equal(1, await connection.ExecuteAsync(releaseSql, new { Id = released2, Released = now.AddSeconds(1) }));
            }
            var first = Assert.Single(await candidates.ListAsync(now.AddSeconds(2), 1));
            Assert.Equal(released1, first.MediaId);
            Assert.Equal(actor, first.OwnerUserId);
            Assert.Equal(tenant, first.OwnerTenantId);
            Assert.Equal(released1, Assert.Single(await candidates.ListAsync(now.AddMilliseconds(5), 10)).MediaId);
            Assert.Equal(new[] { released1, released2 }, (await candidates.ListAsync(now.AddSeconds(2), 10))
                .Select(c => c.MediaId).ToArray());
            Assert.Empty(db.ChangeTracker.Entries());
            Assert.Equal(5, await db.Media.CountAsync());
            Assert.Equal(10, await db.MediaBinaries.CountAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
