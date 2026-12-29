using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;
using System.Security.Cryptography;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Content;

// Internal, not registered or scheduled. A true result confirms current object
// bytes and a durable verification fact; the relational row remains authoritative.
internal sealed class MediaObjectCopyExecutor(AppDbContext db, S3MediaObjectStore store)
{
    // Match the existing buffered upload ceiling. Larger processed/legacy
    // variants require a dedicated bounded spool policy before activation.
    internal const int MaximumCopyBytes = 16 * 1024 * 1024;

    internal async Task<bool> CopyAndVerifyAsync(Guid mediaId, Guid binaryId, MediaOwnerScope owner,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fingerprint = store.DestinationFingerprint
            ?? throw new InvalidOperationException("Object destination is not configured.");
        var journal = new MediaObjectWriteIntentRepository(db);
        var intent = await journal.ReserveAsync(mediaId, binaryId, owner, fingerprint, ct);
        if (intent is null)
            return false;
        if (intent.ContentLength > MaximumCopyBytes)
            throw new InvalidOperationException("Object source exceeds the bounded copy policy.");

        var address = MediaObjectAddress.Create(owner, mediaId, binaryId, intent.VariantType);
        if (!address.Matches(intent.StorageLocator))
            throw new InvalidOperationException("Object reservation has an invalid locator.");

        // Read exact persisted variant on its own scoped connection. Release it
        // before any remote I/O; no DB transaction held across the network.
        var bytes = new byte[checked((int)intent.ContentLength)];
        try
        {
            var download = await new RelationalMediaContentReader(db).OpenReservedSourceAsync(intent, ct);
            if (download is null)
                return false;
            await using (var source = download.Content)
            {
                if (download.ContentLength != intent.ContentLength)
                    throw new IOException("Reserved source length changed.");
                await source.ReadExactlyAsync(bytes.AsMemory(), ct);
                if (await source.ReadAsync(new byte[1].AsMemory(), ct) != 0 ||
                    !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(intent.ContentSha256)))
                    throw new IOException("Reserved source content integrity check failed.");
            }

            // Revalidate after closing the read connection. A later source
            // deletion leaves an independent journal for reconciliation,
            // and no locator is published or relational bytes deleted here.
            if (await journal.ReserveAsync(mediaId, binaryId, owner, fingerprint, ct) is null)
                return false;

            // Recover a successful PUT whose acknowledgement was lost, or an
            // earlier verified copy. Never overwrite or accept a corrupt key.
            if (!await store.TryConfirmAsync(address, intent.ContentLength, intent.ContentSha256, ct))
            {
                using var spool = new MemoryStream(bytes, writable: false);
                await store.PutVerifiedAsync(address, spool, intent.ContentLength, intent.ContentSha256, ct);
            }

            // Do not return success until verification is durably recorded.
            // If this write fails after S3 succeeded, a fresh retry rechecks S3.
            await journal.RecordVerifiedCopyAsync(intent, ct);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
