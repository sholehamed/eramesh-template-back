namespace Modules.System.FileStorage.Application.Abstraction.Interfaces;

/// <summary>Internal terminal marker only; the composing Identity operation must prove
/// that the dedicated avatar ID can never be bound again. Does not delete bytes.</summary>
public interface IAvatarMediaReleaseWriter
{
    Task<bool> MarkReleasedAsync(Guid mediaId, MediaOwnerScope owner, CancellationToken cancellationToken);
}
