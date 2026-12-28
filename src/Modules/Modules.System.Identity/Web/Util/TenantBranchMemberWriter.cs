using System.Data;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

public sealed class BranchMemberValidationException : Exception;
public sealed class BranchMemberConflictException : Exception;

public static class TenantBranchMemberWriter
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ChangeRequest(bool? Assigned, string? ExpectedVersion);
    public sealed record MemberItem(Guid Id, string UserName, bool IsActive, bool Assigned);
    public sealed record MemberPage(Guid BranchId, string BranchName, string Version,
        IReadOnlyList<MemberItem> Items, int Page, int TotalCount, bool HasNext);

    public static Task<bool> CanWriteAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
        => TenantWorkspacePermissionEvaluator.CanManageRegisteredOwnerActionAsync(current, db,
            TenantWorkspacePermissionCatalog.BranchesAssignMembers, "tenant.workspace.branches.assign-members", ct);

    private static IQueryable<User> Eligible(ITenantContext current, IdentityDbContext db, Guid tenantId) =>
        db.Users.AsNoTracking().Where(u => u.TenantId == tenantId && u.UserType == UserType.Tenant &&
            u.Id != current.UserId && !db.UserRoles.Any(ur => ur.TenantId == tenantId && ur.UserId == u.Id &&
                ur.Role.TenantId == tenantId && ur.Role.NormalizedName == "OWNER" && ur.Role.Scope != RoleScope.System));

    private static string Version(byte[]? token) => token is { Length: 8 } ?
        Convert.ToBase64String(token) : throw new BranchMemberConflictException();

    public static async Task<MemberPage?> ReadAsync(ITenantContext current, IdentityDbContext db, Guid branchId,
        int page, CancellationToken ct)
    {
        if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
        if (page is < 1 or > 1000) throw new BranchMemberValidationException();
        var tenantId = current.ActiveTenantId!.Value;
        var branch = await db.Branches.AsNoTracking().SingleOrDefaultAsync(b => b.Id == branchId && b.TenantId == tenantId, ct);
        if (branch is null) return null;
        var query = Eligible(current, db, tenantId);
        var count = await query.CountAsync(ct);
        var rows = await query.OrderBy(u => u.UserName).ThenBy(u => u.Id).Skip((page - 1) * 20).Take(20)
            .Select(u => new MemberItem(u.Id, u.UserName, u.IsActive,
                db.BranchMemberships.Any(m => m.TenantId == tenantId && m.BranchId == branchId &&
                    m.UserId == u.Id && m.IsAssigned))).ToListAsync(ct);
        return new(branch.Id, branch.Name, Version(branch.RowVersion), rows, page, count, page * 20 < count);
    }

    public static async Task<string?> ChangeAsync(ITenantContext current, IdentityDbContext db, Guid branchId,
        Guid userId, ChangeRequest? request, TrustedTenantWriteScope trusted, CancellationToken ct)
    {
        if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
        var token = request?.ExpectedVersion;
        var bytes = new byte[8];
        if (request?.Assigned is not bool assigned || token is not { Length: 12 } ||
            !Convert.TryFromBase64String(token, bytes, out var written) || written != 8 ||
            Convert.ToBase64String(bytes) != token)
            throw new BranchMemberValidationException();

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
            var tenantId = current.ActiveTenantId!.Value;
            if (!await Eligible(current, db, tenantId).AnyAsync(u => u.Id == userId, ct)) return null;
            var branch = await db.Branches.SingleOrDefaultAsync(b => b.Id == branchId && b.TenantId == tenantId, ct);
            if (branch is null) return null;
            await db.Entry(branch).ReloadAsync(ct);
            if (db.Entry(branch).State == EntityState.Detached || branch.TenantId != tenantId) return null;
            if (branch.RowVersion is null || !branch.RowVersion.SequenceEqual(bytes))
                throw new BranchMemberConflictException();
            var existing = await db.BranchMemberships.SingleOrDefaultAsync(m =>
                m.TenantId == tenantId && m.BranchId == branchId && m.UserId == userId, ct);
            if (existing is not null)
            {
                await db.Entry(existing).ReloadAsync(ct);
                if (db.Entry(existing).State == EntityState.Detached) existing = null;
            }
            if ((existing?.IsAssigned ?? false) == assigned) return Version(branch.RowVersion);

            using var intent = trusted.BeginTenantGrantMutation(current, userId, "BranchMembership", [branchId]);
            if (existing is null)
                db.BranchMemberships.Add(new BranchMembership { TenantId = tenantId, UserId = userId,
                    BranchId = branchId, IsAssigned = true });
            else
                existing.IsAssigned = assigned;

            // Advance scope version even across different member rows. A stale
            // admin edit cannot silently overwrite a different allocation.
            db.Entry(branch).Property(b => b.Name).IsModified = true;
            await db.SaveChangesAsync(ct);
            var result = Version(branch.RowVersion);
            await tx.CommitAsync(ct);
            return result;
        });
    }
}
