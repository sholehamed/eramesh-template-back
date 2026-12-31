using Modules.System.FileStorage.Infrastructure.Jobs;
using Application.Shared.Exceptions;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using SkiaSharp;

namespace Modules.System.FileStorage.Infrastructure.MediaProcessing;

/// <summary>
/// A narrow avatar path: validate actual raster metadata before pixel allocation,
/// fully decode, then reuse the existing image encoder. Never enqueue untrusted
/// avatar payloads or mark a record Ready before all variants are durable.
/// </summary>
public sealed class AvatarMediaWriter(IAvatarMediaStore store, IMediaOwnerContext owners,
    AvatarPublicationQueue? publication = null) : IAvatarMediaWriter
{
    public async Task<Guid> CreateAsync(byte[] input, string? contentType, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Self-profile avatar preparation is tenant-only. No supplied actor or
        // tenant parameter and no SystemAdministrator override.
        var owner = owners.GetWriteOwner();
        if (owner is null || owner.UserId == Guid.Empty || owner.TenantId is not Guid tenant || tenant == Guid.Empty)
            throw new ForbiddenAccessException();

        if (input is null || input.Length == 0 || input.Length > AvatarMediaLimits.MaxInputBytes)
            throw new AvatarImageRejectedException();

        // Fast advisory rejection before expensive decoding. The store repeats
        // the check inside the same serializable transaction as the insert.
        await store.CheckCapacityAsync(owner, cancellationToken);
        using var data = SKData.CreateCopy(input);
        using var codec = SKCodec.Create(data);
        if (codec is null)
            throw new AvatarImageRejectedException();

        // Only single-frame, explicitly allowed raster formats. Do not trust
        // the HTTP MIME, filename, or decoded dimensions supplied by callers.
        var (mime, extension) = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => ("image/jpeg", ".jpg"),
            SKEncodedImageFormat.Png => ("image/png", ".png"),
            SKEncodedImageFormat.Webp => ("image/webp", ".webp"),
            _ => throw new AvatarImageRejectedException()
        };
        var width = codec.Info.Width;
        var height = codec.Info.Height;
        // Static codecs can report zero animation frames; other still-image
        // codecs report one. Reject multi-frame images, not ordinary stills.
        if (!string.Equals(contentType, mime, StringComparison.OrdinalIgnoreCase) ||
            width is < AvatarMediaLimits.MinDimension or > AvatarMediaLimits.MaxDimension ||
            height is < AvatarMediaLimits.MinDimension or > AvatarMediaLimits.MaxDimension ||
            codec.FrameCount is < 0 or > 1)
            throw new AvatarImageRejectedException();

        cancellationToken.ThrowIfCancellationRequested();
        // At most 2048 x 2048 x 4 decoded bytes. Unlike permissive Decode,
        // GetPixels must report full success (truncated inputs are rejected).
        using var bitmap = new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Bgra8888, codec.Info.AlphaType == SKAlphaType.Opaque
                ? SKAlphaType.Opaque : SKAlphaType.Premul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new AvatarImageRejectedException();

        var processed = SkiaSharpImageProcessor.ProcessBitmap(bitmap, cancellationToken);
        if (processed.OptimizedBytes.Length is 0 or > AvatarMediaLimits.MaxOptimizedBytes ||
            processed.ThumbnailBytes.Length is 0 or > AvatarMediaLimits.MaxThumbnailBytes)
            throw new AvatarImageRejectedException();

        // Recheck the trusted scope before writing, even if the request context
        // was changed by another internal action during asynchronous composition.
        cancellationToken.ThrowIfCancellationRequested();
        if (owners.GetWriteOwner() != owner)
            throw new ForbiddenAccessException();

        var id = Guid.CreateVersion7();
        var originalName = "avatar" + extension;
        var media = Media.CreateProfileAvatar(id, originalName, mime, input.LongLength,
            owner.UserId, tenant);
        media.AddBinary(MediaBinary.Create(Guid.NewGuid(), id, MediaVariantType.Original,
            originalName, mime, extension, input));
        media.AddBinary(MediaBinary.Create(Guid.NewGuid(), id, MediaVariantType.Optimized,
            processed.OptimizedFileName, processed.OptimizedContentType, processed.OptimizedExtension, processed.OptimizedBytes));
        media.AddBinary(MediaBinary.Create(Guid.NewGuid(), id, MediaVariantType.Thumbnail,
            processed.ThumbnailFileName, processed.ThumbnailContentType, processed.ThumbnailExtension, processed.ThumbnailBytes));
        media.MarkReady(width, height, null);
        await store.StoreAsync(media, owner, cancellationToken);
        publication?.TryQueue(id, media.Binaries.Select(binary => binary.Id).ToArray(), owner.UserId, tenant);
        return id;
    }
}
