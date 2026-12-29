using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

// Internal journal; never publishes a locator or removes relational bytes.
// Only the copy executor records verification after full object readback.
internal sealed class MediaObjectWriteIntentRepository(AppDbContext db)
{
    internal async Task<MediaObjectWriteIntent?> ReserveAsync(Guid mediaId, Guid binaryId,
        MediaOwnerScope owner, string destinationFingerprint, CancellationToken ct = default)
    {
        if (mediaId == Guid.Empty || binaryId == Guid.Empty || owner.UserId == Guid.Empty ||
            owner.TenantId == Guid.Empty || !CanonicalHash(destinationFingerprint))
            throw new ArgumentException("Invalid object write reservation.");

        RequireIndependentContext();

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
            if (existing.OrphanedAtUtc is not null)
                throw new InvalidOperationException("Object reservation is terminal.");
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
        db.Entry(intent).State = EntityState.Detached;
        return intent;
    }

    // Record the first successful full readback, not a publication flag or a
    // guarantee of future object availability. A deleted source may leave an
    // orphan; recording its copy fact preserves reconciliation evidence.
    // Called only after independently verified object bytes.
    internal async Task RecordVerifiedCopyAsync(MediaObjectWriteIntent intent, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RequireIndependentContext();

        var query = db.Set<MediaObjectWriteIntent>().AsNoTracking().Where(x => x.Id == intent.Id);
        var persisted = await query.SingleOrDefaultAsync(ct);
        if (!SameIdentity(persisted, intent) || persisted!.OrphanedAtUtc is not null)
            throw new InvalidOperationException("Object verification conflicts with persisted intent.");
        if (persisted!.VerifiedAtUtc is not null)
            return; // Caller has reverified current bytes, preserve the first verification time.

        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10));
        if (now < intent.CreatedAtUtc)
            throw new InvalidOperationException("Object verification clock predates reservation.");

        // Conditional transition on the entire immutable identity, not just ID.
        // Concurrent verifiers may race; exactly one sets the first timestamp.
        var changed = await query.Where(x => x.VerifiedAtUtc == null && x.OrphanedAtUtc == null &&
            x.MediaId == intent.MediaId && x.OwnerUserId == intent.OwnerUserId &&
            x.OwnerTenantId == intent.OwnerTenantId && x.VariantType == intent.VariantType &&
            x.StorageLocator == intent.StorageLocator && x.DestinationFingerprint == intent.DestinationFingerprint &&
            x.ContentLength == intent.ContentLength && x.ContentSha256 == intent.ContentSha256 &&
            x.CreatedAtUtc == intent.CreatedAtUtc)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VerifiedAtUtc, (DateTime?)now), ct);
        if (changed == 1)
            return;

        persisted = await query.SingleOrDefaultAsync(ct);
        if (!SameIdentity(persisted, intent) || persisted!.VerifiedAtUtc is null || persisted.OrphanedAtUtc is not null)
            throw new InvalidOperationException("Object verification was not durably recorded.");
    }

    private static bool SameIdentity(MediaObjectWriteIntent? persisted, MediaObjectWriteIntent expected) =>
        persisted is not null && persisted.Id == expected.Id && persisted.MediaId == expected.MediaId &&
        persisted.OwnerUserId == expected.OwnerUserId && persisted.OwnerTenantId == expected.OwnerTenantId &&
        persisted.VariantType == expected.VariantType && persisted.StorageLocator == expected.StorageLocator &&
        persisted.DestinationFingerprint == expected.DestinationFingerprint &&
        persisted.ContentLength == expected.ContentLength && persisted.ContentSha256 == expected.ContentSha256 &&
        persisted.CreatedAtUtc == expected.CreatedAtUtc;

    private void RequireIndependentContext()
    {
        if (db.Database.CurrentTransaction is not null || global::System.Transactions.Transaction.Current is not null ||
            db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Object journal requires an independent clean context.");
    }

    private static bool CanonicalHash(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
}
