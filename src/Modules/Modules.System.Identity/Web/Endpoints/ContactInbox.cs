using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Web.Util;

namespace Modules.System.Identity.Web.Endpoints;

public sealed class ContactInbox : EndpointGroupBase
{
    public const string Permission = "CONTACT-INBOX.READ";

    public override void Map(WebApplication app)
    {
        app.MapGroup(this).RequireAuthorization("SystemAdministrator")
            .MapGet(ListAsync, "messages", configure: e =>
            {
                e.WithFeatureEndpoint("SYSTEM.CONTACT-INBOX.LIST", "contact-inbox", Permission,
                    "List contact messages", enforceAlways: true);
                e.Produces<ContactPage>(200).Produces(400).Produces(403);
            })
            .MapGet(DetailAsync, "messages/{id:guid}", configure: e =>
            {
                e.WithFeatureEndpoint("SYSTEM.CONTACT-INBOX.DETAIL", "contact-inbox", Permission,
                    "Read contact message", enforceAlways: true);
                e.Produces<ContactDetails>(200).Produces(403).Produces(404);
            });
    }

    private static bool Allowed(HttpContext http, ITenantContext current)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return current.IsSystemContext && current.IsSuperAdmin &&
            current.UserId is Guid actor && actor != Guid.Empty;
    }

    public static async Task<IResult> ListAsync(HttpContext http, ITenantContext current,
        [FromServices] IContactInboxReader inbox, DateTime? beforeUtc, Guid? beforeId, CancellationToken ct)
    {
        if (!Allowed(http, current)) return TypedResults.Forbid();
        if (beforeUtc.HasValue != beforeId.HasValue || beforeId == Guid.Empty ||
            beforeUtc is { Kind: not DateTimeKind.Utc }) return TypedResults.BadRequest();
        ContactCursor? cursor = beforeUtc is DateTime time && beforeId is Guid id
            ? new ContactCursor(time, id) : null;
        return TypedResults.Ok(await inbox.ListAsync(25, cursor, ct));
    }

    public static async Task<IResult> DetailAsync(Guid id, HttpContext http, ITenantContext current,
        [FromServices] IContactInboxReader inbox, CancellationToken ct)
    {
        if (!Allowed(http, current)) return TypedResults.Forbid();
        var result = await inbox.FindAsync(id, ct);
        if (result is null) return TypedResults.NotFound();
        return TypedResults.Ok(result);
    }
}
