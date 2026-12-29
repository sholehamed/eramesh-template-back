using Application.Shared.Abstractions.Messaging;
using Application.Shared.Models;
using Modules.System.Identity.Application.Features.Users.Queries;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Web.Util;
using Modules.System.Identity.Domain.Entities;


namespace Modules.System.Identity.Web.Endpoints;

public class Users : EndpointGroupBase
{
    public override void Map(WebApplication app)
    {
        app.MapGroup(this).RequireAuthorization("SystemAdministrator")

            .MapPost(UserPagedList, "pagedList", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.PAGED", "users", "USERS.READ", "List users"))
            .MapGet(UserGetById, "{id}", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.DETAIL", "users", "USERS.READ", "User details"))
            .MapGet(UserAvatar, "{id:guid}/avatar", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.AVATAR", "users", "USERS.READ", "User avatar thumbnail", enforceAlways: true))
            .MapGet(IsUsernameTaken, "isUserNameTaken", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.USERNAME-CHECK", "users", "USERS.READ", "Check username"))
            .MapPost(UserCreate, configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.CREATE", "users", "USERS.CREATE", "Create user"))
            .MapPut(UserUpdate, "{id}", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.UPDATE", "users", "USERS.UPDATE", "Update user"))
            .MapDelete(UserDelete, "{id}", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.DELETE", "users", "USERS.DELETE", "Delete user"))
            .MapPatch(UserChangeState, "{id}", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.CHANGE-STATE", "users", "USERS.CHANGE-STATE", "Change user state"))
            .MapPatch(UserChangeLockState, "{id}/changeLock", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.CHANGE-LOCK", "users", "USERS.CHANGE-LOCK", "Change user lock state"))
            .MapPut(GrantPlatformUserRole, "{id:guid}/roles/{roleId:guid}", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.GRANT-ROLE", "users", "USERS.ASSIGN-ROLE", "Grant user role"))
            .MapDelete(RevokePlatformUserRole, "{id:guid}/roles/{roleId:guid}", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.REVOKE-ROLE", "users", "USERS.ASSIGN-ROLE", "Revoke user role"))
            .MapPut(AllowPlatformUserPermission, "{id:guid}/permissions/{permissionId:guid}/allow", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.ALLOW-PERMISSION", "users", "USERS.ASSIGN-PERMISSION", "Allow user permission"))
            .MapPut(DenyPlatformUserPermission, "{id:guid}/permissions/{permissionId:guid}/deny", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.DENY-PERMISSION", "users", "USERS.ASSIGN-PERMISSION", "Deny user permission"))
            .MapDelete(RemovePlatformUserPermission, "{id:guid}/permissions/{permissionId:guid}", configure: e => e.WithFeatureEndpoint("SYSTEM.USERS.REMOVE-PERMISSION", "users", "USERS.ASSIGN-PERMISSION", "Remove user permission override"))

        ;
    }

    // Both routes inherit SystemAdministrator and the service independently
    // revalidates the live actor/target state before changing a grant.
    public async Task<Results<NoContent, ForbidHttpResult>> GrantPlatformUserRole(
        PlatformUserRoleWriteService grants, HttpContext http, Guid id,
        Guid roleId, CancellationToken cancellationToken)
    {
        try
        {
            await grants.ChangeAsync(http.User, id, roleId, assign: true, cancellationToken: cancellationToken);
            return TypedResults.NoContent();
        }
        catch (UnauthorizedAccessException) { return TypedResults.Forbid(); }
    }

    public async Task<Results<NoContent, ForbidHttpResult>> RevokePlatformUserRole(
        PlatformUserRoleWriteService grants, HttpContext http, Guid id,
        Guid roleId, CancellationToken cancellationToken)
    {
        try
        {
            await grants.ChangeAsync(http.User, id, roleId, assign: false, cancellationToken: cancellationToken);
            return TypedResults.NoContent();
        }
        catch (UnauthorizedAccessException) { return TypedResults.Forbid(); }
    }

    // An explicit user denial supersedes both direct and inherited role/group
    // grants in SystemPermissionHandler. These endpoints only mutate one
    // non-reserved Master UserPermission override at a time.
    public async Task<Results<NoContent, ForbidHttpResult>> AllowPlatformUserPermission(
        PlatformUserPermissionWriteService permissions, HttpContext http,
        Guid id, Guid permissionId, CancellationToken cancellationToken)
    {
        try
        {
            await permissions.ChangeAsync(http.User, id, permissionId,
                isGranted: true, cancellationToken: cancellationToken);
            return TypedResults.NoContent();
        }
        catch (UnauthorizedAccessException) { return TypedResults.Forbid(); }
    }

    public async Task<Results<NoContent, ForbidHttpResult>> DenyPlatformUserPermission(
        PlatformUserPermissionWriteService permissions, HttpContext http,
        Guid id, Guid permissionId, CancellationToken cancellationToken)
    {
        try
        {
            await permissions.ChangeAsync(http.User, id, permissionId,
                isGranted: false, cancellationToken: cancellationToken);
            return TypedResults.NoContent();
        }
        catch (UnauthorizedAccessException) { return TypedResults.Forbid(); }
    }

    public async Task<Results<NoContent, ForbidHttpResult>> RemovePlatformUserPermission(
        PlatformUserPermissionWriteService permissions, HttpContext http,
        Guid id, Guid permissionId, CancellationToken cancellationToken)
    {
        try
        {
            await permissions.ChangeAsync(http.User, id, permissionId,
                isGranted: null, cancellationToken: cancellationToken);
            return TypedResults.NoContent();
        }
        catch (UnauthorizedAccessException) { return TypedResults.Forbid(); }
    }

    // FR-14B-1: the legacy CQRS command accepts arbitrary TenantId and/or
    // password changes. Never dispatch it through a System endpoint.
    // Dedicated scoped, audited account lifecycle APIs are required before
    // ordinary create/edit/delete/state/lock operations can be re-enabled.
    public ForbidHttpResult UserDelete(Guid id) => TypedResults.Forbid();
    public async Task<Results<Ok<bool>, BadRequest>> IsUsernameTaken(IDispatcher sender, [AsParameters] IsUsernameTakenQuery parameter, CancellationToken cancellationToken = default)
    {
        var res = await sender.Query(parameter, cancellationToken);
        return TypedResults.Ok(res);
    }
    public async Task<Results<Ok<PagedList<UserPagedListDto>>, BadRequest>> UserPagedList(IDispatcher sender, UserPagedListQuery parameter, CancellationToken cancellationToken = default)
    {
        var res = await sender.Query(parameter, cancellationToken);
        return TypedResults.Ok(res);
    }

    // The existing SystemAdministrator group plus the always-enforced USERS.READ
    // grant authorizes this narrow entity view, not arbitrary media access.
    public async Task<IResult> UserAvatar([FromServices] ITenantContext current,
        [FromServices] IIdentityDbContext db, [FromServices] IUserAvatarMediaReader media,
        Guid id, HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers["Cache-Control"] = "no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!current.IsSystemContext || !current.IsSuperAdmin || current.IsFilterDisabled ||
            current.UserId is not Guid actor || actor == Guid.Empty)
            return TypedResults.Forbid();

        // Same tenant-user population as UserPagedList/UserGetById. The client
        // supplies a user ID only; ownership and actual image binding are read
        // from the database, never inferred from an arbitrary file ID.
        var binding = await db.Users.AsNoTracking()
            .Where(u => u.Id == id && u.UserType == UserType.Tenant &&
                u.TenantId.HasValue && u.TenantId != Guid.Empty &&
                u.ImageId.HasValue && u.ImageId != Guid.Empty)
            .Select(u => new { u.Id, TenantId = u.TenantId!.Value, MediaId = u.ImageId!.Value })
            .SingleOrDefaultAsync(cancellationToken);
        if (binding is null)
            return TypedResults.NotFound();

        var result = await media.OpenThumbnailAsync(binding.MediaId, binding.Id,
            binding.TenantId, cancellationToken);
        if (result is null)
            return TypedResults.NotFound();

        return Results.File(result.Content, result.ContentType, enableRangeProcessing: false);
    }

    public async Task<Results<Ok<UserGetByIdDto>, NotFound>> UserGetById([FromServices] IDispatcher sender, Guid id, CancellationToken cancellationToken = default)
    {
        try
        {
            var res = await sender.Query(new UserGetByIdQuery(id, UserType.Tenant), cancellationToken);
            return TypedResults.Ok(res);
        }
        catch (KeyNotFoundException) { return TypedResults.NotFound(); }
    }
    // FR-14B-1: the legacy CQRS command accepts arbitrary TenantId and/or
    // password changes. Never dispatch it through a System endpoint.
    // Dedicated scoped, audited account lifecycle APIs are required before
    // ordinary create/edit/delete/state/lock operations can be re-enabled.
    public ForbidHttpResult UserCreate() => TypedResults.Forbid();
    // FR-14B-1: the legacy CQRS command accepts arbitrary TenantId and/or
    // password changes. Never dispatch it through a System endpoint.
    // Dedicated scoped, audited account lifecycle APIs are required before
    // ordinary create/edit/delete/state/lock operations can be re-enabled.
    public ForbidHttpResult UserUpdate(Guid id) => TypedResults.Forbid();
    // FR-14B-1: the legacy CQRS command accepts arbitrary TenantId and/or
    // password changes. Never dispatch it through a System endpoint.
    // Dedicated scoped, audited account lifecycle APIs are required before
    // ordinary create/edit/delete/state/lock operations can be re-enabled.
    public ForbidHttpResult UserChangeState(Guid id) => TypedResults.Forbid();
    // FR-14B-1: the legacy CQRS command accepts arbitrary TenantId and/or
    // password changes. Never dispatch it through a System endpoint.
    // Dedicated scoped, audited account lifecycle APIs are required before
    // ordinary create/edit/delete/state/lock operations can be re-enabled.
    public ForbidHttpResult UserChangeLockState(Guid id) => TypedResults.Forbid();


}