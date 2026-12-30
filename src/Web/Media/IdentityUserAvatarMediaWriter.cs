using Application.Shared.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.Identity.Application.Abstractions;

namespace Server.Media;

/// <summary>Only the live request owner may prepare their own profile image.</summary>
public sealed class IdentityUserAvatarMediaWriter(IAvatarMediaWriter media, IMediaOwnerContext owners,
    IAvatarMediaReleaseWriter releases, IdentityDbContext identity, ILogger<IdentityUserAvatarMediaWriter> logger)
    : IUserAvatarMediaWriter, ISystemSelfAvatarWriter
{
    public Task<Guid> PrepareAsync(Guid userId, Guid tenantId, byte[] input, string? contentType,
        CancellationToken cancellationToken) =>
        PrepareOwnedAsync(userId, tenantId, input, contentType, cancellationToken);

    public Task<Guid> PrepareSystemAsync(Guid userId, byte[] input, string? contentType,
        CancellationToken cancellationToken) =>
        PrepareOwnedAsync(userId, null, input, contentType, cancellationToken);

    private async Task<Guid> PrepareOwnedAsync(Guid userId, Guid? tenantId, byte[] input, string? contentType,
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
        catch (AvatarStorageCapacityException)
        {
            throw new UserAvatarStorageCapacityException();
        }
        catch (AvatarStorageContentionException)
        {
            throw new UserAvatarStorageContentionException();
        }
    }
    public Task<bool> TryReleaseTerminalAsync(Guid userId, Guid tenantId, Guid mediaId,
        CancellationToken cancellationToken) => ReleaseOwnedAsync(userId, tenantId, mediaId, cancellationToken);

    public Task<bool> ReleaseSystemAsync(Guid userId, Guid mediaId, CancellationToken cancellationToken) =>
        ReleaseOwnedAsync(userId, null, mediaId, cancellationToken);

    private async Task<bool> ReleaseOwnedAsync(Guid userId, Guid? tenantId, Guid mediaId,
        CancellationToken cancellationToken)
    {
        var owner = new MediaOwnerScope(userId, tenantId);
        if (mediaId == Guid.Empty || userId == Guid.Empty || tenantId == Guid.Empty ||
            owners.GetWriteOwner() != owner || identity.Database.CurrentTransaction is not null ||
            cancellationToken.IsCancellationRequested)
            return false;
        try
        {
            // Users have no tenant query filter. Check ALL persisted bindings,
            // including inactive, historical and foreign users; do not project identities.
            // Terminal IDs are single-use; no request accepts a media ID for rebinding.
            if (await identity.Users.AsNoTracking().AnyAsync(u => u.ImageId == mediaId, cancellationToken) ||
                owners.GetWriteOwner() != owner)
                return false;
            return await releases.MarkReleasedAsync(mediaId, owner, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            // Retention is non-critical after a known commit/failure. Preserve
            // the outcome and leave unreleased data for later reconciliation.
            // Do not log media IDs, user IDs, SQL parameters or exception text.
            logger.LogWarning("Avatar terminal release deferred ({FailureType}).", exception.GetType().Name);
            return false;
        }
    }
}
