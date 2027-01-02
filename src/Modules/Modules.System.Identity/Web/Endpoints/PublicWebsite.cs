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

        var slug = WorkspaceSlug(http, product);
        if (slug is null) return Results.NotFound(new WebsiteState("not_found"));

        var master = DefaultSeedData.MasterTenantId;
        var website = await db.Tenants.AsNoTracking()
            .Where(t => t.Slug == slug && t.IsActive && t.Id != master)
            .Select(t => new { t.PublicWebsitePublished }).SingleOrDefaultAsync(ct);
        if (website is null) return Results.NotFound(new WebsiteState("not_found"));
        var published = WebsiteContent.Read(website.PublicWebsitePublished);
        return Results.Ok(published is null ? new WebsiteState("unpublished") : new WebsiteState("published", published.PublicProjection()));
    }

    public static string? WorkspaceSlug(HttpContext http, ProductConfiguration product)
    {
        var host = http.Request.Host.Host.TrimEnd('.').ToLowerInvariant();
        var suffix = "." + product.WorkspaceBaseDomain;
        if (host.Length > 253 || !host.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var slug = host[..^suffix.Length];
        return PublicSignup.IsAllowedWorkspaceSlug(slug) && slug != "identity" ? slug : null;
    }
}
