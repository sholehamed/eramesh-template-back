using Domain.Shared.Common;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Web.Util;

/// <summary>
/// Explicit, request-local scope for product operations, not branch administration.
/// Resolve again for each operation; the browser preference alone never grants access.
/// This scope constrains queries and new records, but is not an endpoint permission
/// or a substitute for persistence-level protection of existing records.
/// </summary>
public sealed class TenantOperationalBranchScope
{
    private TenantOperationalBranchScope(Guid tenantId, Guid branchId, bool canWrite)
    {
        TenantId = tenantId;
        BranchId = branchId;
        CanWrite = canWrite;
    }

    public Guid TenantId { get; }
    public Guid BranchId { get; }
    public bool CanWrite { get; }

    public static async Task<TenantOperationalBranchScope?> ResolveAsync(
        ITenantContext current, IdentityDbContext db, HttpContext http, CancellationToken ct)
    {
        if (current.IsFilterDisabled) return null;
        var preferred = http.Features.Get<ITenantBranchPreference>()?.Read();
        var context = await TenantBranchContextReader.ReadAsync(current, db, preferred, ct);
        if (context is null || context.SelectedBranchId is not Guid branch || branch == Guid.Empty)
            return null;

        // Do not silently redirect an operation to a different branch when an
        // old cookie points at a revoked branch (even if now only one remains).
        // The existing self-context GET clears the stale preference and reports
        // the current selection so the browser can recover deliberately.
        if (preferred is Guid requested && requested != branch)
            return null;

        return new(context.TenantId, branch, current.WritableTenantIds.Contains(context.TenantId));
    }

    public IQueryable<TEntity> Restrict<TEntity>(IQueryable<TEntity> query)
        where TEntity : class, IMustHaveTenant, IMustHaveBranch
        => query.Where(entity => entity.TenantId == TenantId && entity.BranchId == BranchId);

    /// <summary>Only for NEW entities, never for attached or existing records.</summary>
    public void StampNew<TEntity>(TEntity entity)
        where TEntity : class, IMustHaveTenant, IMustHaveBranch
    {
        if (!CanWrite ||
            (entity.TenantId != Guid.Empty && entity.TenantId != TenantId) ||
            (entity.BranchId != Guid.Empty && entity.BranchId != BranchId))
            throw new UnauthorizedAccessException("Write denied outside the active operational branch.");

        entity.TenantId = TenantId;
        entity.BranchId = BranchId;
    }
}
