using System.Data;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

public sealed class TenantMemberProfileValidationException(string message) : Exception(message);
public sealed class TenantMemberProfileConflictException : Exception;

/// <summary>Owner-only names update, independent of login identifiers and activation.</summary>
public static class TenantMemberProfileWriter
{
    public sealed record UpdateRequest(string? FirstName, string? LastName, string? ExpectedVersion);
    public sealed record Profile(Guid Id, string UserName, string? FirstName, string? LastName, string Version);

    public static Task<bool> CanUpdateAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
        => CanManageAsync(current, db, TenantWorkspacePermissionCatalog.MembersUpdate,
            "tenant.workspace.members.update", ct);

    internal static async Task<bool> CanManageAsync(ITenantContext current, IdentityDbContext db,
        string permission, string uiKey, CancellationToken ct)
    {
        if (!TenantSecuritySql.Supports(db) || current.IsSystemContext ||
            current.UserId is not Guid actor || actor == Guid.Empty ||
            current.ActiveTenantId is not Guid tenantId || tenantId == Guid.Empty ||
            current.HomeTenantId != tenantId || !current.WritableTenantIds.Contains(tenantId) ||
            !current.ReadableTenantIds.Contains(tenantId))
            return false;
        var registered = await db.Permissions.AsNoTracking().Where(p =>
            p.Code == permission && p.IsActive &&
            p.Resource != null && p.Resource.IsActive && p.Resource.Code == TenantPermissionCatalogSync.ResourceCode &&
            p.Resource.Module != null && p.Resource.Module.IsActive &&
            p.Resource.Module.Code == TenantPermissionCatalogSync.ModuleCode &&
            db.PermissionUiResources.Count(l => l.PermissionId == p.Id) == 1 &&
            db.PermissionUiResources.Any(l => l.PermissionId == p.Id && l.UiResource != null &&
                l.UiResource.IsActive && l.UiResource.ResourceId == p.ResourceId &&
                l.UiResource.Key == uiKey &&
                l.UiResource.Type == UiResourceType.ACTION && l.UiResource.Description == null))
            .CountAsync(ct);
        return registered == 1 &&
            await TenantWorkspacePermissionEvaluator.AllowsAsync(current, db, TenantWorkspacePermissionCatalog.MembersRead, ct) &&
            await TenantWorkspacePermissionEvaluator.AllowsAsync(current, db, permission, ct) &&
            await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct);
    }

    public static IQueryable<User> Eligible(IdentityDbContext db, Guid tenantId, Guid actor) =>
        db.Users.Where(u => u.TenantId == tenantId && u.UserType == UserType.Tenant && u.Id != actor &&
            !db.UserRoles.Any(ur => ur.TenantId == tenantId && ur.UserId == u.Id &&
                ur.Role.TenantId == tenantId && ur.Role.NormalizedName == "OWNER" && ur.Role.Scope != RoleScope.System) &&
            !db.UserGroups.Any(ug => ug.TenantId == tenantId && ug.UserId == u.Id &&
                ug.Group.TenantId == tenantId && db.GroupRoles.Any(gr => gr.TenantId == tenantId &&
                    gr.GroupId == ug.GroupId && gr.Role.TenantId == tenantId &&
                    gr.Role.NormalizedName == "OWNER" && gr.Role.Scope != RoleScope.System)));

    private static Profile View(User u) => new(u.Id, u.UserName, u.FirstName, u.LastName,
        u.RowVersion is { Length: 8 } ? Convert.ToBase64String(u.RowVersion) : "");

    public static async Task<Profile?> ReadAsync(ITenantContext current, IdentityDbContext db, Guid id, CancellationToken ct)
    {
        if (!await CanUpdateAsync(current, db, ct)) throw new UnauthorizedAccessException();
        var user = await Eligible(db, current.ActiveTenantId!.Value, current.UserId!.Value)
            .AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct);
        return user is null ? null : View(user);
    }

    public static async Task<Profile?> UpdateAsync(ITenantContext current, IdentityDbContext db, Guid id,
        UpdateRequest? request, CancellationToken ct)
    {
        if (!await CanUpdateAsync(current, db, ct)) throw new UnauthorizedAccessException();
        var first = request?.FirstName?.Trim() ?? "";
        var last = request?.LastName?.Trim() ?? "";
        if (first.Length is < 1 or > 80 || last.Length is < 1 or > 80 ||
            first.Any(char.IsControl) || last.Any(char.IsControl))
            throw new TenantMemberProfileValidationException("First and last name must have 1-80 characters.");
        byte[] version;
        try { version = Convert.FromBase64String(request?.ExpectedVersion ?? ""); }
        catch (FormatException) { throw new TenantMemberProfileValidationException("Invalid member version."); }
        if (version.Length != 8) throw new TenantMemberProfileValidationException("Invalid member version.");
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!await CanUpdateAsync(current, db, ct)) throw new UnauthorizedAccessException();
            var tenantId = current.ActiveTenantId!.Value;
            var actor = current.UserId!.Value;
            var eligible = Eligible(db, tenantId, actor);
            var user = await eligible.SingleOrDefaultAsync(u => u.Id == id, ct);
            if (user is null) return (Profile?)null;
            await db.Entry(user).ReloadAsync(ct);
            if (db.Entry(user).State == EntityState.Detached || user.TenantId != tenantId ||
                user.UserType != UserType.Tenant || !await eligible.AnyAsync(u => u.Id == id, ct))
                return null;
            if (user.RowVersion is null || !user.RowVersion.SequenceEqual(version)) throw new TenantMemberProfileConflictException();
            if (user.FirstName != first || user.LastName != last)
            {
                user.FirstName = first;
                user.LastName = last;
                await db.SaveChangesAsync(ct);
                await TenantMemberLifecycleSql.AuditAsync(db, tenantId, actor, id, "update", ct);
            }
            await tx.CommitAsync(ct);
            return View(user);
        });
    }
}
