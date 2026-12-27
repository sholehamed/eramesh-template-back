using System.Data;
using System.Security.Claims;
using Application.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using OpenIddict.Abstractions;

namespace Modules.System.Identity.Web.Util;

/// <summary>Bounded direct assignment projection; never an effective permission evaluator.
/// The same trusted Master scope, target validation, and catalog exclusions as
/// the pair-specific grant writers are used here. No credential data is returned.</summary>
public static class PlatformUserGrantReader
{
    public sealed record RoleRow(Guid Id, string Name, bool IsActive, bool IsAssigned, bool CanAssign);
    public sealed record PermissionRow(Guid Id, string Name, string Code, bool IsActive, bool? IsGranted, bool CanAssign);

    internal static async Task<bool> IsReservedSubjectAsync(IdentityDbContext db, Guid id, CancellationToken ct)
    {
        var master = DefaultSeedData.MasterTenant.Id;
        return await db.UserRoles.AsNoTracking().AnyAsync(x =>
            x.UserId == id && x.TenantId == master && x.Role.TenantId == master &&
            x.Role.NormalizedName == "SUPERADMIN", ct) ||
            await db.UserGroups.AsNoTracking().AnyAsync(x =>
                x.UserId == id && x.TenantId == master &&
                db.GroupRoles.Any(gr => gr.TenantId == master && gr.GroupId == x.GroupId &&
                    gr.Role.TenantId == master && gr.Role.NormalizedName == "SUPERADMIN"), ct);
    }

    private static async Task<User> TargetAsync(IdentityDbContext db, ClaimsPrincipal principal, Guid targetId, CancellationToken ct)
    {
        if (targetId == Guid.Empty || !Guid.TryParse(principal.FindFirstValue(OpenIddictConstants.Claims.Subject),
                out var actorId) || actorId == targetId)
            throw new UnauthorizedAccessException();
        var target = await db.Users.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == targetId && x.UserType == UserType.System && x.TenantId == null, ct);
        if (target is null || await IsReservedSubjectAsync(db, targetId, ct))
            throw new UnauthorizedAccessException();
        return target;
    }

    private static bool CanAssign(User target) => target.IsActive &&
        (!target.IsLockedOut || (target.LockoutEndUtc.HasValue && target.LockoutEndUtc <= DateTime.UtcNow));

    private static string Validate(int pageNumber, int pageSize, string? search)
    {
        if (pageNumber is < 1 or > 100000 || pageSize is < 1 or > 100 || search?.Length > 100)
            throw new ArgumentOutOfRangeException(nameof(pageNumber));
        return (search ?? "").Trim().ToUpperInvariant();
    }

    public static async Task<PagedList<RoleRow>> RolesAsync(
        IdentityDbContext db, AuthorizedPlatformMasterWrite gateway, ClaimsPrincipal principal,
        Guid targetId, int pageNumber, int pageSize, string? search, CancellationToken ct = default)
    {
        var term = Validate(pageNumber, pageSize, search);
        var master = DefaultSeedData.MasterTenant.Id;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            using var scope = await gateway.BeginAsync(principal, cancellationToken: ct);
            var target = await TargetAsync(db, principal, targetId, ct);
            var eligible = CanAssign(target);
            var query = db.Roles.AsNoTracking().Where(x => x.TenantId == master &&
                x.Scope == RoleScope.System && x.NormalizedName.Trim().ToUpper() != "SUPERADMIN");
            if (term.Length > 0) query = query.Where(x => x.NormalizedName.Contains(term));
            var count = await query.CountAsync(ct);
            var rows = await query.OrderBy(x => x.NormalizedName).ThenBy(x => x.Id)
                .Skip((pageNumber - 1) * pageSize).Take(pageSize)
                .Select(x => new RoleRow(x.Id, x.Name, x.IsActive,
                    db.UserRoles.Any(g => g.TenantId == master && g.UserId == targetId && g.RoleId == x.Id),
                    eligible && x.IsActive)).ToListAsync(ct);
            await tx.CommitAsync(ct);
            return new PagedList<RoleRow>(rows, count, pageNumber, pageSize);
        });
    }

    public static async Task<PagedList<PermissionRow>> PermissionsAsync(
        IdentityDbContext db, AuthorizedPlatformMasterWrite gateway, ClaimsPrincipal principal,
        Guid targetId, int pageNumber, int pageSize, string? search, CancellationToken ct = default)
    {
        var term = Validate(pageNumber, pageSize, search);
        var master = DefaultSeedData.MasterTenant.Id;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            using var scope = await gateway.BeginAsync(principal, cancellationToken: ct);
            var target = await TargetAsync(db, principal, targetId, ct);
            var eligible = CanAssign(target);
            // Same reserved namespaces as PlatformPermissionCatalog.IsReservedCode.
            var query = db.Permissions.AsNoTracking().Where(x =>
                !x.Code.Trim().ToUpper().StartsWith(PlatformPermissionCatalog.ReservedRolePrefix) &&
                !x.Code.Trim().ToUpper().StartsWith(PlatformPermissionCatalog.ReservedPermissionPrefix));
            if (term.Length > 0) query = query.Where(x => x.Code.ToUpper().Contains(term) || x.Name.ToUpper().Contains(term));
            var count = await query.CountAsync(ct);
            var rows = await query.OrderBy(x => x.Code).ThenBy(x => x.Id)
                .Skip((pageNumber - 1) * pageSize).Take(pageSize)
                .Select(x => new PermissionRow(x.Id, x.Name, x.Code, x.IsActive,
                    db.UserPermissions.Where(g => g.TenantId == master && g.UserId == targetId && g.PermissionId == x.Id)
                        .Select(g => (bool?)g.IsGranted).FirstOrDefault(), eligible && x.IsActive))
                .ToListAsync(ct);
            await tx.CommitAsync(ct);
            return new PagedList<PermissionRow>(rows, count, pageNumber, pageSize);
        });
    }
}
