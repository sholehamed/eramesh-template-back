namespace Modules.System.FileStorage.Application.Abstraction.Interfaces;

/// <summary>Trusted host-resolved owner, never a request DTO.</summary>
public sealed record MediaOwnerScope(Guid UserId, Guid? TenantId);

public interface IMediaOwnerContext
{
    MediaOwnerScope? GetReadOwner();
    MediaOwnerScope? GetWriteOwner();
}
