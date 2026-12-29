using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.Identity.Application.Abstractions;

namespace Server.Media;

/// <summary>
/// Bridges the existing request-scoped Identity context to FileStorage.
/// No headers, DTO fields, role overrides or disabled-filter bypass.
/// </summary>
public sealed class IdentityMediaOwnerContext(ITenantContext tenantContext) : IMediaOwnerContext
{
    public MediaOwnerScope? GetReadOwner() => Resolve(requireWrite: false);
    public MediaOwnerScope? GetWriteOwner() => Resolve(requireWrite: true);

    private MediaOwnerScope? Resolve(bool requireWrite)
    {
        if (tenantContext.IsFilterDisabled ||
            tenantContext.UserId is not Guid userId || userId == Guid.Empty)
            return null;

        if (tenantContext.IsSystemContext)
        {
            return tenantContext.HomeTenantId is null && tenantContext.ActiveTenantId is null
                ? new MediaOwnerScope(userId, null)
                : null;
        }

        // Identity currently prohibits switching away from the home tenant.
        // Do not widen this policy merely because another tenant is readable.
        if (tenantContext.HomeTenantId is not Guid homeTenant || homeTenant == Guid.Empty ||
            tenantContext.ActiveTenantId != homeTenant ||
            !tenantContext.ReadableTenantIds.Contains(homeTenant) ||
            (requireWrite && !tenantContext.WritableTenantIds.Contains(homeTenant)))
            return null;

        return new MediaOwnerScope(userId, homeTenant);
    }
}
