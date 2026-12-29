namespace Modules.System.Identity.Application.Abstractions;

/// <summary>Internal host bridge for a newly prepared avatar, never an arbitrary media selection.</summary>
public interface IUserAvatarMediaWriter
{
    Task<Guid> PrepareAsync(Guid userId, Guid tenantId, byte[] input, string? contentType,
        CancellationToken cancellationToken);
}

public sealed class UserAvatarMediaRejectedException : Exception
{
    public UserAvatarMediaRejectedException() : base("Invalid or unsupported avatar image.") { }
}
