using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using System.Text.Json.Serialization;

namespace Modules.System.Identity.Web.Util;

/// <summary>A branch preference is not a grant. Only a verified browser bridge may supply this feature.</summary>
public interface ITenantBranchPreference
{
    Guid? Read();
    void Write(Guid? branchId);
}
public sealed class BranchContextLimitException : Exception;

public static class TenantBranchContextReader
{
    public sealed record Option(Guid Id, string Name, bool IsMain);
    public sealed record Context(Guid ActorId, Guid TenantId, IReadOnlyList<Option> Items, Guid? SelectedBranchId);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Selection(Guid BranchId);

    public static async Task<Context?> ReadAsync(ITenantContext current, IdentityDbContext db,
        Guid? preferred, CancellationToken ct)
    {
        if (current.IsSystemContext || current.UserId is not Guid actor || actor == Guid.Empty ||
            current.ActiveTenantId is not Guid tenant || tenant == Guid.Empty ||
            current.HomeTenantId != tenant || !current.ReadableTenantIds.Contains(tenant))
            return null;

        var now = DateTime.UtcNow;
        var active = db.Users.AsNoTracking().Where(u => u.Id == actor && u.TenantId == tenant &&
            u.UserType == UserType.Tenant && u.IsActive && !u.IsLockedOut &&
            (u.LockoutEndUtc == null || u.LockoutEndUtc <= now));
        var activeTenant = db.Tenants.AsNoTracking().Where(t => t.Id == tenant && t.IsActive);
        if (!await active.AnyAsync(ct) || !await activeTenant.AnyAsync(ct)) return null;

        // Owner and explicit membership are evaluated in the SQL query, never
        // inferred from a cached principal, main branch or paid plan.
        var items = await db.Branches.AsNoTracking()
            .Where(b => b.TenantId == tenant && active.Any() && activeTenant.Any() &&
                (db.UserRoles.Any(ur => ur.TenantId == tenant && ur.UserId == actor &&
                    ur.Role.TenantId == tenant && ur.Role.IsActive && ur.Role.Scope != RoleScope.System &&
                    ur.Role.NormalizedName == "OWNER") ||
                 db.BranchMemberships.Any(m => m.TenantId == tenant && m.UserId == actor &&
                    m.BranchId == b.Id && m.IsAssigned)))
            .OrderByDescending(b => b.IsMain).ThenBy(b => b.Name).ThenBy(b => b.Id)
            .Select(b => new Option(b.Id, b.Name, b.IsMain)).Take(1001).ToListAsync(ct);
        if (items.Count > 1000) throw new BranchContextLimitException();
        var selected = items.Count == 1 ? items[0].Id :
            items.Any(x => x.Id == preferred) ? preferred : null;
        return new(actor, tenant, items, selected);
    }
}
