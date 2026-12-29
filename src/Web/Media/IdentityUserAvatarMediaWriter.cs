using Application.Shared.Exceptions;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.Identity.Application.Abstractions;

namespace Server.Media;

/// <summary>Only the live request owner may prepare their own profile image.</summary>
public sealed class IdentityUserAvatarMediaWriter(IAvatarMediaWriter media, IMediaOwnerContext owners)
    : IUserAvatarMediaWriter
{
    public async Task<Guid> PrepareAsync(Guid userId, Guid tenantId, byte[] input, string? contentType,
        CancellationToken cancellationToken)
    {
        var owner = new MediaOwnerScope(userId, tenantId);
        if (userId == Guid.Empty || tenantId == Guid.Empty || owners.GetWriteOwner() != owner)
            throw new ForbiddenAccessException();
        try
        {
            var id = await media.CreateAsync(input, contentType, cancellationToken);
            if (owners.GetWriteOwner() != owner)
                throw new ForbiddenAccessException();
            return id;
        }
        catch (AvatarImageRejectedException)
        {
            throw new UserAvatarMediaRejectedException();
        }
    }
}
