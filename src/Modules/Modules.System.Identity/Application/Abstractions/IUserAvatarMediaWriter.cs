namespace Modules.System.Identity.Application.Abstractions;

/// <summary>Internal host bridge for a newly prepared avatar, never an arbitrary media selection.</summary>
public interface IUserAvatarMediaWriter
{
    Task<Guid> PrepareAsync(Guid userId, Guid tenantId, byte[] input, string? contentType,
        CancellationToken cancellationToken);

    // Only call after a definitive no-bind or successful replacement; best
    // effort, never throw a maintenance failure over a known Identity outcome.
    Task<bool> TryReleaseTerminalAsync(Guid userId, Guid tenantId, Guid mediaId,
        CancellationToken cancellationToken);
}

public sealed class UserAvatarMediaRejectedException : Exception
{
    public UserAvatarMediaRejectedException() : base("Invalid or unsupported avatar image.") { }
}

public sealed class UserAvatarStorageCapacityException : Exception
{
    public UserAvatarStorageCapacityException() : base("Avatar storage capacity reached.") { }
}

public sealed class UserAvatarStorageContentionException : Exception
{
    public UserAvatarStorageContentionException() : base("Avatar storage is busy. Retry later.") { }
}

/// <summary>System self only. The caller must validate the live account and binding version.</summary>
public interface ISystemSelfAvatarWriter
{
    Task<Guid> PrepareSystemAsync(Guid userId, byte[] input, string? contentType, CancellationToken cancellationToken);
    Task<bool> ReleaseSystemAsync(Guid userId, Guid mediaId, CancellationToken cancellationToken);
}
