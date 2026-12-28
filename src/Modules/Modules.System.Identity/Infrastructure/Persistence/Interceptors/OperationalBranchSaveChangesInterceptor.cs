using Domain.Shared.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Modules.System.Identity.Web.Util;

namespace Modules.System.Identity.Infrastructure.Persistence.Interceptors;

/// <summary>
/// Opt-in product-context guard. Always install it, including when there is no
/// verified operation scope. Both ownership columns must be concurrency tokens:
/// EF must compare them against the actual row even for a detached update/delete.
/// Administrative entities without IMustHaveBranch are unaffected.
/// </summary>
public sealed class OperationalBranchSaveChangesInterceptor(TenantOperationalBranchScope? scope)
    : SaveChangesInterceptor
{
    /// <summary>Call after product mappings; does not alter current Identity mappings.</summary>
    public static void ConfigureModel(ModelBuilder builder)
    {
        foreach (var type in builder.Model.GetEntityTypes())
        {
            if (!typeof(IMustHaveBranch).IsAssignableFrom(type.ClrType)) continue;
            if (!typeof(IMustHaveTenant).IsAssignableFrom(type.ClrType) || type.IsOwned())
                throw new InvalidOperationException("Operational branch entities must own both scope columns.");
            foreach (var name in new[] { nameof(IMustHaveTenant.TenantId), nameof(IMustHaveBranch.BranchId) })
            {
                var property = type.FindProperty(name);
                if (property is null || property.ClrType != typeof(Guid) || property.IsShadowProperty())
                    throw new InvalidOperationException("Operational branch scope requires mapped Guid properties.");
                property.IsConcurrencyToken = true;
            }
        }
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData, InterceptionResult<int> result)
    {
        Guard(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Guard(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void Guard(DbContext? db)
    {
        if (db is null) return;
        // Force detection even if a product context has disabled automatic detection.
        db.ChangeTracker.DetectChanges();
        foreach (var entry in db.ChangeTracker.Entries()
            .Where(e => e.Entity is IMustHaveBranch &&
                (e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)).ToArray())
        {
            if (entry.Entity is not IMustHaveTenant ||
                scope is null || !scope.CanWrite)
                throw new UnauthorizedAccessException("An active writable operational branch is required.");

            var tenant = entry.Property(nameof(IMustHaveTenant.TenantId));
            var branch = entry.Property(nameof(IMustHaveBranch.BranchId));
            if (!tenant.Metadata.IsConcurrencyToken || !branch.Metadata.IsConcurrencyToken ||
                tenant.Metadata.ValueGenerated != ValueGenerated.Never ||
                branch.Metadata.ValueGenerated != ValueGenerated.Never)
                throw new InvalidOperationException("Operational scope columns must be non-generated concurrency tokens.");

            if (entry.State == EntityState.Added)
            {
                if (((Guid)tenant.CurrentValue! != Guid.Empty && (Guid)tenant.CurrentValue! != scope.TenantId) ||
                    ((Guid)branch.CurrentValue! != Guid.Empty && (Guid)branch.CurrentValue! != scope.BranchId))
                    throw new UnauthorizedAccessException("New record is outside the operational branch.");
                tenant.CurrentValue = scope.TenantId;
                branch.CurrentValue = scope.BranchId;
                continue;
            }

            // Require both original and current values to match the verified scope.
            // Detached originals can be forged; the two concurrency predicates
            // independently verify actual stored ownership in UPDATE/DELETE.
            if ((Guid)tenant.OriginalValue! != scope.TenantId ||
                (Guid)tenant.CurrentValue! != scope.TenantId ||
                (Guid)branch.OriginalValue! != scope.BranchId ||
                (Guid)branch.CurrentValue! != scope.BranchId)
                throw new UnauthorizedAccessException("Operational branch reassignment or foreign write is forbidden.");

            if (entry.State == EntityState.Modified)
            {
                tenant.IsModified = false;
                branch.IsModified = false;
            }
        }
    }
}
