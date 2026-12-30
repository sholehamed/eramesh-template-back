using System.Data;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using OpenIddict.Abstractions;

namespace Modules.System.Identity.Web.Endpoints;

public sealed class SystemProfile : EndpointGroupBase
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record NameRequest(string? FirstName, string? LastName, string? ExpectedVersion);

    public override void Map(WebApplication app)
    {
        app.MapGroup(this).RequireAuthorization("SystemAdministrator")
            .MapGet(ReadSelf, "me")
            .MapPut(UpdateSelf, "me");
    }

    public static Task<IResult> ReadSelf(HttpContext http, IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, IConfiguration config, CancellationToken ct) =>
        ExecuteAsync(http, db, gateway, config, null, ct);

    public static Task<IResult> UpdateSelf(HttpContext http, IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, IConfiguration config, NameRequest request, CancellationToken ct) =>
        ExecuteAsync(http, db, gateway, config, request, ct);

    private static async Task<IResult> ExecuteAsync(HttpContext http, IdentityDbContext db,
        AuthorizedPlatformMasterWrite gateway, IConfiguration config, NameRequest? input, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps || !config.GetValue<bool>("Identity:PlatformAccounts:SelfProfileEnabled") ||
            !SystemAccountFirstLoginSql.Supports(db) ||
            !Guid.TryParse(http.User.FindFirstValue(OpenIddictConstants.Claims.Subject), out var id) ||
            id == Guid.Empty) return Results.Forbid();

        var first = input?.FirstName?.Trim() ?? "";
        var last = input?.LastName?.Trim() ?? "";
        if (input is not null && (first.Length is < 1 or > 80 || last.Length is < 1 or > 80 ||
            first.Any(char.IsControl) || last.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(input.ExpectedVersion) || input.ExpectedVersion.Length > 128))
            return Results.BadRequest();

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async Task<IResult> () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                using var scope = await gateway.BeginAsync(http.User, cancellationToken: ct);
                var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.Id == id && x.UserType == UserType.System && x.TenantId == null && x.IsActive, ct);
                if (user is null) return Results.Forbid();
                var version = user.ConcurrencyStamp;
                if (string.IsNullOrWhiteSpace(version)) return Results.Conflict();
                if (input is null)
                {
                    await tx.CommitAsync(ct);
                    return Results.Ok(new { user.FirstName, user.LastName, version });
                }
                if (version != input.ExpectedVersion) return Results.Conflict();
                var changed = new List<string>();
                if (first != user.FirstName) changed.Add("firstName");
                if (last != user.LastName) changed.Add("lastName");
                if (changed.Count > 0)
                {
                    var next = Guid.NewGuid().ToString("N");
                    if (await SystemAccountLifecyclePersistence.SelfNameAsync(db, id, version,
                        first, last, next, DateTime.UtcNow, ct) != 1) return Results.Conflict();
                    await SystemAccountLifecyclePersistence.AuditAsync(db, id, user, "profile_updated",
                        string.Join(",", changed), next, user.IsActive, user.IsLockedOut, ct);
                    version = next;
                }
                await tx.CommitAsync(ct);
                return Results.Ok(new { firstName = first, lastName = last, version });
            });
        }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (Exception ex) when (SystemAccountFirstLoginSql.IsSerializationAbort(ex)) { return Results.Conflict(); }
    }
}
