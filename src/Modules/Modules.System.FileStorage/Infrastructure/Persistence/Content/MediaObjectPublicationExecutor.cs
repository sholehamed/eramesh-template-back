using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Content;

// Explicit internal transition, NOT registered, scheduled or exposed over HTTP.
// Dedicated avatars are complete before insertion and cannot be reprocessed by
// the generic job. General-media publication remains disabled until its
// processing/retention coordination is reviewed. Never deletes relational Data.
internal sealed class MediaObjectPublicationExecutor(AppDbContext db, S3MediaObjectStore store)
{
    internal async Task<bool> PublishAvatarVariantAsync(Guid mediaId, Guid binaryId, MediaOwnerScope owner,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (mediaId == Guid.Empty || binaryId == Guid.Empty || owner.UserId == Guid.Empty ||
            owner.TenantId is not Guid tenant || tenant == Guid.Empty)
            return false;
        RequireIndependentContext();

        var rows = EligibleRows(mediaId, binaryId, owner.UserId, tenant);
        var selected = await ReadAsync(rows, ct);
        if (selected is null)
            return false;
        if (selected.Length <= 0 || selected.Length > MediaObjectCopyExecutor.MaximumCopyBytes ||
            !CanonicalHash(selected.Hash) || selected.RowVersion is not { Length: 8 })
            throw new InvalidOperationException("Invalid media publication source.");

        var destination = store.DestinationFingerprint;
        if (!CanonicalHash(destination))
            throw new InvalidOperationException("Object destination is not configured.");
        var address = MediaObjectAddress.Create(owner, mediaId, binaryId, selected.Variant);

        if (selected.Provider == MediaStorageProvider.ObjectStorage)
        {
            // Retry after a committed publication (or ambiguous DB acknowledgement).
            // Historical verification is not sufficient; check current remote bytes.
            if (!address.Matches(selected.Locator))
                throw new InvalidOperationException("Published media locator is invalid.");
            var publishedIntent = await VerifiedIntentAsync(selected, mediaId, binaryId, owner, address,
                destination!, ct);
            await store.CopyVerifiedAsync(address, Stream.Null, selected.Length, selected.Hash!, ct);
            return await IsPublishedAsync(rows, selected, publishedIntent, ct);
        }
        if (selected.Provider != MediaStorageProvider.Relational || selected.Locator is not null)
            throw new InvalidOperationException("Unsupported media publication source.");

        // Captured binary row version predates the full scoped relational byte
        // read and verified remote copy. Any intervening binary mutation rejects
        // this publication; a later retry must read and verify again.
        if (!await new MediaObjectCopyExecutor(db, store).CopyAndVerifyAsync(mediaId, binaryId, owner, ct))
            return false;
        var intent = await VerifiedIntentAsync(selected, mediaId, binaryId, owner, address, destination!, ct);

        RequireIndependentContext();
        // One conditional statement for the active scoped avatar, exact binary
        // and matching verified journal. A later terminal release still wins
        // for reads; no remote or relational deletion is attempted here.
        var changed = await rows.Where(b => b.StorageProvider == MediaStorageProvider.Relational &&
            b.StorageLocator == null && b.RowVersion == selected.RowVersion &&
            b.VariantType == selected.Variant && b.FileSize == selected.Length &&
            b.ContentSha256 == selected.Hash &&
            db.Set<MediaObjectWriteIntent>().Any(j => j.Id == b.Id &&
                j.MediaId == mediaId && j.OwnerUserId == owner.UserId && j.OwnerTenantId == tenant &&
                j.VariantType == selected.Variant && j.ContentLength == selected.Length &&
                j.ContentSha256 == selected.Hash && j.StorageLocator == address.Key &&
                j.DestinationFingerprint == destination && j.CreatedAtUtc == intent.CreatedAtUtc &&
                j.VerifiedAtUtc == intent.VerifiedAtUtc && j.OrphanedAtUtc == null && j.RowVersion == intent.RowVersion))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(b => b.StorageProvider, MediaStorageProvider.ObjectStorage)
                .SetProperty(b => b.StorageLocator, address.Key), ct);

