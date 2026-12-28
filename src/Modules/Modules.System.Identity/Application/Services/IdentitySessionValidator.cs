using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using OpenIddict.Abstractions;

namespace Modules.System.Identity.Application.Services;

/// <summary>
/// Revalidates Identity Server sessions and native access token account epochs.
/// Claims are never treated as the source of truth for account, tenant or permissions.
/// </summary>
public sealed class IdentitySessionValidator(
    IIdentityDbContext db,
    IIdentityPrincipalFactory principalFactory) : IIdentitySessionValidator
{
    public async Task<ClaimsPrincipal?> ValidateAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(principal.FindFirstValue("auth_time"), out var authTime))
            return null;

        var account = await FindCurrentAccountAsync(principal, false, cancellationToken);
        if (account is not { } current)
            return null;

        return await principalFactory.CreateAsync(
            current.User, current.Context, current.Tenant, authTime, cancellationToken);
    }

    // Only call for a cryptographically validated access token. No permission
    // snapshot is rebuilt on ordinary API requests; endpoint gates stay live.
    public async Task<bool> IsAccessTokenCurrentAsync(
        ClaimsPrincipal principal, CancellationToken cancellationToken = default)
        => await FindCurrentAccountAsync(principal, true, cancellationToken) is not null;

    private async Task<(User User, IdentityLoginContext Context, Tenant? Tenant)?> FindCurrentAccountAsync(
        ClaimsPrincipal principal, bool accessToken, CancellationToken cancellationToken)
    {
        if (principal.Identity?.IsAuthenticated != true ||
            !Guid.TryParse(principal.FindFirstValue(OpenIddictConstants.Claims.Subject), out var userId))
        {
            return null;
        }

        var accountType = principal.FindFirstValue("account_type");
        var stamp = principal.FindFirstValue(accessToken
            ? IdentityPrincipalDestinations.AccessSessionClaim : "security_stamp");

        if (string.IsNullOrWhiteSpace(stamp))
        {
            return null;
        }

        var now = DateTime.UtcNow;
        User? user;
        Tenant? tenant = null;
        IdentityLoginContext context;

        if (accountType == "system")
        {
            if (principal.HasClaim(c => c.Type is "tenant_id" or "tenant"))
                return null;

            context = IdentityLoginContext.System;
            user = await db.Users.IgnoreQueryFilters(["tenant"])
                .AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.Id == userId &&
                    x.UserType == UserType.System &&
                    x.TenantId == null &&
                    x.IsActive,
                    cancellationToken);
        }
        else if (accountType == "tenant")
        {
            if (!Guid.TryParse(principal.FindFirstValue("tenant_id"), out var tenantId))
                return null;

            var tenantSlug = principal.FindFirstValue("tenant");
            if (string.IsNullOrWhiteSpace(tenantSlug))
                return null;

            tenant = await db.Tenants.AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.Id == tenantId &&
                    x.Slug == tenantSlug &&
                    x.IsActive,
                    cancellationToken);

            if (tenant is null)
                return null;

            context = IdentityLoginContext.Tenant;
            user = await db.Users.IgnoreQueryFilters(["tenant"])
                .AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.Id == userId &&
                    x.TenantId == tenantId &&
                    x.UserType == UserType.Tenant &&
                    x.IsActive,
                    cancellationToken);
        }
        else
        {
            return null;
        }

        if (user is null ||
            user.IsLockedOut ||
            user.LockoutEndUtc.HasValue && user.LockoutEndUtc.Value > now ||
            string.IsNullOrWhiteSpace(user.SecurityStamp) ||
            !string.Equals(accessToken
                ? IdentityPrincipalDestinations.Fingerprint(user.SecurityStamp)
                : user.SecurityStamp, stamp, StringComparison.Ordinal))
        {
            return null;
        }

        return (user, context, tenant);
    }
}
