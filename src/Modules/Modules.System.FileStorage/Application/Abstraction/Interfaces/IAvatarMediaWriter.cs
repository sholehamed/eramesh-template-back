namespace Modules.System.FileStorage.Application.Abstraction.Interfaces;

/// <summary>Internal synchronous preparation of a bounded, owned avatar. Does not bind a profile.</summary>
public interface IAvatarMediaWriter
{
    Task<Guid> CreateAsync(byte[] input, string? contentType, CancellationToken cancellationToken = default);
}

public sealed class AvatarImageRejectedException : Exception
{
    public AvatarImageRejectedException() : base("Invalid or unsupported avatar image.") { }
}

public static class AvatarMediaLimits
{
    public const int MaxInputBytes = 2 * 1024 * 1024;
    public const int MinDimension = 16;
    public const int MaxDimension = 2048;
    public const int MaxOptimizedBytes = 4 * 1024 * 1024;
    public const int MaxThumbnailBytes = 512 * 1024;
    // Temporary operational guard, independent of commercial plan quotas.
    public const int MaxStoredPerUser = 8;
    public const int MaxStoredPerTenant = 128;
}
