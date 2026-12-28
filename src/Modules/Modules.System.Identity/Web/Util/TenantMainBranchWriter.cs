using System.Data;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

public sealed class MainBranchValidationException : Exception;
public sealed class MainBranchConflictException : Exception;

/// <summary>Owner-only replacement of the actual main branch; no membership or data reassignment.</summary>
public static class TenantMainBranchWriter
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ChangeRequest(Guid ExpectedMainId, string? ExpectedMainVersion, string? ExpectedTargetVersion);
    public sealed record BranchSnapshot(Guid Id, string Name, string Version);
    public sealed record Preview(BranchSnapshot CurrentMain, BranchSnapshot Target);

    public static Task<bool> CanWriteAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
        => TenantWorkspacePermissionEvaluator.CanManageRegisteredOwnerActionAsync(current, db,
            TenantWorkspacePermissionCatalog.BranchesChangeMain, "tenant.workspace.branches.change-main", ct, requiredRead: null);

    private static BranchSnapshot Snapshot(Branch branch) =>
        new(branch.Id, branch.Name, branch.RowVersion is { Length: 8 }
            ? Convert.ToBase64String(branch.RowVersion) : throw new MainBranchConflictException());

    private static byte[] Version(string? value)
    {
        if (value is not { Length: 12 }) throw new MainBranchValidationException();
        var result = new byte[8];
        if (!Convert.TryFromBase64String(value, result, out var written) || written != 8 ||
            Convert.ToBase64String(result) != value) throw new MainBranchValidationException();
        return result;
    }

    private static (Branch Main, Branch Target)? Pair(IReadOnlyList<Branch> branches, Guid targetId)
    {
        var target = branches.SingleOrDefault(b => b.Id == targetId);
        if (target is null) return null;
        var mains = branches.Where(b => b.IsMain).ToArray();
        if (mains.Length != 1 || target.IsMain) throw new MainBranchConflictException();
        return (mains[0], target);
    }

    public static async Task<Preview?> ReadAsync(ITenantContext current, IdentityDbContext db, Guid id, CancellationToken ct)
    {
        if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
        if (id == Guid.Empty) return null;
        var tenant = current.ActiveTenantId!.Value;
        var rows = await db.Branches.AsNoTracking().Where(b => b.TenantId == tenant && (b.Id == id || b.IsMain))
            .Take(3).ToListAsync(ct);
        var pair = Pair(rows, id);
        return pair is { } p ? new Preview(Snapshot(p.Main), Snapshot(p.Target)) : null;
    }

    public static async Task<BranchSnapshot?> ChangeAsync(ITenantContext current, IdentityDbContext db,
        Guid id, ChangeRequest? request, CancellationToken ct)
    {
        if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
        if (id == Guid.Empty) return null;
        if (request is null || request.ExpectedMainId == Guid.Empty || request.ExpectedMainId == id)
            throw new MainBranchValidationException();
        var expectedMain = Version(request.ExpectedMainVersion);
        var expectedTarget = Version(request.ExpectedTargetVersion);

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
            var tenant = current.ActiveTenantId!.Value;
            var rows = await db.Branches.Where(b => b.TenantId == tenant && (b.Id == id || b.IsMain))
                .Take(3).ToListAsync(ct);
            // Tests and execution-strategy retries can reuse a tracked context.
            foreach (var row in rows) await db.Entry(row).ReloadAsync(ct);
            var pair = Pair(rows.Where(b => db.Entry(b).State != EntityState.Detached && b.TenantId == tenant).ToArray(), id);
            if (pair is null) return (BranchSnapshot?)null;
            var (main, target) = pair.Value;
            if (main.Id != request.ExpectedMainId || main.RowVersion is null || target.RowVersion is null ||
                !main.RowVersion.SequenceEqual(expectedMain) || !target.RowVersion.SequenceEqual(expectedTarget))
                throw new MainBranchConflictException();

            // The unique filtered index forbids two main branches. Demote then
            // promote in one transaction; failure of either step rolls back both.
            main.IsMain = false;
            await db.SaveChangesAsync(ct);
            target.IsMain = true;
            await db.SaveChangesAsync(ct);
            var result = Snapshot(target);
            await tx.CommitAsync(ct);
            return result;
        });
    }
}
