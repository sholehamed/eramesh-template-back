using System.Data;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Npgsql;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

public sealed class FirstLoginDeniedException : Exception { }
public sealed class FirstLoginValidationException : Exception { }
public sealed class FirstLoginTargetException : Exception { }

/// <summary>
/// FR-13B-3: separate initial credential from the User's real password.
/// No unrestricted authentication/token is ever issued while IsActive=false.
/// Password-change challenge is not an OAuth credential and works ONLY here.
/// </summary>
public static class TenantFirstLoginWriter
{
    public sealed record IssueResult(string TemporaryPassword, DateTime ExpiresAtUtc);
    public sealed record StartRequest(string? TenantSlug, string? UserName, string? TemporaryPassword);
    public sealed record LoginDecision(string Status, string? Challenge = null,
        DateTime? ExpiresAtUtc = null);

    public sealed record StartResult(string Challenge, DateTime ExpiresAtUtc, bool RequiresPasswordChange);
    public sealed record CompleteRequest(string? TenantSlug, string? Challenge, string? NewPassword);

    public sealed class TempRow
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public Guid TargetUserId { get; set; }
        public string PasswordHash { get; set; } = "";
        public DateTime ExpiresAtUtc { get; set; }
        public DateTime? UsedAtUtc { get; set; }
        public DateTime? RevokedAtUtc { get; set; }
        public int FailedAttempts { get; set; }
    }
    public sealed class ChallengeRow
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public Guid TargetUserId { get; set; }
        public Guid TemporaryCredentialId { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public DateTime? UsedAtUtc { get; set; }
        public DateTime? RevokedAtUtc { get; set; }
    }

    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
    private static readonly Regex Slug = new(
        @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static async Task<bool> CanIssueAsync(
        ITenantContext current, IdentityDbContext db, CancellationToken ct)
    {
        if (!TenantSecuritySql.Supports(db) || current.IsSystemContext ||
            current.UserId is not Guid actor || actor == Guid.Empty ||
            current.ActiveTenantId is not Guid tenantId || tenantId == Guid.Empty ||
            current.HomeTenantId != tenantId ||
            !current.ReadableTenantIds.Contains(tenantId) ||
            !current.WritableTenantIds.Contains(tenantId))
            return false;

        var registered = await db.Permissions.AsNoTracking()
            .Where(p => p.Code == TenantWorkspacePermissionCatalog.MembersIssueTempPassword &&
                p.IsActive && p.ResourceId != null && p.Resource != null &&
                p.Resource.Code == TenantPermissionCatalogSync.ResourceCode &&
                p.Resource.IsActive && p.Resource.Module != null &&
                p.Resource.Module.Code == TenantPermissionCatalogSync.ModuleCode &&
                p.Resource.Module.IsActive &&
                db.PermissionUiResources.Count(l => l.PermissionId == p.Id) == 1 &&
                db.PermissionUiResources.Any(l =>
                    l.PermissionId == p.Id && l.UiResource != null &&
                    l.UiResource.IsActive && l.UiResource.ResourceId == p.ResourceId &&
                    l.UiResource.Key == "tenant.workspace.members.issue-temp-password" &&
                    l.UiResource.Type == UiResourceType.ACTION &&
                    l.UiResource.Description == null))
            .Select(p => p.Id).ToArrayAsync(ct);
        return registered.Length == 1 &&
               await TenantWorkspacePermissionEvaluator.AllowsAsync(
                   current, db, TenantWorkspacePermissionCatalog.MembersRead, ct) &&
               await TenantWorkspacePermissionEvaluator.AllowsAsync(
                   current, db, TenantWorkspacePermissionCatalog.MembersIssueTempPassword, ct) &&
               await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct);
    }

    private static async Task<User> EligibleTargetAsync(
        ITenantContext current, IdentityDbContext db, Guid memberId, CancellationToken ct)
    {
        if (current.UserId == memberId || memberId == Guid.Empty ||
            current.ActiveTenantId is not Guid tenantId)
            throw new FirstLoginTargetException();
        var target = await db.Users.SingleOrDefaultAsync(x =>
            x.Id == memberId && x.TenantId == tenantId &&
            x.UserType == UserType.Tenant && !x.IsActive, ct);
        if (target is null || !await TenantMemberLifecycleSql.IsPendingAsync(db, tenantId, memberId, ct) ||
            await db.UserRoles.IgnoreQueryFilters(["tenant"]).AsNoTracking().AnyAsync(ur =>
                ur.TenantId == tenantId && ur.UserId == memberId &&
                ur.Role.TenantId == tenantId &&
                ur.Role.NormalizedName == "OWNER" && ur.Role.Scope != RoleScope.System, ct))
            throw new FirstLoginTargetException();
        return target;
    }

    /// <summary>Syntax prefilter only; never establishes account state or trust.</summary>
    public static bool LooksLikeIssuedPassword(string? value)
    {
        if (value is not { Length: 27 }) return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (i is 6 or 13 or 20)
            {
                if (value[i] != '-') return false;
            }
            else if (!Alphabet.Contains(value[i]))
            {
                return false;
            }
        }
        return true;
    }

    internal static string GenerateTemporaryPassword()
    {
        Span<char> chars = stackalloc char[27];
        for (var index = 0; index < 24; index++)
        {
            var position = index + index / 6;
            chars[position] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            if (index is 5 or 11 or 17) chars[position + 1] = '-';
        }
        return new string(chars);
    }

    /// <summary>
    /// The only method allowed to return plaintext initial credentials.
    /// Caller must emit no-store, not log body, and show password to Owner ONCE.
    /// </summary>
    public static async Task<IssueResult> IssueAsync(
        ITenantContext current, IdentityDbContext db,
        IPasswordHasher<User> hasher, Guid memberId, CancellationToken ct = default)
    {
        if (!await CanIssueAsync(current, db, ct)) throw new FirstLoginDeniedException();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!await CanIssueAsync(current, db, ct)) throw new FirstLoginDeniedException();
            var target = await EligibleTargetAsync(current, db, memberId, ct);
            var tenantId = current.ActiveTenantId!.Value;
            var actor = current.UserId!.Value;
            var now = DateTime.UtcNow;
            var expiry = now.AddMinutes(60);
            var password = GenerateTemporaryPassword();
            var hashed = hasher.HashPassword(target, password);
            await TenantMemberLifecycleSql.RevokeTemporaryCredentialsAsync(db, tenantId, memberId, now, ct);
            await TenantMemberLifecycleSql.RevokeFirstLoginChallengesAsync(db, tenantId, memberId, now, ct);
            // An earlier email invitation cannot activate a changed first-login credential.
            await TenantMemberLifecycleSql.RevokeOutstandingAsync(db, tenantId, memberId, now, ct);
            await TenantMemberLifecycleSql.InsertTemporaryCredentialAsync(db, tenantId, memberId, actor, hashed, now, expiry, ct);
            await AuditAsync(db, tenantId, actor, memberId, "temp_issued", ct);
            await tx.CommitAsync(ct);
            return new IssueResult(password, expiry);
        });
    }

    /// <summary>
    /// Called transparently by the ordinary Tenant Login form.
    /// A normal login password never becomes a restricted session and the
    /// server does not expose whether the name identifies an inactive user.
    /// Only an EXACT generated temporary-password shape enters the
    /// single-use challenge protocol; all other credentials fall through to
    /// the pre-existing, independently authenticated normal login.
    /// </summary>
    public static async Task<LoginDecision> ResolveForLoginAsync(
        IdentityDbContext db, IPasswordHasher<User> hasher,
        StartRequest? request, CancellationToken ct = default)
    {
        if (!LooksLikeIssuedPassword(request?.TemporaryPassword))
            return new LoginDecision("continue_login");

        try
        {
            var restricted = await StartAsync(db, hasher, request, ct);
            return new LoginDecision("password_change_required",
                restricted.Challenge, restricted.ExpiresAtUtc);
        }
        catch (FirstLoginValidationException)
        {
            // Same response whether the username is unknown, the temporary
            // password is expired/invalid, or it belongs to another Tenant.
            // Normal authenticator decides if conventional login can proceed.
            return new LoginDecision("continue_login");
        }
    }

    public static async Task<StartResult> StartAsync(
        IdentityDbContext db, IPasswordHasher<User> hasher,
        StartRequest? request, CancellationToken ct = default)
    {
        if (!TenantSecuritySql.Supports(db) || request is null ||
            request.TenantSlug is not { Length: >= 2 and <= 63 } slug || !Slug.IsMatch(slug) ||
            request.UserName is not { Length: >= 3 and <= 100 } name ||
            request.TemporaryPassword is not { Length: >= 20 and <= 64 } password)
            throw new FirstLoginValidationException();

        var normalizedName = name.Trim().ToUpperInvariant();
        var strategy = db.Database.CreateExecutionStrategy();
        // A wrong attempt must COMMIT the failed-attempt counter before
        // reporting the same generic failure as an unknown account.
        StartResult? result;
        try
        {
            result = await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var tenant = await db.Tenants.AsNoTracking().Where(t => t.Slug == slug && t.IsActive)
                    .Select(t => t.Id).SingleOrDefaultAsync(ct);
                var user = tenant == Guid.Empty ? null : await db.Users.SingleOrDefaultAsync(u =>
                    u.TenantId == tenant && u.UserType == UserType.Tenant &&
                    u.NormalizedUserName == normalizedName && !u.IsActive, ct);
                if (user is null || !await TenantMemberLifecycleSql.IsPendingAsync(db, tenant, user.Id, ct))
                    return (StartResult?)null;

                var row = await TenantMemberLifecycleSql.LockCurrentCredentialAsync(db, tenant, user.Id, ct);
                var now = DateTime.UtcNow;
                if (row is null || row.ExpiresAtUtc <= now || row.FailedAttempts >= 5)
                    return (StartResult?)null;

                var check = hasher.VerifyHashedPassword(user, row.PasswordHash, password);
                if (check == PasswordVerificationResult.Failed)
                {
                    if (await TenantMemberLifecycleSql.RecordFailedAttemptAsync(db, row.Id, now, ct) != 1)
                        throw new FirstLoginValidationException();
                    await tx.CommitAsync(ct);
                    return (StartResult?)null;
                }

                await TenantMemberLifecycleSql.RevokeFirstLoginChallengesAsync(db, tenant, user.Id, now, ct);
                var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                var hash = SHA256.HashData(Convert.FromHexString(challenge));
                var expires = now.AddMinutes(10);
                await TenantMemberLifecycleSql.InsertFirstLoginChallengeAsync(db, tenant, user.Id, row.Id, hash, now, expires, ct);
                await AuditAsync(db, tenant, user.Id, user.Id, "temp_verified", ct);
                await tx.CommitAsync(ct);
                return new StartResult(challenge, expires, true);
            });
        }
        catch (Exception e) when (IsSerializationAbort(e)) { throw new FirstLoginValidationException(); }
        return result ?? throw new FirstLoginValidationException();
    }

    public static async Task CompleteAsync(
        IdentityDbContext db, IPasswordHasher<User> hasher,
        CompleteRequest? request, CancellationToken ct = default)
    {
        if (!TenantSecuritySql.Supports(db) || request is null ||
            request.TenantSlug is not { Length: >= 2 and <= 63 } slug || !Slug.IsMatch(slug) ||
            request.Challenge is not { Length: 64 } token ||
            !Regex.IsMatch(token, @"\A[A-F0-9]{64}\z", RegexOptions.CultureInvariant) ||
            request.NewPassword is not { Length: >= 15 and <= 128 } newPassword ||
            newPassword.Any(char.IsControl))
            throw new FirstLoginValidationException();

        var tokenHash = SHA256.HashData(Convert.FromHexString(token));
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var ch = await TenantMemberLifecycleSql.LockFirstLoginChallengeAsync(db, tokenHash, ct);
                var now = DateTime.UtcNow;
                if (ch is null || ch.UsedAtUtc is not null || ch.RevokedAtUtc is not null ||
                    ch.ExpiresAtUtc <= now) throw new FirstLoginValidationException();

                var tenantValid = await db.Tenants.AsNoTracking().AnyAsync(t =>
                    t.Id == ch.TenantId && t.Slug == slug && t.IsActive, ct);
                if (!tenantValid) throw new FirstLoginValidationException();

                var cred = await TenantMemberLifecycleSql.LockCredentialAsync(db, ch.TemporaryCredentialId, ct);
                now = DateTime.UtcNow;
                if (ch.ExpiresAtUtc <= now || cred is null || cred.TenantId != ch.TenantId ||
                    cred.TargetUserId != ch.TargetUserId || cred.UsedAtUtc is not null ||
                    cred.RevokedAtUtc is not null || cred.ExpiresAtUtc <= now ||
                    cred.FailedAttempts >= 5) throw new FirstLoginValidationException();

                var user = await db.Users.SingleOrDefaultAsync(u =>
                    u.Id == ch.TargetUserId && u.TenantId == ch.TenantId &&
                    u.UserType == UserType.Tenant && !u.IsActive, ct);
                if (user is null || !await TenantMemberLifecycleSql.IsPendingAsync(db, ch.TenantId, user.Id, ct) ||
                    await db.UserRoles.IgnoreQueryFilters(["tenant"])
                    .AsNoTracking().AnyAsync(ur => ur.TenantId == ch.TenantId &&
                        ur.UserId == user.Id && ur.Role.TenantId == ch.TenantId &&
                        ur.Role.NormalizedName == "OWNER" && ur.Role.Scope != RoleScope.System, ct))
                    throw new FirstLoginValidationException();

                if (newPassword.Contains(user.UserName, StringComparison.OrdinalIgnoreCase) ||
                    hasher.VerifyHashedPassword(user, cred.PasswordHash, newPassword) !=
                        PasswordVerificationResult.Failed ||
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                        { "password123456789", "123456789012345", "qwerty123456789" }
                        .Contains(newPassword))
                    throw new FirstLoginValidationException();

                user.PasswordHash = hasher.HashPassword(user, newPassword);
                user.IsActive = true;
                user.SecurityStamp = Guid.NewGuid().ToString("N");
                user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                user.IsLockedOut = false;
                user.LockoutEndUtc = null;
                user.AccessFailedCount = 0;
                user.LastModifiedAt = now;
                await db.SaveChangesAsync(ct);

                var affected = await TenantMemberLifecycleSql.ConsumeFirstLoginChallengeAsync(db, ch.Id, now, ct);
                var used = await TenantMemberLifecycleSql.ConsumeTemporaryCredentialAsync(db, cred.Id, now, ct);
                if (affected != 1 || used != 1) throw new FirstLoginValidationException();
                await TenantMemberLifecycleSql.RevokeOutstandingAsync(db, ch.TenantId, user.Id, now, ct);
                await AuditAsync(db, ch.TenantId, user.Id, user.Id, "temp_activated", ct);
                await tx.CommitAsync(ct);
                // No auth session or normal OAuth token is created. Caller must
                // redirect to ordinary login and authenticate with the NEW password.
            });
        }
        catch (Exception e) when (IsSerializationAbort(e)) { throw new FirstLoginValidationException(); }
    }

    // EF may wrap provider conflicts from SaveChanges. Never retry a partial write
    // or disclose which account/proof caused the conflict.
    internal static bool IsSerializationAbort(Exception error) => error switch
    {
        DbUpdateConcurrencyException => true,
        PostgresException pg => pg.SqlState is "40001" or "40P01",
        SqlException sql => sql.Number is 1205 or 3960,
        DbUpdateException update when update.InnerException is not null => IsSerializationAbort(update.InnerException),
        InvalidOperationException wrapper when wrapper.InnerException is not null => IsSerializationAbort(wrapper.InnerException),
        _ => false
    };

    private static Task AuditAsync(IdentityDbContext db, Guid tenantId,
        Guid actorId, Guid targetId, string action, CancellationToken ct) =>
        TenantMemberLifecycleSql.AuditAsync(db, tenantId, actorId, targetId, action, ct);
}
