using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using System.Security.Cryptography;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Content;

// No provider preference or fallback: the scoped selected row alone determines
// the read path. Object reads are fully verified before returning any bytes.
internal sealed class ProviderMediaContentReader(AppDbContext db, Func<S3MediaObjectStore> createStore) : IMediaContentReader
{
    public async Task<MediaDownloadResult?> OpenDownloadStreamAsync(Guid mediaId, MediaVariantType variantType,
        MediaOwnerScope owner, CancellationToken cancellationToken = default)
    {
        if (mediaId == Guid.Empty || owner.UserId == Guid.Empty || owner.TenantId == Guid.Empty)
            return null;

        var selected = await SelectAsync(mediaId, variantType, owner, cancellationToken);
        if (selected is null)
            return null;

        if (selected.Provider == MediaStorageProvider.Relational)
        {
            if (selected.Locator is not null)
                throw new InvalidOperationException("Invalid relational media locator.");
            return await new RelationalMediaContentReader(db).OpenSelectedRelationalAsync(
                mediaId, variantType, owner, selected.Id, cancellationToken);
        }
        if (selected.Provider != MediaStorageProvider.ObjectStorage)
            throw new InvalidOperationException("Unsupported media storage provider.");

        var address = MediaObjectAddress.Create(owner, mediaId, selected.Id, variantType);
        if (selected.Status != MediaProcessingStatus.Ready || !address.Matches(selected.Locator) ||
            selected.Length <= 0 || selected.Length > MediaObjectCopyExecutor.MaximumCopyBytes ||
            !CanonicalHash(selected.Hash))
            throw new InvalidOperationException("Invalid object-backed media metadata.");

        var intent = await VerifiedIntentAsync(selected, owner, mediaId, variantType, cancellationToken);
        using var store = createStore();
        if (!string.Equals(store.DestinationFingerprint, intent.DestinationFingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("Object destination does not match the verified journal.");

        // Exactly sized private memory, no remote bytes sent to HTTP before
        // complete length/hash verification. No unbounded buffer growth.
        var bytes = new byte[checked((int)selected.Length)];
        var transferred = false;
        try
        {
            using (var spool = new MemoryStream(bytes, writable: true))
            {
                await store.CopyVerifiedAsync(address, spool, selected.Length, selected.Hash!, cancellationToken);
                if (spool.Position != selected.Length)
                    throw new IOException("Verified object length changed.");
            }

            // Recheck the selected identity and lifecycle after remote I/O. If
            // release/removal/routing changed, discard instead of falling back.
            if (await SelectAsync(mediaId, variantType, owner, cancellationToken) != selected)
                return null;
            var current = await VerifiedIntentAsync(selected, owner, mediaId, variantType, cancellationToken);
            if (current != intent)
                throw new InvalidOperationException("Verified object identity changed.");
            cancellationToken.ThrowIfCancellationRequested();

            var result = new MediaDownloadResult
            {
                FileName = selected.FileName ?? "file.bin",
                ContentType = selected.ContentType ?? "application/octet-stream",
                ContentLength = selected.Length,
                Content = new PrivateVerifiedStream(bytes)
            };
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
                CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private Task<SelectedVariant?> SelectAsync(Guid mediaId, MediaVariantType variantType, MediaOwnerScope owner,
        CancellationToken ct)
    {
        var kind = owner.TenantId is null ? MediaOwnerKind.SystemUser : MediaOwnerKind.TenantUser;
        return db.MediaBinaries.AsNoTracking().Where(b => b.MediaId == mediaId && b.VariantType == variantType &&
                b.Media.OwnerKind == kind && b.Media.OwnerUserId == owner.UserId &&
                b.Media.OwnerTenantId == owner.TenantId && b.Media.AvatarReleasedAtUtc == null)
            .OrderBy(b => b.Id)
            .Select(b => new SelectedVariant(b.Id, b.StorageProvider, b.StorageLocator, b.ContentSha256,
                b.FileSize, b.FileName, b.ContentType, b.Media.ProcessingStatus))
            .FirstOrDefaultAsync(ct);
    }

    private async Task<VerifiedIdentity> VerifiedIntentAsync(SelectedVariant selected, MediaOwnerScope owner,
        Guid mediaId, MediaVariantType variantType, CancellationToken ct)
    {
        var intent = await db.Set<MediaObjectWriteIntent>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == selected.Id, ct);
        if (intent is null || intent.OrphanedAtUtc is not null || intent.VerifiedAtUtc is null || intent.VerifiedAtUtc.Value < intent.CreatedAtUtc ||
            intent.MediaId != mediaId || intent.OwnerUserId != owner.UserId || intent.OwnerTenantId != owner.TenantId ||
            intent.VariantType != variantType || intent.StorageLocator != selected.Locator ||
            intent.ContentLength != selected.Length || intent.ContentSha256 != selected.Hash ||
            !CanonicalHash(intent.DestinationFingerprint))
            throw new InvalidOperationException("Object-backed media has no matching verified journal.");
        return new VerifiedIdentity(intent.DestinationFingerprint, intent.CreatedAtUtc, intent.VerifiedAtUtc.Value);
    }

    private static bool CanonicalHash(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private sealed record SelectedVariant(Guid Id, MediaStorageProvider Provider, string? Locator, string? Hash,
        long Length, string? FileName, string? ContentType, MediaProcessingStatus Status);
    private sealed record VerifiedIdentity(string DestinationFingerprint, DateTime CreatedAtUtc, DateTime VerifiedAtUtc);

    private sealed class PrivateVerifiedStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                CryptographicOperations.ZeroMemory(bytes);
            base.Dispose(disposing);
        }
    }
}
