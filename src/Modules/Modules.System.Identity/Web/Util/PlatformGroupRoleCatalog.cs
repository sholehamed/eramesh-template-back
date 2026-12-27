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

/// <summary>Direct group-role projection, not effective user permissions.
/// The pair writer independently revalidates the live scope and eligibility.</summary>
public static class PlatformGroupRoleCatalog
{
    public sealed record Row(Guid Id, string Name, bool IsActive, bool IsAssigned, bool CanAssign, bool CanRemove);

    public static async Task<PagedList<Row>> ReadAsync(IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, ClaimsPrincipal principal, Guid groupId,
        int pageNumber, int pageSize, string? search, CancellationToken ct = default)
    {
        if (pageNumber is < 1 or > 100000 || pageSize is < 1 or > 100 || search?.Length > 100)
            throw new ArgumentOutOfRangeException(nameof(pageNumber));
        if (groupId == Guid.Empty || !Guid.TryParse(principal.FindFirstValue(OpenIddictConstants.Claims.Subject),
                out var actorId))
            throw new UnauthorizedAccessException();
        var master = DefaultSeedData.MasterTenant.Id;
        var term = (search ?? "").Trim().ToUpperInvariant();
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            using var scope = await gateway.BeginAsync(principal, cancellationToken: ct);
            var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(
                x => x.Id == groupId && x.TenantId == master, ct);
            if (group is null) throw new UnauthorizedAccessException();
            var reserved = await db.GroupRoles.AsNoTracking().AnyAsync(x =>
                x.GroupId == groupId && x.TenantId == master && x.Role.TenantId == master &&
                x.Role.NormalizedName == "SUPERADMIN", ct);
            var actorIsMember = await db.UserGroups.AsNoTracking().AnyAsync(x =>
                x.GroupId == groupId && x.TenantId == master && x.UserId == actorId, ct);
            var now = DateTime.UtcNow;
            var invalidMember = await db.UserGroups.AsNoTracking().AnyAsync(x =>
                x.GroupId == groupId && x.TenantId == master &&
                (x.User.UserType != UserType.System || x.User.TenantId != null || !x.User.IsActive ||
                 (x.User.IsLockedOut && (x.User.LockoutEndUtc == null || x.User.LockoutEndUtc > now))), ct);
            var canRemove = !reserved && !actorIsMember;
            var eligible = canRemove && group.IsActive && !invalidMember;
            var query = db.Roles.AsNoTracking().Where(x => x.TenantId == master &&
                x.Scope == RoleScope.System && x.NormalizedName.Trim().ToUpper() != "SUPERADMIN");
            if (term.Length > 0) query = query.Where(x => x.NormalizedName.Contains(term));
            var count = await query.CountAsync(ct);
            var rows = await query.OrderBy(x => x.NormalizedName).ThenBy(x => x.Id)
                .Skip((pageNumber - 1) * pageSize).Take(pageSize)
                .Select(x => new Row(x.Id, x.Name, x.IsActive,
                    db.GroupRoles.Any(g => g.TenantId == master && g.GroupId == groupId && g.RoleId == x.Id),
                    eligible && x.IsActive, canRemove)).ToListAsync(ct);
            await tx.CommitAsync(ct);
            return new PagedList<Row>(rows, count, pageNumber, pageSize);
        });
    }
}
