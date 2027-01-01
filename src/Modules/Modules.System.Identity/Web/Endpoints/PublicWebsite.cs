using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Web.Shared.Util;
using Modules.System.Identity.Web.Util;

namespace Modules.System.Identity.Web.Endpoints;

/// <summary>Host-bound public website discovery. This does not publish private workspace data.</summary>
public static class PublicWebsite
{
    public sealed record WebsiteState(string State, WebsiteContent? Content = null);

    public static void Map(WebApplication app, string backendPrefix)
    {
        app.MapGet($"/{backendPrefix.Trim('/')}/public/website", Get)
            .AllowAnonymous()
            .RequireRateLimiting("public-website")
            .WithTags("Public Website");
    }

    public static async Task<IResult> Get(HttpContext http, ProductConfiguration product,
        IdentityDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var host = http.Request.Host.Host.TrimEnd('.').ToLowerInvariant();
        var domain = product.WorkspaceBaseDomain;
        if (host == domain || host == "www." + domain)
            return Results.Ok(new WebsiteState("platform"));

        var suffix = "." + domain;
        if (host.Length > 253 || !host.EndsWith(suffix, StringComparison.Ordinal))
            return Results.NotFound(new WebsiteState("not_found"));

        var slug = host[..^suffix.Length];
        // Never resolve a custom domain, nested hostname, request-body tenant,
        // forwarded tenant header, or system tenant to a public website.
        if (!PublicSignup.IsAllowedWorkspaceSlug(slug) || slug == "identity")
            return Results.NotFound(new WebsiteState("not_found"));

        var master = DefaultSeedData.MasterTenantId;
        var website = await db.Tenants.AsNoTracking()
            .Where(t => t.Slug == slug && t.IsActive && t.Id != master)
            .Select(t => new { t.PublicWebsitePublished }).SingleOrDefaultAsync(ct);
        if (website is null) return Results.NotFound(new WebsiteState("not_found"));
        var published = WebsiteContent.Read(website.PublicWebsitePublished);
        return Results.Ok(published is null ? new WebsiteState("unpublished") : new WebsiteState("published", published));
    }
}
