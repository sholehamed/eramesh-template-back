using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.Identity.Application.Abstractions;

namespace Server.Media;

/// <summary>Identity verified the entity binding and permission; FileStorage verifies the target owner.</summary>
public sealed class IdentityUserAvatarMediaReader(IMediaRepository repository) : IUserAvatarMediaReader, ISystemSelfAvatarReader
{
    public Task<UserAvatarMedia?> OpenThumbnailAsync(Guid mediaId, Guid userId, Guid tenantId,
        CancellationToken cancellationToken) =>
        OpenOwnedAsync(mediaId, userId, tenantId, cancellationToken);

    public Task<UserAvatarMedia?> OpenSystemThumbnailAsync(Guid mediaId, Guid userId,
        CancellationToken cancellationToken) =>
        OpenOwnedAsync(mediaId, userId, null, cancellationToken);

    private async Task<UserAvatarMedia?> OpenOwnedAsync(Guid mediaId, Guid userId, Guid? tenantId,
        CancellationToken cancellationToken)
    {
        if (mediaId == Guid.Empty || userId == Guid.Empty || tenantId == Guid.Empty)
            return null;

        var owner = new MediaOwnerScope(userId, tenantId);
        if (!await repository.IsOwnedByAsync(mediaId, owner, cancellationToken))
            return null;

        var result = await repository.OpenDownloadStreamAsync(mediaId, MediaVariantType.Thumbnail,
            owner, cancellationToken);
        if (result is null)
            return null;

        var contentType = result.ContentType?.ToLowerInvariant();
        if (contentType is not ("image/jpeg" or "image/png" or "image/webp"))
        {
            await result.DisposeAsync();
            return null;
        }

        // Results.File owns the stream on success.
        return new UserAvatarMedia(result.Content, contentType);
    }
}
