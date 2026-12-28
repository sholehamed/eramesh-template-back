using Domain.Shared.Common;
using Domain.Shared.Entities;

namespace Modules.System.Identity.Domain.Entities;

/// <summary>Explicit ordinary-member branch allocation. Revocation keeps the audited record.</summary>
public sealed class BranchMembership : AuditableEntity, IMustHaveTenant
{
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = default!;
    public Guid BranchId { get; set; }
    public Branch Branch { get; set; } = default!;
    public bool IsAssigned { get; set; }
}
