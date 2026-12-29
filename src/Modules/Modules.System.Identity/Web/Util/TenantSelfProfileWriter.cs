using System.Data;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Web.Util;

/// <summary>Intrinsic self-service, not a delegable Tenant administration permission.</summary>
public static class TenantSelfProfileWriter
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record UpdateRequest(string? FirstName, string? LastName, string? ExpectedVersion);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword)
    {
        public override string ToString() => "ChangePasswordRequest { [REDACTED] }";
    }
    public enum PasswordChangeStatus { Changed, Denied, Invalid }
    public sealed record Profile(Guid Id, Guid TenantId, string UserName, string? Email,
        string? FirstName, string? LastName, string Version, bool CanEdit);

    private static bool HasScope(ITenantContext current, bool write) =>
        !current.IsSystemContext && current.UserId is Guid actor && actor != Guid.Empty &&
        current.ActiveTenantId is Guid tenant && tenant != Guid.Empty &&
        current.HomeTenantId == tenant && current.ReadableTenantIds.Contains(tenant) &&
        (!write || current.WritableTenantIds.Contains(tenant));

    private static IQueryable<User> Eligible(ITenantContext current, IdentityDbContext db)
    {
        var actor = current.UserId!.Value;
        var tenant = current.ActiveTenantId!.Value;
        var now = DateTime.UtcNow;
        return db.Users.Where(u => u.Id == actor && u.TenantId == tenant &&
            u.UserType == UserType.Tenant && u.IsActive && !u.IsLockedOut &&
            (u.LockoutEndUtc == null || u.LockoutEndUtc <= now) &&
            db.Tenants.Any(t => t.Id == tenant && t.IsActive));
    }

    private static Profile View(User user, bool canEdit) =>
        new(user.Id, user.TenantId!.Value, user.UserName, user.Email,
            user.FirstName, user.LastName,
            user.RowVersion is { Length: 8 } ? Convert.ToBase64String(user.RowVersion) : "",
            canEdit && user.RowVersion is { Length: 8 });

    public static async Task<Profile?> ReadAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
    {
        if (!HasScope(current, false)) return null;
        var user = await Eligible(current, db).AsNoTracking().SingleOrDefaultAsync(ct);
        return user is null ? null : View(user, HasScope(current, true) && TenantSecuritySql.Supports(db));
    }

    // The existing session validators check SecurityStamp (or its fingerprint)
    // for native access/refresh, Identity cookies and protected BFF tickets.
    // Rotating it in the same commit invalidates all pre-change sessions.
    public static async Task<PasswordChangeStatus> ChangePasswordAsync(ITenantContext current,
        IdentityDbContext db, IPasswordHasher<User> hasher, ChangePasswordRequest? request, CancellationToken ct)
    {
        if (!HasScope(current, true) || !TenantSecuritySql.Supports(db)) return PasswordChangeStatus.Denied;
        if (request?.CurrentPassword is not { Length: >= 1 and <= 128 } oldPassword ||
            request.NewPassword is not { Length: >= 15 and <= 128 } newPassword ||
            newPassword.Any(char.IsControl) || string.IsNullOrWhiteSpace(newPassword) ||
            string.Equals(oldPassword, newPassword, StringComparison.Ordinal) ||
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "password123456789", "123456789012345", "qwerty123456789" }.Contains(newPassword))
            return PasswordChangeStatus.Invalid;

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!HasScope(current, true)) return PasswordChangeStatus.Denied;
            var eligible = Eligible(current, db);
            var user = await eligible.SingleOrDefaultAsync(ct);
            if (user is null) return PasswordChangeStatus.Denied;
            await db.Entry(user).ReloadAsync(ct);
            if (db.Entry(user).State == EntityState.Detached || !await eligible.AnyAsync(ct))
                return PasswordChangeStatus.Denied;
            if (string.IsNullOrEmpty(user.UserName) || string.IsNullOrWhiteSpace(user.SecurityStamp) ||
                newPassword.Contains(user.UserName, StringComparison.OrdinalIgnoreCase) ||
                hasher.VerifyHashedPassword(user, user.PasswordHash, oldPassword) == PasswordVerificationResult.Failed)
                return PasswordChangeStatus.Invalid;

            user.PasswordHash = hasher.HashPassword(user, newPassword);
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            user.AccessFailedCount = 0;
            var now = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            var tenant = user.TenantId!.Value;
            await TenantMemberLifecycleSql.RevokeTemporaryCredentialsAsync(db, tenant, user.Id, now, ct);
            await TenantMemberLifecycleSql.RevokeFirstLoginChallengesAsync(db, tenant, user.Id, now, ct);
            await TenantMemberLifecycleSql.RevokeOutstandingAsync(db, tenant, user.Id, now, ct);
            await TenantMemberLifecycleSql.AuditAsync(db, tenant, user.Id, user.Id, "password_changed", ct);
            await tx.CommitAsync(ct);
            return PasswordChangeStatus.Changed;
        });
    }

    public static async Task<Profile?> UpdateAsync(ITenantContext current, IdentityDbContext db,
        UpdateRequest? request, CancellationToken ct)
    {
        if (!HasScope(current, true) || !TenantSecuritySql.Supports(db)) return null;
        var first = request?.FirstName?.Trim() ?? "";
        var last = request?.LastName?.Trim() ?? "";
        if (first.Length is < 1 or > 80 || last.Length is < 1 or > 80 ||
            first.Any(char.IsControl) || last.Any(char.IsControl))
            throw new TenantMemberProfileValidationException("First and last name must have 1-80 characters.");
        byte[] version;
        try { version = Convert.FromBase64String(request?.ExpectedVersion ?? ""); }
        catch (FormatException) { throw new TenantMemberProfileValidationException("Invalid profile version."); }
        if (version.Length != 8) throw new TenantMemberProfileValidationException("Invalid profile version.");

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!HasScope(current, true)) return (Profile?)null;
            var eligible = Eligible(current, db);
            var user = await eligible.SingleOrDefaultAsync(ct);
            if (user is null) return null;
            await db.Entry(user).ReloadAsync(ct);
            if (db.Entry(user).State == EntityState.Detached || !await eligible.AnyAsync(ct))
                return null;
            if (user.RowVersion is null || !user.RowVersion.SequenceEqual(version))
                throw new TenantMemberProfileConflictException();
            if (user.FirstName != first || user.LastName != last)
            {
                user.FirstName = first;
                user.LastName = last;
                await db.SaveChangesAsync(ct);
                await TenantMemberLifecycleSql.AuditAsync(db, user.TenantId!.Value, user.Id, user.Id, "update", ct);
            }
            await tx.CommitAsync(ct);
            return View(user, true);
        });
    }
    // Internal only: the existing serialized Profile contract is unchanged.
    public sealed record AvatarBinding(Profile Profile, Guid? MediaId);

    private static bool SameAvatarScope(ITenantContext current, Guid actor, Guid tenant, bool write) =>
        !current.IsFilterDisabled && HasScope(current, write) &&
        current.UserId == actor && current.ActiveTenantId == tenant;

    public static async Task<AvatarBinding?> ReadAvatarBindingAsync(ITenantContext current,
        IdentityDbContext db, CancellationToken ct)
    {
        if (current.IsFilterDisabled || !HasScope(current, false)) return null;
        var actor = current.UserId!.Value;
        var tenant = current.ActiveTenantId!.Value;
        var user = await Eligible(current, db).AsNoTracking().SingleOrDefaultAsync(ct);
        if (user is null || !SameAvatarScope(current, actor, tenant, false)) return null;
        return new AvatarBinding(View(user, SameAvatarScope(current, actor, tenant, true) &&
            TenantSecuritySql.Supports(db)), user.ImageId);
    }

    /// <summary>
    /// Preflight the live account/version, prepare exactly one privately owned avatar,
    /// then bind it using the same serializable profile version and audit boundary.
    /// No client-provided media, user or tenant ID. Do not retry media creation with
    /// the Identity execution strategy or delete bytes after an ambiguous commit.
    /// </summary>
    public static async Task<AvatarBinding?> ReplaceAvatarAsync(ITenantContext current,
        IdentityDbContext db, IUserAvatarMediaWriter media, byte[] input, string? contentType,
        string? expectedVersion, CancellationToken ct)
    {
        if (current.IsFilterDisabled || !HasScope(current, true) || !TenantSecuritySql.Supports(db)) return null;
        if (expectedVersion is not { Length: 12 })
            throw new TenantMemberProfileValidationException("Invalid profile version.");
        byte[] version;
        try { version = Convert.FromBase64String(expectedVersion); }
        catch (FormatException) { throw new TenantMemberProfileValidationException("Invalid profile version."); }
        if (version.Length != 8 || Convert.ToBase64String(version) != expectedVersion)
            throw new TenantMemberProfileValidationException("Invalid profile version.");

        var actor = current.UserId!.Value;
        var tenant = current.ActiveTenantId!.Value;
        var before = await ReadAvatarBindingAsync(current, db, ct);
        if (before is null || !before.Profile.CanEdit || before.Profile.Id != actor ||
            before.Profile.TenantId != tenant || !SameAvatarScope(current, actor, tenant, true))
            return null;
        if (before.Profile.Version != expectedVersion)
            throw new TenantMemberProfileConflictException();

        // Separate FileStorage persistence, outside the Identity retry strategy.
        var mediaId = await media.PrepareAsync(actor, tenant, input, contentType, ct);
        if (mediaId == Guid.Empty || mediaId == before.MediaId)
            throw new InvalidOperationException("Avatar preparation did not return a new media record.");
        if (!SameAvatarScope(current, actor, tenant, true)) return null;
        ct.ThrowIfCancellationRequested();

        // This flag is deliberately outside the retry delegate. Once any
        // attempt enters CommitAsync, a later conflict or error cannot prove
        // the prepared ID was never bound (e.g. unknown commit outcome).
        var commitAttempted = false;
        AvatarBinding? result;
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            result = await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                if (!SameAvatarScope(current, actor, tenant, true)) return (AvatarBinding?)null;
                var eligible = Eligible(current, db);
                var user = await eligible.SingleOrDefaultAsync(ct);
                if (user is null) return null;
                await db.Entry(user).ReloadAsync(ct);
                if (db.Entry(user).State == EntityState.Detached || !await eligible.AnyAsync(ct) ||
                    !SameAvatarScope(current, actor, tenant, true))
                    return null;
                if (user.RowVersion is null || !user.RowVersion.SequenceEqual(version))
                    throw new TenantMemberProfileConflictException();

                user.ImageId = mediaId;
                await db.SaveChangesAsync(ct);
                await TenantMemberLifecycleSql.AuditAsync(db, tenant, actor, actor, "update", ct);
                if (!SameAvatarScope(current, actor, tenant, true)) return null;
                commitAttempted = true;
                await tx.CommitAsync(ct);
                return new AvatarBinding(View(user, true), mediaId);
            });
        }
        catch (TenantMemberProfileConflictException) when (!commitAttempted)
        {
            // The Identity transaction has unwound; there was no commit attempt.
            // Retire only the newly prepared, never-bound ID.
            if (SameAvatarScope(current, actor, tenant, true))
                await media.TryReleaseTerminalAsync(actor, tenant, mediaId, ct);
            throw;
        }

        if (SameAvatarScope(current, actor, tenant, true))
        {
            if (result is not null && before.MediaId is Guid previous)
                // Successful commit: the superseded dedicated ID is terminal.
                await media.TryReleaseTerminalAsync(actor, tenant, previous, ct);
            else if (result is null && !commitAttempted)
                // Definitive denial before commit. No deletion, only a marker.
                await media.TryReleaseTerminalAsync(actor, tenant, mediaId, ct);
        }
        // Unexpected exceptions, cancellation or any uncertain commit retain both.
        return result;
    }
}
