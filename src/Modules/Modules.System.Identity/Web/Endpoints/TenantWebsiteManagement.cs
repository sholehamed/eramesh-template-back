using System.Data;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Web.Util;
using Npgsql;

namespace Modules.System.Identity.Web.Endpoints;

public static class TenantWebsiteManagement
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Change(string Action, string ExpectedVersion, WebsiteContent? Content);
    public sealed record Editor(Guid TenantId, string Version, WebsiteContent? Draft, WebsiteContent? Published);

    public static Task<bool> CanWriteAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
        => TenantWorkspacePermissionEvaluator.CanManageRegisteredOwnerActionAsync(current, db,
            TenantWorkspacePermissionCatalog.WebsiteManage, "tenant.workspace.website.manage", ct, requiredRead: null);

    public static void Map(WebApplication app, string backendPrefix)
    {
        var route = $"/{backendPrefix.Trim('/')}/tenant/workspace/business/website";
        app.MapGet(route, Read).RequireAuthorization().Produces<Editor>().WithTags("Tenant Website");
        app.MapPut(route, Update).RequireAuthorization().Produces<Editor>().WithTags("Tenant Website");
    }

    private static Editor View(Tenant row) => new(row.Id,
        row.RowVersion is { Length: 8 } ? Convert.ToBase64String(row.RowVersion) : "",
        WebsiteContent.Read(row.PublicWebsiteDraft), WebsiteContent.Read(row.PublicWebsitePublished));

    public static async Task<IResult> Read(ITenantContext current, IdentityDbContext db, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanWriteAsync(current, db, ct)) return Results.StatusCode(403);
        var row = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(
            t => t.Id == current.ActiveTenantId && t.Id != DefaultSeedData.MasterTenantId && t.IsActive, ct);
        return row is null ? Results.NotFound() : Results.Ok(View(row));
    }

    public static async Task<IResult> Update(ITenantContext current, IdentityDbContext db, HttpContext http, Change request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanWriteAsync(current, db, ct)) return Results.StatusCode(403);
        if (request.Action is not ("save" or "publish" or "unpublish") ||
            (request.Action != "save" && request.Content is not null))
            return Results.BadRequest();
        var content = WebsiteContent.Validate(request.Content);
        if (request.Action == "save" && content is null) return Results.BadRequest();
        byte[] version;
        try { version = Convert.FromBase64String(request.ExpectedVersion ?? ""); }
        catch (FormatException) { return Results.BadRequest(); }
        if (version.Length != 8) return Results.BadRequest();

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                if (!await CanWriteAsync(current, db, ct)) return (IResult)Results.StatusCode(403);
                var row = await db.Tenants.SingleOrDefaultAsync(
                    t => t.Id == current.ActiveTenantId && t.Id != DefaultSeedData.MasterTenantId && t.IsActive, ct);
                if (row is null) return Results.NotFound();
                await db.Entry(row).ReloadAsync(ct);
                if (db.Entry(row).State == EntityState.Detached || !row.IsActive) return Results.NotFound();
                if (row.RowVersion is null || !row.RowVersion.SequenceEqual(version)) return Results.Conflict();
                switch (request.Action)
                {
                    case "save":
                        // Old editors omit Sections. Preserve an explicit composition
                        // instead of accidentally revealing hidden contact/about fields.
                        var prior = WebsiteContent.Read(row.PublicWebsiteDraft);
                        var requested = content!;
                        var updated = WebsiteContent.Validate(requested.Sections is null && prior?.Sections is not null
                            ? requested with { Sections = prior.Sections } : requested);
                        if (updated is null) return Results.BadRequest();
                        row.PublicWebsiteDraft = updated.Serialize();
                        break;
                    case "publish":
                        var draft = WebsiteContent.Read(row.PublicWebsiteDraft);
                        if (draft is null) return Results.BadRequest();
                        row.PublicWebsitePublished = draft.Serialize();
                        break;
                    case "unpublish": row.PublicWebsitePublished = null; break;
                }
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return Results.Ok(View(row));
            });
        }
        catch (DbUpdateException) { return Results.Conflict(); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01") { return Results.Conflict(); }
        catch (SqlException e) when (e.Number is 1205 or 3960) { return Results.Conflict(); }
    }
}
