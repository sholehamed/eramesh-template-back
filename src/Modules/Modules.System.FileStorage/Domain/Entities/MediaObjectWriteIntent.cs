using Domain.Shared.Entities;
using Modules.System.FileStorage.Domain.Common;

namespace Modules.System.FileStorage.Domain.Entities;

// Durable journal, intentionally independent from the source binary FK.
// Source removal must never discard a possibly written external object identity.
internal sealed class MediaObjectWriteIntent : Entity
{
    private MediaObjectWriteIntent() { }

    internal MediaObjectWriteIntent(Guid binaryId, Guid mediaId, Guid ownerUserId, Guid? ownerTenantId,
        MediaVariantType variantType, string locator, string destinationFingerprint, long contentLength,
        string contentSha256, DateTime createdAtUtc) : base(binaryId)
    {
        MediaId = mediaId;
        OwnerUserId = ownerUserId;
        OwnerTenantId = ownerTenantId;
        VariantType = variantType;
        StorageLocator = locator;
        DestinationFingerprint = destinationFingerprint;
        ContentLength = contentLength;
        ContentSha256 = contentSha256;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid MediaId { get; private set; }
    public Guid OwnerUserId { get; private set; }
    public Guid? OwnerTenantId { get; private set; }
    public MediaVariantType VariantType { get; private set; }
    public string StorageLocator { get; private set; } = null!;
    public string DestinationFingerprint { get; private set; } = null!;
    public long ContentLength { get; private set; }
    public string ContentSha256 { get; private set; } = null!;
    public DateTime CreatedAtUtc { get; private set; }
    // First complete verified readback, not a publish flag or freshness guarantee.
    public DateTime? VerifiedAtUtc { get; private set; }
    // Terminal no-source observation; retain indefinitely for late-write reconciliation.
    public DateTime? OrphanedAtUtc { get; private set; }
}
