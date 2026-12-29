using System.Data.Common;
using Dapper;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Object_write_intent_is_durable_scoped_idempotent_and_survives_source_deletion()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var db = new AppDbContext(options.Options);
        try
        {
            // Create a reservation under the previous schema before upgrading.
            var previous = database.Provider == DatabaseProvider.PostgreSql
                ? "20261229164555_MediaObjectWriteIntent"
                : "20261229164623_MediaObjectWriteIntent";
            await db.GetService<IMigrator>().MigrateAsync(previous);
            var owner = new MediaOwnerScope(Guid.NewGuid(), Guid.NewGuid());
            byte[] data = [1, 2, 3, 255];
            var media = Media.CreateOwned(Guid.NewGuid(), "fixture.bin", "application/octet-stream", data.LongLength,
                MediaType.File, owner.UserId, owner.TenantId);
            var binary = MediaBinary.Create(Guid.NewGuid(), media.Id, MediaVariantType.Original,
                "fixture.bin", "application/octet-stream", ".bin", data);
            media.AddBinary(binary);
            db.Media.Add(media);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var fingerprint = new string('A', 64);
            var journal = new MediaObjectWriteIntentRepository(db);
            Assert.Null(await journal.ReserveAsync(media.Id, binary.Id, owner, fingerprint)); // Not Ready.
            media = await db.Media.SingleAsync(x => x.Id == media.Id);
            media.MarkReady(null, null, null);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            Assert.Null(await journal.ReserveAsync(media.Id, binary.Id,
                new MediaOwnerScope(owner.UserId, Guid.NewGuid()), fingerprint));
            Assert.Null(await journal.ReserveAsync(media.Id, binary.Id,
                new MediaOwnerScope(owner.UserId, null), fingerprint));
            Assert.Null(await journal.ReserveAsync(media.Id, Guid.NewGuid(), owner, fingerprint));
            Assert.Empty(await db.Set<MediaObjectWriteIntent>().ToListAsync());
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    journal.ReserveAsync(media.Id, binary.Id, owner, fingerprint));
                await transaction.RollbackAsync();
            }
            var intent = await journal.ReserveAsync(media.Id, binary.Id, owner, fingerprint);
            Assert.NotNull(intent);
            Assert.Equal(binary.Id, intent!.Id);
            Assert.Equal(binary.ContentSha256, intent.ContentSha256);
            Assert.Equal(data.LongLength, intent.ContentLength);
            Assert.Null(intent.VerifiedAtUtc);
            Assert.True(MediaObjectAddress.Create(owner, media.Id, binary.Id, MediaVariantType.Original)
                .Matches(intent.StorageLocator));

            // Independent context/restart: the same retry returns exactly one intent.
            await using (var restarted = new AppDbContext(options.Options))
            {
                var retry = new MediaObjectWriteIntentRepository(restarted);
                var existing = await retry.ReserveAsync(media.Id, binary.Id, owner, fingerprint);
                Assert.NotNull(existing);
                Assert.Equal(intent.CreatedAtUtc, existing!.CreatedAtUtc);
                Assert.Equal(intent.StorageLocator, existing.StorageLocator);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    retry.ReserveAsync(media.Id, binary.Id, owner, new string('B', 64)));
                Assert.Equal(1, await restarted.Set<MediaObjectWriteIntent>().CountAsync());
            }
            db.ChangeTracker.Clear();
            var relational = await db.MediaBinaries.AsNoTracking().SingleAsync(x => x.Id == binary.Id);
            Assert.Equal(MediaStorageProvider.Relational, relational.StorageProvider);
            Assert.Null(relational.StorageLocator);
            Assert.Equal(data, relational.Data);

            // Upgrade must preserve the pending reservation and original bytes.
            await db.Database.MigrateAsync();
            var upgraded = await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync();
            Assert.Equal(intent.CreatedAtUtc, upgraded.CreatedAtUtc);
            Assert.Equal(intent.StorageLocator, upgraded.StorageLocator);
            Assert.Null(upgraded.VerifiedAtUtc);

            // A mismatched journal identity cannot be marked verified.
            var mismatched = new MediaObjectWriteIntent(intent.Id, intent.MediaId, intent.OwnerUserId,
                intent.OwnerTenantId, intent.VariantType, intent.StorageLocator, new string('B', 64),
                intent.ContentLength, intent.ContentSha256, intent.CreatedAtUtc);
            await Assert.ThrowsAsync<InvalidOperationException>(() => journal.RecordVerifiedCopyAsync(mismatched));
            Assert.Null((await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleAsync()).VerifiedAtUtc);

            // Even direct SQL cannot record verification before reservation time.
            string Q(string value) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{value}\"" : $"[{value}]";
            using (var connection = database.CreateConnection())
                await Assert.ThrowsAnyAsync<DbException>(() => connection.ExecuteAsync(
                    $"UPDATE {Q("MediaObjectWriteIntent")} SET {Q("VerifiedAtUtc")} = @Now WHERE {Q("Id")} = @Id",
                    new { Now = intent.CreatedAtUtc.AddDays(-1), Id = binary.Id }));

            // Natural source deletion must NOT cascade away a possibly written key.
            Assert.Equal(1, await db.Media.Where(x => x.Id == media.Id).ExecuteDeleteAsync());
            Assert.False(await db.MediaBinaries.AnyAsync(x => x.Id == binary.Id));
            Assert.True(await db.Set<MediaObjectWriteIntent>().AnyAsync(x => x.Id == binary.Id));
            Assert.Null(await journal.ReserveAsync(media.Id, binary.Id, owner, fingerprint));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
