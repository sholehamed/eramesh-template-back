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

/// <summary>Bounded System membership choices; authoritative writes still use the
/// existing scoped, audited group-membership executors.</summary>
public static class PlatformGroupMemberCatalog
{
    public sealed record Row(Guid Id, string UserName, string? FirstName, string? LastName,
        bool IsActive, bool IsMember, bool CanAssign, bool CanRemove);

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
            var query = db.Users.AsNoTracking().Where(x => x.UserType == UserType.System && x.TenantId == null);
            if (term.Length > 0) query = query.Where(x => x.NormalizedUserName != null && x.NormalizedUserName.Contains(term));
            var count = await query.CountAsync(ct);
            var now = DateTime.UtcNow;
            var rows = await query.OrderBy(x => x.NormalizedUserName).ThenBy(x => x.Id)
                .Skip((pageNumber - 1) * pageSize).Take(pageSize)
                .Select(x => new Row(x.Id, x.UserName, x.FirstName, x.LastName, x.IsActive,
                    db.UserGroups.Any(g => g.TenantId == master && g.GroupId == groupId && g.UserId == x.Id),
                    !reserved && group.IsActive && x.Id != actorId && x.IsActive &&
                        (!x.IsLockedOut || x.LockoutEndUtc <= now),
                    !reserved && x.Id != actorId)).ToListAsync(ct);
            await tx.CommitAsync(ct);
            return new PagedList<Row>(rows, count, pageNumber, pageSize);
        });
    }
}
