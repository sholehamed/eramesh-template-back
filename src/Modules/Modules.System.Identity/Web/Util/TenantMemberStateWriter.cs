using System.Data;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

/// <summary>Ordinary Tenant account suspension/reactivation; never a first-login flow.</summary>
public static class TenantMemberStateWriter
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record StateRequest([property: JsonRequired] bool IsActive, string? ExpectedVersion);
    public sealed record StateResult(Guid Id, bool IsActive, string Version);

    public static Task<bool> CanWriteAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
        => TenantMemberProfileWriter.CanManageAsync(current, db, TenantWorkspacePermissionCatalog.MembersChangeState,
            "tenant.workspace.members.change-state", ct);

    public static async Task<StateResult?> ChangeAsync(ITenantContext current, IdentityDbContext db,
        Guid id, StateRequest? request, CancellationToken ct)
    {
        if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
        byte[] version;
        try { version = Convert.FromBase64String(request?.ExpectedVersion ?? ""); }
        catch (FormatException) { throw new TenantMemberProfileValidationException("Invalid member version."); }
        if (request is null || version.Length != 8)
            throw new TenantMemberProfileValidationException("Invalid member version.");

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!await CanWriteAsync(current, db, ct)) throw new UnauthorizedAccessException();
            var tenant = current.ActiveTenantId!.Value;
            var actor = current.UserId!.Value;
            var eligible = TenantMemberProfileWriter.Eligible(db, tenant, actor);
            var user = await eligible.SingleOrDefaultAsync(u => u.Id == id, ct);
            if (user is null) return (StateResult?)null;
            await db.Entry(user).ReloadAsync(ct);
            if (db.Entry(user).State == EntityState.Detached || !await eligible.AnyAsync(u => u.Id == id, ct))
                return null;
            if (user.RowVersion is null || !user.RowVersion.SequenceEqual(version) || user.IsActive == request.IsActive)
                throw new TenantMemberProfileConflictException();

            if (string.IsNullOrWhiteSpace(user.PasswordHash) || string.IsNullOrWhiteSpace(user.SecurityStamp))
                return null;
            if (request.IsActive)
            {
                var states = await TenantMemberLifecycleSql.ReadInactiveStatesAsync(db, tenant, [id], ct);
                if (states[id] != TenantMemberLifecycleSql.PreviouslyActivated)
                    return null;
            }

            // Do not alter the permanent credential, grants or lockout state.
            // Rotate the epoch on BOTH transitions: old access/refresh/cookie
            // sessions cannot become valid again after the account resumes.
            user.IsActive = request.IsActive;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            await db.SaveChangesAsync(ct);
            var now = DateTime.UtcNow;
            await TenantMemberLifecycleSql.RevokeOutstandingAsync(db, tenant, id, now, ct);
            await TenantMemberLifecycleSql.RevokeTemporaryCredentialsAsync(db, tenant, id, now, ct);
            await TenantMemberLifecycleSql.RevokeFirstLoginChallengesAsync(db, tenant, id, now, ct);
            await TenantMemberLifecycleSql.AuditAsync(db, tenant, actor, id,
                request.IsActive ? "reactivated" : "suspended", ct);
            await tx.CommitAsync(ct);
            return new StateResult(id, user.IsActive, Convert.ToBase64String(user.RowVersion!));
        });
    }
}
