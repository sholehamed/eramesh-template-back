using Modules.System.FileStorage.Domain.Entities;

namespace Modules.System.FileStorage.Application.Abstraction.Interfaces;

/// <summary>Dedicated avatar persistence; a preflight is advisory, the transactional
/// store independently enforces the same capacity before inserting any bytes.</summary>
public interface IAvatarMediaStore
{
    Task CheckCapacityAsync(MediaOwnerScope owner, CancellationToken cancellationToken);
    Task StoreAsync(Media media, MediaOwnerScope owner, CancellationToken cancellationToken);
}

public sealed class AvatarStorageCapacityException : Exception
{
    public AvatarStorageCapacityException() : base("Avatar storage capacity reached.") { }
}

public sealed class AvatarStorageContentionException : Exception
{
    public AvatarStorageContentionException() : base("Avatar storage is busy. Retry later.") { }
}