        // A competing actor or changed/deleted source is not success. Caller may
        // retry from a fresh context. No automatic replay of ambiguous updates.
        if (changed != 1)
            return false;
        return await IsPublishedAsync(rows, selected, intent, ct);
    }

    private IQueryable<MediaBinary> EligibleRows(Guid mediaId, Guid binaryId, Guid userId, Guid tenant) =>
        db.MediaBinaries.AsNoTracking().Where(b => b.Id == binaryId && b.MediaId == mediaId &&
            b.Media.Purpose == MediaPurpose.ProfileAvatar && b.Media.OwnerKind == MediaOwnerKind.TenantUser &&
            b.Media.OwnerUserId == userId && b.Media.OwnerTenantId == tenant &&
            b.Media.MediaType == MediaType.Image && b.Media.ProcessingStatus == MediaProcessingStatus.Ready &&
            b.Media.AvatarReleasedAtUtc == null &&
            !db.MediaBinaries.Any(other => other.MediaId == b.MediaId && other.VariantType == b.VariantType &&
                other.Id != b.Id));

    private static Task<Candidate?> ReadAsync(IQueryable<MediaBinary> rows, CancellationToken ct) =>
        rows.Select(b => new Candidate(b.VariantType, b.StorageProvider, b.StorageLocator, b.ContentSha256,
            b.FileSize, b.RowVersion)).SingleOrDefaultAsync(ct);

    private async Task<MediaObjectWriteIntent> VerifiedIntentAsync(Candidate selected, Guid mediaId, Guid binaryId,
        MediaOwnerScope owner, MediaObjectAddress address, string destination, CancellationToken ct)
    {
        var intent = await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == binaryId, ct);
        if (intent is null || intent.OrphanedAtUtc is not null || intent.VerifiedAtUtc is null || intent.VerifiedAtUtc.Value < intent.CreatedAtUtc ||
            intent.MediaId != mediaId || intent.OwnerUserId != owner.UserId || intent.OwnerTenantId != owner.TenantId ||
            intent.VariantType != selected.Variant || intent.ContentLength != selected.Length ||
            intent.ContentSha256 != selected.Hash || !address.Matches(intent.StorageLocator) ||
            intent.DestinationFingerprint != destination || intent.RowVersion is not { Length: 8 })
            throw new InvalidOperationException("Publication requires a matching verified object journal.");
        return intent;
    }

    private async Task<bool> IsPublishedAsync(IQueryable<MediaBinary> rows, Candidate expected,
        MediaObjectWriteIntent intent, CancellationToken ct)
    {
        var current = await ReadAsync(rows, ct);
        if (current is null)
            return false;
        if (current.Provider != MediaStorageProvider.ObjectStorage || current.Locator != intent.StorageLocator ||
            current.Variant != expected.Variant || current.Length != expected.Length || current.Hash != expected.Hash)
            return false;
        var persisted = await db.Set<MediaObjectWriteIntent>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == intent.Id, ct);
        if (persisted is null || persisted.OrphanedAtUtc is not null || persisted.RowVersion is not { Length: 8 } ||
            !persisted.RowVersion.SequenceEqual(intent.RowVersion) ||
            persisted.MediaId != intent.MediaId || persisted.OwnerUserId != intent.OwnerUserId ||
            persisted.OwnerTenantId != intent.OwnerTenantId || persisted.VariantType != intent.VariantType ||
            persisted.StorageLocator != intent.StorageLocator || persisted.DestinationFingerprint != intent.DestinationFingerprint ||
            persisted.ContentLength != intent.ContentLength || persisted.ContentSha256 != intent.ContentSha256 ||
            persisted.CreatedAtUtc != intent.CreatedAtUtc || persisted.VerifiedAtUtc != intent.VerifiedAtUtc)
            throw new InvalidOperationException("Verified journal changed during publication.");
        ct.ThrowIfCancellationRequested();
        return true;
    }

    private void RequireIndependentContext()
    {
        if (db.Database.CurrentTransaction is not null || global::System.Transactions.Transaction.Current is not null ||
            db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Object publication requires an independent clean context.");
    }

    private static bool CanonicalHash(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private sealed record Candidate(MediaVariantType Variant, MediaStorageProvider Provider, string? Locator,
        string? Hash, long Length, byte[] RowVersion);
}
