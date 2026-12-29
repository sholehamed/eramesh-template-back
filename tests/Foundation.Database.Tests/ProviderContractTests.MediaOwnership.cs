using System.Data.Common;
using System.Security.Cryptography;
using Dapper;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Xunit;
using Server.Media;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task FileStorage_owner_schema_preserves_old_bytes_and_denies_invalid_owner_shapes()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var db = new AppDbContext(options.Options);

        try
        {
            var initial = db.Database.GetMigrations().First();
            await db.GetService<IMigrator>().MigrateAsync(initial);
            var oldId = Guid.NewGuid();
            var ownerId = Guid.NewGuid();
            var tenantId = Guid.NewGuid();
            var bytes = new byte[] { 0, 17, 200, 255 };
            string Q(string name) => database.Provider == DatabaseProvider.PostgreSql
                ? $"\"{name}\"" : $"[{name}]";
            string Columns(params string[] names) => string.Join(", ", names.Select(Q));
            using (var connection = database.CreateConnection())
            {
                await connection.ExecuteAsync(
                    $"INSERT INTO {Q("Media")} ({Columns("Id", "OriginalFileName", "ContentType", "FileSize", "MediaType", "ProcessingStatus", "CreatedAt")}) " +
                    "VALUES (@Id, 'legacy.bin', 'application/octet-stream', @FileSize, 3, 0, @CreatedAt)",
                    new { Id = oldId, FileSize = bytes.LongLength, CreatedAt = DateTime.UtcNow });
                await connection.ExecuteAsync(
                    $"INSERT INTO {Q("MediaBinary")} ({Columns("Id", "MediaId", "VariantType", "FileName", "ContentType", "Extension", "Data", "FileSize", "CreatedAt")}) " +
                    "VALUES (@Id, @MediaId, 1, 'legacy.bin', 'application/octet-stream', '.bin', @Data, @FileSize, @CreatedAt)",
                    new { Id = Guid.NewGuid(), MediaId = oldId, Data = bytes, FileSize = bytes.LongLength, CreatedAt = DateTime.UtcNow });
            }

            // Supported upgrade from the original provider migration.
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var historical = await db.Media.AsNoTracking().SingleAsync(x => x.Id == oldId);
            Assert.Equal(MediaOwnerKind.Unassigned, historical.OwnerKind);
            Assert.Null(historical.OwnerUserId);
            Assert.Null(historical.OwnerTenantId);
            Assert.False(historical.IsOwnedBy(ownerId, null));
            Assert.False(historical.IsOwnedBy(ownerId, tenantId));
            var historicalBinary = await db.MediaBinaries.AsNoTracking().SingleAsync(x => x.MediaId == oldId);
            Assert.Equal(bytes, historicalBinary.Data);
            Assert.Equal(MediaStorageProvider.Relational, historicalBinary.StorageProvider);
            Assert.Null(historicalBinary.StorageLocator);
            Assert.Null(historicalBinary.ContentSha256);

            var system = Media.CreateOwned(Guid.NewGuid(), "sys.bin", "application/octet-stream", bytes.LongLength, MediaType.File, ownerId, null);
            var tenant = Media.CreateOwned(Guid.NewGuid(), "tenant.bin", "application/octet-stream", bytes.LongLength, MediaType.File, ownerId, tenantId);
            foreach (var media in new[] { system, tenant })
                media.AddBinary(MediaBinary.Create(Guid.NewGuid(), media.Id, MediaVariantType.Original,
                    "owned.bin", "application/octet-stream", ".bin", bytes));
            db.Media.AddRange(system, tenant);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            system = await db.Media.SingleAsync(x => x.Id == system.Id);
            tenant = await db.Media.SingleAsync(x => x.Id == tenant.Id);
            Assert.Equal(MediaOwnerKind.SystemUser, system.OwnerKind);
            Assert.True(system.IsOwnedBy(ownerId, null));
            Assert.False(system.IsOwnedBy(ownerId, tenantId));
            Assert.Equal(MediaOwnerKind.TenantUser, tenant.OwnerKind);
            Assert.True(tenant.IsOwnedBy(ownerId, tenantId));
            Assert.False(tenant.IsOwnedBy(ownerId, Guid.NewGuid()));
            Assert.False(tenant.IsOwnedBy(Guid.NewGuid(), tenantId));
            Assert.False(tenant.IsOwnedBy(ownerId, null));
            Assert.Throws<ArgumentException>(() => Media.CreateOwned(Guid.NewGuid(), "x.bin",
                "application/octet-stream", 1, MediaType.File, Guid.Empty, null));
            Assert.Throws<ArgumentException>(() => Media.CreateOwned(Guid.NewGuid(), "x.bin",
                "application/octet-stream", bytes.LongLength, MediaType.File, ownerId, Guid.Empty));

            // Exercise the same metadata-only predicate on both real engines.
            db.ChangeTracker.Clear();
            var repository = new MediaRepository(db);
            var systemOwner = new MediaOwnerScope(ownerId, null);
            var tenantOwner = new MediaOwnerScope(ownerId, tenantId);
            Assert.True(await repository.IsOwnedByAsync(system.Id, systemOwner));
            Assert.True(await repository.IsOwnedByAsync(tenant.Id, tenantOwner));
            Assert.False(await repository.IsOwnedByAsync(system.Id, tenantOwner));
            Assert.False(await repository.IsOwnedByAsync(tenant.Id, systemOwner));
            Assert.False(await repository.IsOwnedByAsync(tenant.Id, new MediaOwnerScope(Guid.NewGuid(), tenantId)));
            Assert.False(await repository.IsOwnedByAsync(tenant.Id, new MediaOwnerScope(ownerId, Guid.NewGuid())));
            Assert.False(await repository.IsOwnedByAsync(oldId, systemOwner));
            Assert.False(await repository.IsOwnedByAsync(oldId, tenantOwner));
            Assert.False(await repository.IsOwnedByAsync(Guid.NewGuid(), tenantOwner));
            Assert.False(await repository.IsOwnedByAsync(tenant.Id, new MediaOwnerScope(Guid.Empty, tenantId)));
            Assert.False(await repository.IsOwnedByAsync(tenant.Id, new MediaOwnerScope(ownerId, Guid.Empty)));
            Assert.Empty(db.ChangeTracker.Entries());

            var storedVariant = await db.MediaBinaries.AsNoTracking().SingleAsync(x => x.MediaId == tenant.Id);
            Assert.Equal(MediaStorageProvider.Relational, storedVariant.StorageProvider);
            Assert.Null(storedVariant.StorageLocator);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), storedVariant.ContentSha256);

            // A partial rollout must never accept an external locator with no
            // verified external writer/reader or reconciliation protocol.
            using (var storageConnection = database.CreateConnection())
            {
                foreach (var invalidProvider in new[] { 1, 99 })
                    await Assert.ThrowsAnyAsync<DbException>(() => storageConnection.ExecuteAsync(
                        $"UPDATE {Q("MediaBinary")} SET {Q("StorageProvider")} = @Provider WHERE {Q("Id")} = @Id",
                        new { Provider = invalidProvider, storedVariant.Id }));
                await Assert.ThrowsAnyAsync<DbException>(() => storageConnection.ExecuteAsync(
                    $"UPDATE {Q("MediaBinary")} SET {Q("StorageLocator")} = @Locator WHERE {Q("Id")} = @Id",
                    new { Locator = "not-a-relational-locator", storedVariant.Id }));
            }

            // The raw byte query itself must enforce scope, not only its HTTP caller.
            foreach (var (id, owner) in new[] { (system.Id, systemOwner), (tenant.Id, tenantOwner) })
            {
                await using var result = await repository.OpenDownloadStreamAsync(id, MediaVariantType.Original, owner);
                Assert.NotNull(result);
                Assert.Equal(bytes.LongLength, result!.ContentLength);
                Assert.Equal("owned.bin", result.FileName);
                using var buffer = new MemoryStream();
                await result.Content.CopyToAsync(buffer);
                Assert.Equal(bytes, buffer.ToArray());
                await result.DisposeAsync(); // caller cleanup can be repeated safely
            }
            Assert.Null(await repository.OpenDownloadStreamAsync(oldId, MediaVariantType.Original, tenantOwner));
            Assert.Null(await repository.OpenDownloadStreamAsync(oldId, MediaVariantType.Original, systemOwner));
            Assert.Null(await repository.OpenDownloadStreamAsync(system.Id, MediaVariantType.Original, tenantOwner));
            Assert.Null(await repository.OpenDownloadStreamAsync(tenant.Id, MediaVariantType.Original, systemOwner));
            Assert.Null(await repository.OpenDownloadStreamAsync(tenant.Id, MediaVariantType.Original,
                new MediaOwnerScope(ownerId, Guid.NewGuid())));
            Assert.Null(await repository.OpenDownloadStreamAsync(tenant.Id, MediaVariantType.Original,
                new MediaOwnerScope(Guid.NewGuid(), tenantId)));
            Assert.Null(await repository.OpenDownloadStreamAsync(tenant.Id, MediaVariantType.Thumbnail, tenantOwner));
            Assert.Empty(db.ChangeTracker.Entries());

            // The adapter's stream owns its connection independently of the scoped metadata context.
            MediaDownloadResult? detached;
            await using (var readContext = new AppDbContext(options.Options))
            {
                var scopedRepository = new MediaRepository(readContext);
                detached = await scopedRepository.OpenDownloadStreamAsync(tenant.Id, MediaVariantType.Original, tenantOwner);
                Assert.NotNull(detached);
                Assert.Empty(readContext.ChangeTracker.Entries());
            }
            await using (var result = detached!)
            {
                using var buffer = new MemoryStream();
                await result.Content.CopyToAsync(buffer);
                Assert.Equal(bytes, buffer.ToArray());
            }
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    repository.OpenDownloadStreamAsync(tenant.Id, MediaVariantType.Original, tenantOwner, cancelled.Token));
            }
            await using (var recovered = await repository.OpenDownloadStreamAsync(tenant.Id, MediaVariantType.Original, tenantOwner))
            {
                Assert.NotNull(recovered);
                using var buffer = new MemoryStream();
                await recovered!.Content.CopyToAsync(buffer);
                Assert.Equal(bytes, buffer.ToArray());
            }

            // The Identity bridge is thumbnail-only, target-owner only, raster-only.
            var thumbnail = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aTrsAAAAASUVORK5CYII=");
            await repository.AddBinaryAsync(MediaBinary.Create(Guid.NewGuid(), tenant.Id,
                MediaVariantType.Thumbnail, "thumb.png", "image/png", ".png", thumbnail));
            await repository.AddBinaryAsync(MediaBinary.Create(Guid.NewGuid(), system.Id,
                MediaVariantType.Thumbnail, "thumb.png", "image/png", ".png", thumbnail));
            var unsafeMedia = Media.CreateOwned(Guid.NewGuid(), "unsafe.svg", "image/svg+xml",
                1, MediaType.Image, ownerId, tenantId);
            unsafeMedia.AddBinary(MediaBinary.Create(Guid.NewGuid(), unsafeMedia.Id, MediaVariantType.Thumbnail,
                "unsafe.svg", "image/svg+xml", ".svg", [1]));
            await repository.AddAsync(unsafeMedia);
            await repository.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var avatars = new IdentityUserAvatarMediaReader(repository);
            var allowed = await avatars.OpenThumbnailAsync(tenant.Id, ownerId, tenantId, default);
            Assert.NotNull(allowed);
            await using (var stream = allowed!.Content)
            {
                Assert.Equal("image/png", allowed.ContentType);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                Assert.Equal(thumbnail, buffer.ToArray());
            }
            Assert.Null(await avatars.OpenThumbnailAsync(oldId, ownerId, tenantId, default));
            Assert.Null(await avatars.OpenThumbnailAsync(system.Id, ownerId, tenantId, default));
            Assert.Null(await avatars.OpenThumbnailAsync(tenant.Id, Guid.NewGuid(), tenantId, default));
            Assert.Null(await avatars.OpenThumbnailAsync(tenant.Id, ownerId, Guid.NewGuid(), default));
            Assert.Null(await avatars.OpenThumbnailAsync(unsafeMedia.Id, ownerId, tenantId, default));

            using var invalidConnection = database.CreateConnection();
            // The database rejects impossible shapes independently of domain code.
            await Assert.ThrowsAnyAsync<DbException>(() => invalidConnection.ExecuteAsync(
                $"UPDATE {Q("Media")} SET {Q("OwnerUserId")} = NULL WHERE {Q("Id")} = @Id", new { system.Id }));
            await Assert.ThrowsAnyAsync<DbException>(() => invalidConnection.ExecuteAsync(
                $"UPDATE {Q("Media")} SET {Q("OwnerTenantId")} = @Empty WHERE {Q("Id")} = @Id",
                new { tenant.Id, Empty = Guid.Empty }));
            await Assert.ThrowsAnyAsync<DbException>(() => invalidConnection.ExecuteAsync(
                $"UPDATE {Q("Media")} SET {Q("OwnerKind")} = 99 WHERE {Q("Id")} = @Id", new { tenant.Id }));
            await Assert.ThrowsAnyAsync<DbException>(() => invalidConnection.ExecuteAsync(
                $"UPDATE {Q("Media")} SET {Q("OwnerUserId")} = @Owner WHERE {Q("Id")} = @Id",
                new { Id = oldId, Owner = ownerId }));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
