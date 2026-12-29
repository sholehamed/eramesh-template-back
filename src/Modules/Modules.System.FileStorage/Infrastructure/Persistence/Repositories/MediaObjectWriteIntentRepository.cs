using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

// Internal reservation only: no SDK call or storage cutover in this increment.
// A future executor must reserve durably before any external write.
internal sealed class MediaObjectWriteIntentRepository(AppDbContext db)
{
    internal async Task<MediaObjectWriteIntent?> ReserveAsync(Guid mediaId, Guid binaryId,
        MediaOwnerScope owner, string destinationFingerprint, CancellationToken ct = default)
    {
        if (mediaId == Guid.Empty || binaryId == Guid.Empty || owner.UserId == Guid.Empty ||
            owner.TenantId == Guid.Empty || !CanonicalHash(destinationFingerprint))
            throw new ArgumentException("Invalid object write reservation.");

        if (db.Database.CurrentTransaction is not null || global::System.Transactions.Transaction.Current is not null ||
            db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Reservation requires an independent clean context.");

        var kind = owner.TenantId is null ? MediaOwnerKind.SystemUser : MediaOwnerKind.TenantUser;
        // Project only trusted metadata, never load Data or accept a caller key/hash.
        var source = await db.MediaBinaries.AsNoTracking().Where(b =>
            b.Id == binaryId && b.MediaId == mediaId && b.Media.OwnerKind == kind &&
            b.Media.OwnerUserId == owner.UserId && b.Media.OwnerTenantId == owner.TenantId &&
            b.Media.AvatarReleasedAtUtc == null && b.Media.ProcessingStatus == MediaProcessingStatus.Ready &&
            b.StorageProvider == MediaStorageProvider.Relational && b.StorageLocator == null)
            .Select(b => new { b.VariantType, b.FileSize, b.ContentSha256 })
            .SingleOrDefaultAsync(ct);
        if (source is null)
            return null;
        if (source.FileSize <= 0 || !CanonicalHash(source.ContentSha256))
            throw new InvalidOperationException("Source variant has no canonical reservation metadata.");

        var address = MediaObjectAddress.Create(owner, mediaId, binaryId, source.VariantType);
        var existing = await db.Set<MediaObjectWriteIntent>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == binaryId, ct);
        if (existing is not null)
        {
            if (existing.MediaId != mediaId || existing.OwnerUserId != owner.UserId ||
                existing.OwnerTenantId != owner.TenantId || existing.VariantType != source.VariantType ||
                !address.Matches(existing.StorageLocator) ||
                existing.DestinationFingerprint != destinationFingerprint ||
                existing.ContentLength != source.FileSize || existing.ContentSha256 != source.ContentSha256)
                throw new InvalidOperationException("Object write reservation conflicts with persisted intent.");
            return existing;
        }

        // Must be committed independently before starting any external work.
        // On concurrent insert, PK failure is not success; retry from a new
        // short-lived context and revalidate the exact persisted identity.
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10)); // PostgreSQL timestamp precision.
        var intent = new MediaObjectWriteIntent(binaryId, mediaId, owner.UserId, owner.TenantId,
            source.VariantType, address.Key, destinationFingerprint, source.FileSize,
            source.ContentSha256!, now);
        db.Set<MediaObjectWriteIntent>().Add(intent);
        await db.SaveChangesAsync(ct);
        return intent;
    }

    private static bool CanonicalHash(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
}
