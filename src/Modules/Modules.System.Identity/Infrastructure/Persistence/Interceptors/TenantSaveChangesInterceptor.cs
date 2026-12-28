using Domain.Shared.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Web.Endpoints;
using Modules.System.Identity.Web.Util;

namespace Modules.System.Identity.Infrastructure.Persistence.Interceptors;

/// <summary>
/// Fail-closed write guard for every IMustHaveTenant record and Role's nullable legacy scope.
/// Read-scope overrides NEVER authorize writes.
/// </summary>
public sealed class TenantSaveChangesInterceptor(
    ITenantContext tenant, TrustedTenantWriteScope trustedWrites) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData, InterceptionResult<int> result)
    {
        GuardWrites(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        GuardWrites(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void GuardWrites(DbContext? context)
    {
        if (context is null) return;

        foreach (var entry in context.ChangeTracker.Entries()
            .Where(e => e.Entity is IMustHaveTenant or Role or CatalogPaymentCode))
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached) continue;

            if (entry.Entity is CatalogPaymentCode paymentCode)
            {
                if (trustedWrites.IsBootstrap) continue;
                if (trustedWrites.HasSettlementIntent)
                {
                    if (!trustedWrites.AllowsSettlementMutation(tenant, paymentCode, entry.State) ||
                        entry.Property(nameof(CatalogPaymentCode.RedeemedOrderId)).OriginalValue is not null ||
                        entry.Property(nameof(CatalogPaymentCode.RedeemedAtUtc)).OriginalValue is not null ||
                        entry.Properties.Any(p => p.IsModified && p.Metadata.Name is not
                            (nameof(CatalogPaymentCode.RedeemedOrderId) or nameof(CatalogPaymentCode.RedeemedAtUtc) or
                             nameof(CatalogPaymentCode.LastModifiedAt) or nameof(CatalogPaymentCode.LastModifiedBy) or
                             nameof(CatalogPaymentCode.LastModifiedByIp))))
                        throw new UnauthorizedAccessException("Payment code redemption exceeds the verified order intent.");
                }
                else if (!trustedWrites.AllowsPaymentCodeAdministration(tenant, paymentCode, entry.State) ||
                    (entry.State == EntityState.Modified &&
                     (entry.Property(nameof(CatalogPaymentCode.RedeemedOrderId)).OriginalValue is not null ||
                      entry.Properties.Any(p => p.IsModified && p.Metadata.Name is not
                          (nameof(CatalogPaymentCode.IsActive) or nameof(CatalogPaymentCode.LastModifiedAt) or
                           nameof(CatalogPaymentCode.LastModifiedBy) or nameof(CatalogPaymentCode.LastModifiedByIp))))))
                    throw new UnauthorizedAccessException("Payment code mutation requires an authorized code-bound operation.");
                continue;
            }

            if (trustedWrites.HasPaymentCodeAdminIntent)
                throw new UnauthorizedAccessException("Payment code administration cannot modify tenant records.");

            var scope = entry.Property(nameof(IMustHaveTenant.TenantId));
            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                var original = (Guid?)scope.OriginalValue;
                if (original != (Guid?)scope.CurrentValue)
                    throw new UnauthorizedAccessException("Tenant reassignment is forbidden.");
            }

            if (trustedWrites.HasSettlementIntent)
            {
                if (entry.Entity is TenantSubscription && entry.State == EntityState.Modified &&
                    (entry.Property(nameof(TenantSubscription.Status)).OriginalValue as string != "Active" ||
                     entry.Properties.Any(p => p.IsModified && p.Metadata.Name is not
                        (nameof(TenantSubscription.Status) or nameof(TenantSubscription.LastModifiedAt) or
                         nameof(TenantSubscription.LastModifiedBy) or nameof(TenantSubscription.LastModifiedByIp)))))
                    throw new UnauthorizedAccessException("An ended subscription's historical period is immutable.");

                if (!trustedWrites.AllowsSettlementMutation(tenant, entry.Entity, entry.State) ||
                    (entry.Entity is TenantPlanOrder &&
                     (entry.Property(nameof(TenantPlanOrder.Status)).OriginalValue as string != "Pending" ||
                      entry.Properties.Any(p => p.IsModified && p.Metadata.Name is not
                          (nameof(TenantPlanOrder.Status) or nameof(TenantPlanOrder.SettledAtUtc) or
                           nameof(TenantPlanOrder.SettlementKind) or nameof(TenantPlanOrder.SettlementReference) or
                           nameof(TenantPlanOrder.LastModifiedBy) or nameof(TenantPlanOrder.LastModifiedAt) or
                           nameof(TenantPlanOrder.LastModifiedByIp))))))
                    throw new UnauthorizedAccessException("Write exceeds the verified order settlement intent.");
                continue;
            }

            if (trustedWrites.IsBootstrap) continue;

            var target = (Guid?)scope.CurrentValue;
            if (entry.State == EntityState.Added && (target is null || target == Guid.Empty))
            {
                target = tenant.ActiveTenantId
                    ?? throw new UnauthorizedAccessException("An active writable tenant is required.");
                scope.CurrentValue = target.Value;
            }

            if (target is not Guid targetTenant || targetTenant == Guid.Empty)
                throw new UnauthorizedAccessException("A writable tenant scope is required.");

            if (trustedWrites.AllowsPlatformTenant(targetTenant))
            {
                // Master-scoped authority alone must never allow direct grant
                // escalation. Explicit grant intents are bound to one target.
                // Assignment links are created or removed, never silently
                // rewritten to a different user, role, group or permission.
                if (entry.State == EntityState.Modified &&
                    entry.Entity is Modules.System.Identity.Domain.Entities.UserRole
                        or Modules.System.Identity.Domain.Entities.GroupRole
                        or Modules.System.Identity.Domain.Entities.UserPermission
                        or Modules.System.Identity.Domain.Entities.UserGroup
                        or Modules.System.Identity.Domain.Entities.RolePermission)
                    throw new UnauthorizedAccessException(
                        "Platform grant reassignment is forbidden; revoke and assign instead.");

                if (!trustedWrites.AllowsPlatformGrantMutation(entry.Entity))
                    throw new UnauthorizedAccessException(
                        "Platform grant mutation requires a verified operation and matching target.");
                continue;
            }

            // A System account cannot pick a TenantId in a request payload and
            // thereby gain permission to write to that tenant.
            if (tenant.IsSystemContext || tenant.UserId is null ||
                targetTenant == Guid.Empty ||
                !tenant.WritableTenantIds.Contains(targetTenant))
            {
                throw new UnauthorizedAccessException("Write denied outside the authorized tenant scope.");
            }

            // FR-12E: tenant write scope alone is NOT grant-management
            // authorization. A target-bound grant intent is required for
            // ordinary Tenant UserRole/RolePermission changes.
            if (entry.Entity is UserRole or RolePermission or UserGroup or GroupRole)
            {
                if (entry.State == EntityState.Modified)
                    throw new UnauthorizedAccessException(
                        "Tenant grant links are immutable; revoke and assign.");

                // Public signup is the only allowed un-audited Owner
                // bootstrap. Both the owner user and Owner role must be NEW
                // in this exact SaveChanges, with the server-provisioned new
                // Tenant. Existing Tenant accounts cannot forge this path.
                if (entry.State == EntityState.Added &&
                    entry.Entity is UserRole initial &&
                    IsNewSignupOwner(context, targetTenant, initial))
                    continue;

                if (entry.State == EntityState.Added &&
                    entry.Entity is RolePermission initialOwnerGrant &&
                    IsNewSignupOwnerPermission(context, targetTenant, initialOwnerGrant))
                    continue;

                if (!trustedWrites.AllowsTenantGrantMutation(entry.Entity))
                    throw new UnauthorizedAccessException(
                        "Tenant grant mutation requires a reviewed, target-bound operation.");
            }

            if (entry.Entity is BranchMembership)
            {
                if (entry.State == EntityState.Deleted ||
                    (entry.State == EntityState.Modified &&
                     (entry.Property(nameof(BranchMembership.UserId)).IsModified ||
                      entry.Property(nameof(BranchMembership.BranchId)).IsModified)) ||
                    !trustedWrites.AllowsTenantGrantMutation(entry.Entity))
                    throw new UnauthorizedAccessException("Branch membership requires a matching reviewed grant operation; revoke instead of delete.");
            }

            // GroupRole/UserGroup now require exact target-bound trusted intents
            // above, while direct UserPermission remains categorically denied.
            // Never let generic CRUD write privileged relationships.
            if (entry.Entity is UserPermission)
                throw new UnauthorizedAccessException(
                    "Tenant group/user permission grants require a dedicated audited API.");
        }
    }

    // The ONLY extra unaudited RolePermission case is the signup transaction
    // that creates a completely new Tenant, User and Owner role together.
    // Permission rows must come from the active, code-owned GLOBAL catalog.
    // Ordinary Tenant role edits remain protected by target-bound audit/CAS.
    private bool IsNewSignupOwnerPermission(
        DbContext db, Guid tenantId, RolePermission grant)
    {
        var signup = db.ChangeTracker.Entries<UserRole>()
            .Where(x => x.State == EntityState.Added &&
                x.Entity.TenantId == tenantId &&
                x.Entity.RoleId == grant.RoleId)
            .Select(x => x.Entity)
            .SingleOrDefault();
        if (signup is null || !IsNewSignupOwner(db, tenantId, signup))
            return false;

        var permission = grant.Permission;
        return grant.TenantId == tenantId &&
            permission is { IsActive: true } &&
            permission.Id == grant.PermissionId &&
            TenantWorkspacePermissionCatalog.IsKnownKey(permission.Code) &&
            permission.Resource is { IsActive: true } resource &&
            resource.Code == TenantPermissionCatalogSync.ResourceCode &&
            resource.Module is { IsActive: true } module &&
            module.Code == TenantPermissionCatalogSync.ModuleCode;
    }

    private bool IsNewSignupOwner(
        DbContext db, Guid tenantId, UserRole assignment)
    {
        if (tenant.UserId != assignment.UserId ||
            tenant.HomeTenantId != tenantId ||
            tenant.ActiveTenantId != tenantId ||
            !tenant.ReadableTenantIds.Contains(tenantId))
            return false;

        var userAdded = db.ChangeTracker.Entries<User>().Any(e =>
            e.State == EntityState.Added &&
            e.Entity.Id == assignment.UserId &&
            e.Entity.TenantId == tenantId &&
            e.Entity.UserType == UserType.Tenant);
        var ownerRoleAdded = db.ChangeTracker.Entries<Role>().Any(e =>
            e.State == EntityState.Added &&
            e.Entity.Id == assignment.RoleId &&
            e.Entity.TenantId == tenantId &&
            e.Entity.Scope == RoleScope.Tenant &&
            e.Entity.NormalizedName == "OWNER");
        var tenantAdded = db.ChangeTracker.Entries<Tenant>().Any(e =>
            e.State == EntityState.Added && e.Entity.Id == tenantId);

        return userAdded && ownerRoleAdded && tenantAdded;
    }
}
