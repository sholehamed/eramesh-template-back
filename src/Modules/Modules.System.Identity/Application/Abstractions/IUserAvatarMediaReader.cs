namespace Modules.System.Identity.Application.Abstractions;

/// <summary>Internal host bridge. Only call with a verified persisted User.ImageId binding.</summary>
public interface IUserAvatarMediaReader
{
    Task<UserAvatarMedia?> OpenThumbnailAsync(Guid mediaId, Guid userId, Guid tenantId,
        CancellationToken cancellationToken);
}

/// <summary>For a verified system self-profile binding only. Never resolves tenant media.</summary>
public interface ISystemSelfAvatarReader
{
    Task<UserAvatarMedia?> OpenSystemThumbnailAsync(Guid mediaId, Guid userId,
        CancellationToken cancellationToken);
}

/// <summary>The successful caller owns Content; no raw originals or storage locators.</summary>
public sealed record UserAvatarMedia(Stream Content, string ContentType);
