using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

/// <summary>
/// A committed Tenant record registers exactly one canonical callback under the
/// platform-owned workspace domain. No arbitrary Domain field, wildcard redirect,
/// forwarded query parameter or client-supplied URL becomes a registration.
/// </summary>
public sealed class TenantBffCallbackCatalog(IdentityDbContext db, IConfiguration configuration)
{
    public static bool TryGetSlug(string? callback, IConfiguration configuration, out string slug)
    {
        slug = string.Empty;
        if (!configuration.GetValue<bool>("Identity:Bff:Enabled") ||
            !Uri.TryCreate(callback, UriKind.Absolute, out var uri))
            return false;

        var domain = configuration["Tenant:WorkspaceBaseDomain"]?.Trim().Trim('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(domain) || Uri.CheckHostName(domain) != UriHostNameType.Dns)
            return false;

        var suffix = "." + domain;
        var host = uri.Host;
        if (host.Length > 253 || !host.EndsWith(suffix, StringComparison.Ordinal))
            return false;

        var candidate = host[..^suffix.Length];
        if (!PublicSignup.IsAllowedWorkspaceSlug(candidate) ||
            (configuration.GetSection("Identity:Bff:SystemHosts").Get<string[]>() ?? [])
                .Any(x => string.Equals(x.Trim().TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase)))
            return false;

        // Compare the entire original URI, not a normalized prefix or suffix.
        // This rejects ports, userinfo, escapes, nested hosts, queries, fragments,
        // HTTP, and all paths except the one actual BFF callback.
        if (!string.Equals(callback, $"https://{candidate}.{domain}/signin-oidc", StringComparison.Ordinal))
            return false;

        slug = candidate;
        return true;
    }

    public async Task<bool> IsRegisteredAsync(string? callback, CancellationToken ct = default)
    {
        if (!TryGetSlug(callback, configuration, out var slug))
            return false;

        // Slug is globally unique; keep the final exact comparison even with
        // a case-insensitive SQL Server collation. Never authorize the Master.
        var registered = await db.Tenants.AsNoTracking()
            .Where(x => x.Slug == slug && x.IsActive && x.Id != DefaultSeedData.MasterTenantId)
            .Select(x => x.Slug).SingleOrDefaultAsync(ct);
        return string.Equals(registered, slug, StringComparison.Ordinal);
    }
}
