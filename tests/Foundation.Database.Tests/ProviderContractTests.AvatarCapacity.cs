using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Jobs;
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
    public async Task Avatar_storage_capacity_counts_all_dedicated_rows_and_serializes_last_slot()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var db = new AppDbContext(options.Options);
        try
        {
            await db.Database.MigrateAsync();
            var actor = Guid.NewGuid();
            var tenant = Guid.NewGuid();
            var otherTenant = Guid.NewGuid();
            var owner = new MediaOwnerScope(actor, tenant);
            var scope = new AvatarTestOwnerContext { Write = owner };
            var store = new AvatarMediaStore(db, scope);
            var writer = new AvatarMediaWriter(store, scope);
            var png = CreateAvatarFixture(64, 64, SKEncodedImageFormat.Png);
            var webp = CreateAvatarFixture(64, 64, SKEncodedImageFormat.Webp);
            Media Fixture(Guid user, Guid tenantId)
            {
                var media = Media.CreateProfileAvatar(Guid.NewGuid(), "avatar.png", "image/png",
                    png.LongLength, user, tenantId);
                media.AddBinary(MediaBinary.Create(Guid.NewGuid(), media.Id, MediaVariantType.Original,
                    "avatar.png", "image/png", ".png", png));
                media.AddBinary(MediaBinary.Create(Guid.NewGuid(), media.Id, MediaVariantType.Optimized,
                    "optimized.webp", "image/webp", ".webp", webp));
                media.AddBinary(MediaBinary.Create(Guid.NewGuid(), media.Id, MediaVariantType.Thumbnail,
                    "thumbnail.webp", "image/webp", ".webp", webp));
                media.MarkReady(64, 64, null);
                return media;
            }

            var generic = Media.CreateOwned(Guid.NewGuid(), "avatar.png", "image/png", png.LongLength,
                MediaType.Image, actor, tenant);
            generic.MarkReady(64, 64, null);
            var repository = new MediaRepository(db);
            await repository.AddAsync(generic);
            await repository.SaveChangesAsync();
            var bypass = Fixture(actor, tenant);
            await Assert.ThrowsAsync<InvalidOperationException>(() => repository.AddAsync(bypass));
            db.ChangeTracker.Clear();

            var first = await writer.CreateAsync(png, "image/png");
            Assert.True(await new AvatarRetentionReleaseWriter(db, scope).MarkReleasedAsync(first, owner, default));
            // Generic worker must not reprocess a dedicated avatar or expand its variants,
            // even if a stale queue entry arrives; real repository, no processors needed.
            await new MediaProcessingJob(repository, null!, null!, null!).ProcessAsync(first);
            db.ChangeTracker.Clear();

            for (var i = 1; i < AvatarMediaLimits.MaxStoredPerUser - 1; i++)
                await writer.CreateAsync(png, "image/png");

            // Both requests must reach the actual store after advisory preflight,
            // exercising the serializable commit boundary rather than a sequential guard.
            var gate = new AvatarStoreRaceGate();
            async Task<Guid?> Race()
            {
                var requestScope = new AvatarTestOwnerContext { Write = owner };
                await using var independent = new AppDbContext(options.Options);
                var bounded = new AvatarMediaStore(independent, requestScope);
                var concurrent = new AvatarMediaWriter(new GatedAvatarStore(bounded, gate), requestScope);
                try { return await concurrent.CreateAsync(png, "image/png"); }
                catch (AvatarStorageCapacityException) { return null; }
                catch (AvatarStorageContentionException) { return null; }
            }
            var results = await Task.WhenAll(Race(), Race());
            Assert.Single(results.Where(x => x.HasValue));
            Assert.Equal(AvatarMediaLimits.MaxStoredPerUser, await db.Media.CountAsync(m =>
                m.Purpose == MediaPurpose.ProfileAvatar && m.OwnerUserId == actor && m.OwnerTenantId == tenant));
            Assert.Equal(AvatarMediaLimits.MaxStoredPerUser * 3, await db.MediaBinaries.CountAsync());
            Assert.NotNull(await db.Media.AsNoTracking().Where(m => m.Id == first)
                .Select(m => m.AvatarReleasedAtUtc).SingleAsync());

            await Assert.ThrowsAsync<AvatarStorageCapacityException>(() => writer.CreateAsync(png, "image/png"));
            // Direct dedicated store cannot skip the capacity check.
            await Assert.ThrowsAsync<AvatarStorageCapacityException>(() =>
                store.StoreAsync(Fixture(actor, tenant), owner, default));
            Assert.False(db.ChangeTracker.HasChanges());
            Assert.Equal(AvatarMediaLimits.MaxStoredPerUser * 3, await db.MediaBinaries.CountAsync());

            // Fill the rest of the tenant inventory using synthetic rows in the
            // isolated real DB; all other owners remain within their own caps.
            var remaining = AvatarMediaLimits.MaxStoredPerTenant - AvatarMediaLimits.MaxStoredPerUser;
            for (var i = 0; i < remaining; i++)
                db.Media.Add(Fixture(Guid.NewGuid(), tenant));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var fresh = new MediaOwnerScope(Guid.NewGuid(), tenant);
            scope.Write = fresh;
            await Assert.ThrowsAsync<AvatarStorageCapacityException>(() => writer.CreateAsync(png, "image/png"));
            Assert.Equal(AvatarMediaLimits.MaxStoredPerTenant, await db.Media.CountAsync(m =>
                m.Purpose == MediaPurpose.ProfileAvatar && m.OwnerTenantId == tenant));
            Assert.Equal(AvatarMediaLimits.MaxStoredPerTenant * 3, await db.MediaBinaries.CountAsync());

            // Same actor ID in another workspace is a separate exact owner.
            scope.Write = new MediaOwnerScope(actor, otherTenant);
            var independentId = await writer.CreateAsync(png, "image/png");
            Assert.True(await repository.IsOwnedByAsync(independentId, new MediaOwnerScope(actor, otherTenant)));
            Assert.False(await repository.IsOwnedByAsync(independentId, owner));
            Assert.Equal(AvatarMediaLimits.MaxStoredPerTenant * 3 + 3, await db.MediaBinaries.CountAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class AvatarStoreRaceGate
    {
        private int arrivals;
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ArriveAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref arrivals) == 2) release.TrySetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
    }

    private sealed class GatedAvatarStore(IAvatarMediaStore inner, AvatarStoreRaceGate gate) : IAvatarMediaStore
    {
        public Task CheckCapacityAsync(MediaOwnerScope owner, CancellationToken cancellationToken) =>
            inner.CheckCapacityAsync(owner, cancellationToken);

        public async Task StoreAsync(Media media, MediaOwnerScope owner, CancellationToken cancellationToken)
        {
            await gate.ArriveAsync(cancellationToken);
            await inner.StoreAsync(media, owner, cancellationToken);
        }
    }
}
