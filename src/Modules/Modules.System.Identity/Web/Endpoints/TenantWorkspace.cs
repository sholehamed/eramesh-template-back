using Application.Shared.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Npgsql;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Web.Util;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;

namespace Modules.System.Identity.Web.Endpoints;

/// <summary>Read the workspace owned by the authenticated tenant; never trust a client TenantId.</summary>
public static class TenantWorkspace
{
    // Authentication is already enforced by each endpoint's RequireAuthorization.
    // Explicit permission denials must be 403 for BOTH native bearer and the
    // opt-in BFF Cookie bridge. Results.Forbid() delegates to the default
    // OpenIddict bearer scheme and can issue 401 for a valid Cookie principal
    // that supplied no Authorization header (misleading re-login prompts).
    private static IResult DeniedAfterAuthentication() =>
        Results.StatusCode(StatusCodes.Status403Forbidden);

    public static void Map(WebApplication app, string backendPrefix)
    {
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace", Get)
            .RequireAuthorization()
            .WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/subscription/orders", GetMyPlanOrders)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/subscription/orders/history", GetMyPlanOrderHistory)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/subscription/orders", CreateMyPlanOrder)
            .RequireAuthorization().RequireRateLimiting("tenant-plan-order")
            .WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/subscription/orders/{{orderId:guid}}/redeem-payment-code", RedeemMyPlanOrderPaymentCode)
            .RequireAuthorization().RequireRateLimiting("tenant-plan-order")
            .WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/subscription/orders/{{orderId:guid}}/cancel", CancelMyPlanOrder)
            .RequireAuthorization().RequireRateLimiting("tenant-plan-order")
            .WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/subscription/me", GetSubscriptionShadow)
            .RequireAuthorization()
            .WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/subscription/usage", GetCurrentSubscriptionUsage)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/profile/me", GetMyProfile)
            .RequireAuthorization().Produces<TenantSelfProfileWriter.Profile>().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/profile/me", UpdateMyProfile)
            .RequireAuthorization().Produces<TenantSelfProfileWriter.Profile>().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/profile/me/avatar", GetMyAvatar)
            .RequireAuthorization().Produces(StatusCodes.Status200OK, typeof(Stream), "image/webp", "image/jpeg", "image/png")
            .Produces(StatusCodes.Status403Forbidden).Produces(StatusCodes.Status404NotFound).WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/profile/me/avatar", ReplaceMyAvatar)
            .RequireAuthorization().WithMetadata(new RequestSizeLimitAttribute(TenantAvatarUploadReader.MaxRawBodyBytes))
            .Accepts<byte[]>("image/jpeg", "image/png", "image/webp").Produces<TenantSelfProfileWriter.Profile>()
            .Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status408RequestTimeout).Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status413PayloadTooLarge).Produces(StatusCodes.Status415UnsupportedMediaType)
            .Produces(StatusCodes.Status429TooManyRequests).WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/profile/me/password", ChangeMyPassword)
            .RequireAuthorization().RequireRateLimiting("tenant-self-password")
            .Produces(StatusCodes.Status204NoContent).WithTags("Tenant Workspace");
        TenantWebsiteManagement.Map(app, backendPrefix);
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/business/profile", GetBusinessProfile)
            .RequireAuthorization().Produces<TenantBusinessProfileWriter.Profile>().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/business/profile", UpdateBusinessProfile)
            .RequireAuthorization().Produces<TenantBusinessProfileWriter.Profile>().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/branch-context", GetBranchContext)
            .RequireAuthorization().Produces<TenantBranchContextReader.Context>().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/branch-context", SelectBranchContext)
            .RequireAuthorization().Produces<TenantBranchContextReader.Context>().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/branches", GetBranches)
            .RequireAuthorization()
            .Produces<List<WorkspaceBranchDto>>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/branches/paged", GetBranchPage)
            .RequireAuthorization()
            .Produces<DirectoryPage<WorkspaceBranchDto>>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/branches/{{id:guid}}", GetBranch)
            .RequireAuthorization()
            .Produces<WorkspaceBranchDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/branches/{{id:guid}}/members", GetBranchMembers)
            .RequireAuthorization().Produces<TenantBranchMemberWriter.MemberPage>().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/branches/{{id:guid}}/members/{{userId:guid}}", ChangeBranchMember)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/branches/{{id:guid}}/main-change", GetMainBranchChange)
            .RequireAuthorization().Produces<TenantMainBranchWriter.Preview>()
            .Produces(StatusCodes.Status403Forbidden).Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict).WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/branches/{{id:guid}}/main-change", ChangeMainBranch)
            .RequireAuthorization().Produces<TenantMainBranchWriter.BranchSnapshot>()
            .Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound).Produces(StatusCodes.Status409Conflict).WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/branches", CreateBranch)
            .RequireAuthorization()
            .Produces<WorkspaceBranchDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesValidationProblem()
            .WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/branches/{{id:guid}}", UpdateBranch)
            .RequireAuthorization()
            .Produces<WorkspaceBranchDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .ProducesValidationProblem()
            .WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/ui-access/me", GetCurrentUiAccess)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/navigation/me", GetTenantNavigation)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/admin-capabilities", GetAdministrationCapabilities)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/members", GetMembers)
            .RequireAuthorization().Produces<DirectoryPage<WorkspaceMemberDto>>()
            .WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/members/{{id:guid}}/profile", GetMemberProfile)
            .RequireAuthorization().Produces<TenantMemberProfileWriter.Profile>().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/members/{{id:guid}}/profile", UpdateMemberProfile)
            .RequireAuthorization().Produces<TenantMemberProfileWriter.Profile>().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/members/{{id:guid}}/state", ChangeMemberState)
            .RequireAuthorization().Produces<TenantMemberStateWriter.StateResult>().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/members/audit", GetMemberAudit)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/members", CreatePendingMember)
            .RequireAuthorization()
            .RequireRateLimiting("tenant-member-create")
            .WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/members/with-initial-password", CreateMemberWithInitialPassword)
            .RequireAuthorization()
            .RequireRateLimiting("tenant-member-create")
            .WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/members/{{id:guid}}/invitations", InvitePendingMember)
            .RequireAuthorization()
            .RequireRateLimiting("tenant-member-invite")
            .WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/members/{{id:guid}}/temporary-password", IssueTemporaryPassword)
            .RequireAuthorization()
            .RequireRateLimiting("tenant-member-invite")
            .WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/public/tenant-login/resolve", ResolveTenantLogin)
            .AllowAnonymous()
            .RequireRateLimiting("tenant-first-login")
            .WithTags("Tenant Login");
        app.MapPost($"/{backendPrefix.Trim('/')}/public/tenant-first-login/start", StartFirstLogin)
            .AllowAnonymous()
            .RequireRateLimiting("tenant-first-login")
            .WithTags("First Login");
        app.MapPost($"/{backendPrefix.Trim('/')}/public/tenant-first-login/complete", CompleteFirstLogin)
            .AllowAnonymous()
            .RequireRateLimiting("tenant-first-login")
            .WithTags("First Login");
        app.MapPost($"/{backendPrefix.Trim('/')}/public/tenant-invitations/activate", ActivateInvitedMember)
            .AllowAnonymous()
            .RequireRateLimiting("tenant-invite-activate")
            .WithTags("Tenant Activation");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/members/{{id:guid}}/effective-permissions", GetMemberEffectivePermissions)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/members/{{id:guid}}/roles", GetMemberRoles)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/members/{{id:guid}}/roles", ReplaceMemberRoles)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/roles", GetRoles)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/roles", CreateRole)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/roles/{{id:guid}}", UpdateRole)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPatch($"/{backendPrefix.Trim('/')}/tenant/workspace/roles/{{id:guid}}/state", ChangeRoleState)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/roles/{{id:guid}}/audit", GetRoleAudit)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/roles/{{id:guid}}/permissions", GetRolePermissions)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/roles/{{id:guid}}/permissions", ReplaceRolePermissions)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/groups", GetGroups)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPost($"/{backendPrefix.Trim('/')}/tenant/workspace/groups", CreateGroup)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/groups/{{id:guid}}", UpdateGroup)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPatch($"/{backendPrefix.Trim('/')}/tenant/workspace/groups/{{id:guid}}/state", ChangeGroupState)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/groups/{{id:guid}}/members", GetGroupMembers)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/groups/{{id:guid}}/members/{{userId:guid}}", ChangeGroupMember)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/groups/{{id:guid}}/audit", GetGroupAudit)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapGet($"/{backendPrefix.Trim('/')}/tenant/workspace/groups/{{id:guid}}/roles", GetGroupRoles)
            .RequireAuthorization().WithTags("Tenant Workspace");
        app.MapPut($"/{backendPrefix.Trim('/')}/tenant/workspace/groups/{{id:guid}}/roles/{{roleId:guid}}", ChangeGroupRole)
            .RequireAuthorization().WithTags("Tenant Workspace");
    }

    /// <summary>
    /// FR-17C-1 tenant-local shadow entitlement status. This is read-only
    /// visibility, never permission enforcement or commercial activation.
    /// </summary>
    public static async Task<IResult> GetMyPlanOrders(
        ITenantContext current, IdentityDbContext db, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanReadOrdersAsync(current, db, ct)) return DeniedAfterAuthentication();
        var tenantId = current.ActiveTenantId!.Value;
        return Results.Ok(await new TenantPlanCheckoutService(db)
            .ListForTenantAsync(tenantId, ct));
    }

    public static async Task<IResult> GetMyPlanOrderHistory(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        int? pageNumber, int? pageSize, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanReadOrdersAsync(current, db, ct)) return DeniedAfterAuthentication();
        var page = pageNumber ?? 1;
        var size = pageSize ?? 10;
        if (!TenantPlanCheckoutService.ValidHistoryPage(page, size))
            return Results.BadRequest(new { code = "invalid_history_page" });
        return Results.Ok(await new TenantPlanCheckoutService(db)
            .ListHistoryAsync(current.ActiveTenantId!.Value, page, size, ct));
    }

    public static async Task<IResult> CreateMyPlanOrder(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        TenantPlanCheckoutService.CreateOrder request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanCreateOrderAsync(current, db, ct)) return DeniedAfterAuthentication();
        try
        {
            var result = await new TenantPlanCheckoutService(db)
                .CreatePendingAsync(current.ActiveTenantId!.Value, request, DateTime.UtcNow, ct);
            return result.Ok ? Results.Ok(result) : Results.Conflict(result);
        }
        catch (DbUpdateException)
        {
            return Results.Conflict(new { code = "order_concurrent_retry" });
        }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01")
        {
            return Results.Conflict(new { code = "order_concurrent_retry" });
        }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        {
            return Results.Conflict(new { code = "order_concurrent_retry" });
        }
    }

    public sealed record RedeemPaymentCodeRequest(string? Code)
    {
        public override string ToString() => "RedeemPaymentCodeRequest { Code = [REDACTED] }";
    }

    public static async Task<IResult> RedeemMyPlanOrderPaymentCode(
        ITenantContext current, IdentityDbContext db, HttpContext http, TrustedTenantWriteScope writes,
        Guid orderId, RedeemPaymentCodeRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanCreateOrderAsync(current, db, ct)) return DeniedAfterAuthentication();
        var result = await new TenantPlanCheckoutService(db)
            .RedeemPaymentCodeAsync(current, writes, orderId, request?.Code, DateTime.UtcNow, ct);
        if (result.Code == "payment_code_forbidden") return DeniedAfterAuthentication();
        return result.Ok ? Results.Ok(result) : Results.Conflict(result);
    }

    public static async Task<IResult> CancelMyPlanOrder(
        ITenantContext current, IdentityDbContext db, HttpContext http, Guid orderId, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanCancelOrderAsync(current, db, ct)) return DeniedAfterAuthentication();
        var result = await new TenantPlanCheckoutService(db)
            .CancelPendingAsync(current, orderId, DateTime.UtcNow, ct);
        if (result.Code == "order_cancel_forbidden") return DeniedAfterAuthentication();
        return result.Ok ? Results.Ok(result) : Results.Conflict(result);
    }

    internal static async Task<bool> CanCancelOrderAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct) =>
        await CanReadOrdersAsync(current, db, ct) &&
        await TenantWorkspacePermissionEvaluator.CanManageRegisteredOwnerActionAsync(
            current, db, TenantWorkspacePermissionCatalog.SubscriptionCancel,
            "tenant.workspace.subscription.cancel", ct, TenantWorkspacePermissionCatalog.SubscriptionRead);

    internal static async Task<bool> CanReadOrdersAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct)
    {
        if (!await CanCheckoutAsync(current, db, ct)) return false;
        var registered = await db.Permissions.AsNoTracking().CountAsync(p =>
            p.Code == TenantWorkspacePermissionCatalog.SubscriptionRead && p.IsActive &&
            p.Resource != null && p.Resource.IsActive && p.Resource.Code == TenantPermissionCatalogSync.ResourceCode &&
            p.Resource.Module != null && p.Resource.Module.IsActive &&
            p.Resource.Module.Code == TenantPermissionCatalogSync.ModuleCode &&
            db.PermissionUiResources.Count(l => l.PermissionId == p.Id) == 1 &&
            db.PermissionUiResources.Any(l => l.PermissionId == p.Id && l.UiResource != null &&
                l.UiResource.IsActive && l.UiResource.ResourceId == p.ResourceId &&
                l.UiResource.Key == "tenant.workspace.subscription" &&
                l.UiResource.Type == UiResourceType.PAGE && l.UiResource.Description == "/dashboard/subscription"), ct);
        return registered == 1 && await TenantWorkspacePermissionEvaluator.AllowsAsync(
            current, db, TenantWorkspacePermissionCatalog.SubscriptionRead, ct);
    }

    internal static async Task<bool> CanCreateOrderAsync(ITenantContext current, IdentityDbContext db, CancellationToken ct) =>
        await CanReadOrdersAsync(current, db, ct) &&
        await TenantWorkspacePermissionEvaluator.CanManageRegisteredOwnerActionAsync(
            current, db, TenantWorkspacePermissionCatalog.SubscriptionOrder,
            "tenant.workspace.subscription.order", ct, TenantWorkspacePermissionCatalog.SubscriptionRead);

    private static async Task<bool> CanCheckoutAsync(
        ITenantContext current, IdentityDbContext db, CancellationToken ct)
    {
        if (current.IsSystemContext || current.UserId is not Guid userId ||
            current.ActiveTenantId is not Guid tenantId || current.HomeTenantId != tenantId ||
            !current.WritableTenantIds.Contains(tenantId) ||
            !current.ReadableTenantIds.Contains(tenantId))
            return false;

        return await db.Tenants.AsNoTracking()
                .AnyAsync(t => t.Id == tenantId && t.IsActive, ct) &&
            await db.Users.AsNoTracking().AnyAsync(u =>
                u.Id == userId && u.TenantId == tenantId &&
                u.UserType == UserType.Tenant && u.IsActive, ct) &&
            await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct);
    }

    /// <summary>
    /// FR-17D-2B: Tenant OWNER only, no TenantId query parameter, no writes,
    /// and never an authorization substitute for business commands.
    /// </summary>
    public static async Task<IResult> GetCurrentSubscriptionUsage(
        ITenantContext current,
        IdentityDbContext db,
        HttpContext http,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanReadOrdersAsync(current, db, ct))
            return DeniedAfterAuthentication();

        var projection = await new TenantUsageProjectionReader(db, current)
            .ReadCurrentAsync(DateTime.UtcNow, ct);
        return Results.Ok(projection);
    }

    public static async Task<IResult> GetSubscriptionShadow(
        ITenantContext current,
        IdentityDbContext db,
        HttpContext http,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanReadOrdersAsync(current, db, ct))
            return DeniedAfterAuthentication();

        var snapshot = await new TenantCommercialEntitlementReader(db, current)
            .ReadCurrentAsync(DateTime.UtcNow, ct: ct);
        if (snapshot.PlanVersionId is Guid versionId)
        {
            var title = await db.CatalogPlanVersions.AsNoTracking()
                .Where(v => v.Id == versionId && (v.Status == "Published" || v.Status == "Retired") &&
                    v.PublishedAtUtc != null)
                .Select(v => v.DisplayTitle)
                .SingleOrDefaultAsync(ct);
            snapshot = snapshot with { PlanTitle = string.IsNullOrWhiteSpace(title) ? null : title };
        }
        // Only this owner-only endpoint exposes the original onboarding choice.
        // Never expose the stored promo code, grant access or create a new order here.
        if (snapshot.Status == "NotSubscribed" && current.ActiveTenantId is Guid tenantId)
        {
            var intent = await db.BusinessProfiles.AsNoTracking()
                .Where(x => x.TenantId == tenantId)
                .Select(x => new { x.RequestedPlanKey, x.RequestedBillingCycle })
                .SingleOrDefaultAsync(ct);
            if (intent is not null && !string.IsNullOrWhiteSpace(intent.RequestedPlanKey) &&
                intent.RequestedBillingCycle is "monthly" or "yearly")
                snapshot = snapshot with { RequestedPlanKey = intent.RequestedPlanKey,
                    RequestedBillingCycle = intent.RequestedBillingCycle };
        }
        return Results.Ok(snapshot);
    }

    public static async Task<IResult> Get(
        ITenantContext current,
        IdentityDbContext db,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (current.IsSystemContext || current.ActiveTenantId is not Guid tenantId ||
            !current.ReadableTenantIds.Contains(tenantId))
            return DeniedAfterAuthentication();

        var tenant = await db.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId && t.IsActive)
            .Select(t => new { t.Id, t.Name, t.Slug })
            .SingleOrDefaultAsync(cancellationToken);
        if (tenant is null) return Results.NotFound();

        var profile = await db.BusinessProfiles.AsNoTracking()
            .Where(p => p.TenantId == tenantId)
            .Select(p => new {
                p.DisplayName, p.ActivityType, p.City, p.Address
            })
            .SingleOrDefaultAsync(cancellationToken);
        var mainBranch = await db.Branches.AsNoTracking()
            .Where(b => b.TenantId == tenantId && b.IsMain)
            .Select(b => new { b.Id, b.Name, b.City, b.Address })
            .SingleOrDefaultAsync(cancellationToken);
        var branchesCount = await db.Branches.AsNoTracking()
            .CountAsync(b => b.TenantId == tenantId, cancellationToken);
        return Results.Ok(new {
            tenant, mainBranch, branchesCount,
            profile = profile is null ? null : new {
                profile.DisplayName, profile.ActivityType, profile.City, profile.Address,
                RequestedPlanKey = (string?)null, RequestedBillingCycle = (string?)null
            },
            // Deprecated compatibility keys. Billing is owner-only through /subscription/me.
            subscriptionStatus = (string?)null
        });
    }
    public static async Task<IResult> GetBusinessProfile(ITenantContext current, IdentityDbContext db,
        HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var profile = await TenantBusinessProfileWriter.ReadAsync(current, db, ct);
            return profile is null ? Results.NotFound() : Results.Ok(profile);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
    }

    public static async Task<IResult> UpdateBusinessProfile(ITenantContext current, IdentityDbContext db,
        HttpContext http, TenantBusinessProfileWriter.UpdateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var profile = await TenantBusinessProfileWriter.UpdateAsync(current, db, request, ct);
            return profile is null ? Results.NotFound() : Results.Ok(profile);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (BusinessProfileValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid business profile", detail: e.Message); }
        catch (BusinessProfileConflictException)
        { return Results.Problem(statusCode: 409, title: "Business profile changed; reload before saving"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Concurrent profile change"); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01")
        { return Results.Problem(statusCode: 409, title: "Concurrent profile change"); }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Concurrent profile change"); }
    }

    /// <summary>Read-only owned branch summary; no tenant ID is accepted from the client.</summary>
    public sealed record WorkspaceBranchDto(
        Guid Id, string Name, string City, string Address, string? Phone, bool IsMain)
    {
        public string? Version { get; init; }
    }

    public static async Task<IResult> GetBranches(
        ITenantContext current,
        IdentityDbContext db,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (current.IsSystemContext || current.ActiveTenantId is not Guid tenantId ||
            !current.ReadableTenantIds.Contains(tenantId))
            return DeniedAfterAuthentication();

        if (!await db.Tenants.AsNoTracking()
            .AnyAsync(t => t.Id == tenantId && t.IsActive, cancellationToken))
            return Results.NotFound();

        var branches = await db.Branches.AsNoTracking()
            .Where(b => b.TenantId == tenantId)
            .OrderByDescending(b => b.IsMain)
            .ThenBy(b => b.Name)
            .ThenBy(b => b.Id)
            .Select(b => new WorkspaceBranchDto(
                b.Id, b.Name, b.City, b.Address, b.Phone, b.IsMain))
            .ToListAsync(cancellationToken);

        return Results.Ok(branches);
    }


    // Additive bounded list contract for the workspace grid. The legacy list
    // remains available for existing clients with exactly the same scope.
    public static async Task<IResult> GetBranchPage(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        int page = 1, int pageSize = 10, string? search = null, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (current.IsSystemContext || current.ActiveTenantId is not Guid tenantId ||
            !current.ReadableTenantIds.Contains(tenantId))
            return DeniedAfterAuthentication();

        if (!await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && t.IsActive, ct))
            return Results.NotFound();

        search = search?.Trim();
        if (page < 1 || pageSize is not (10 or 25 or 50) || search?.Length > 120)
            return Results.BadRequest();

        var query = db.Branches.AsNoTracking().Where(b => b.TenantId == tenantId);
        if (!string.IsNullOrEmpty(search))
        {
            var term = search.ToUpperInvariant();
            // SQL Server and PostgreSQL translate Contains as a literal substring,
            // not a user-provided LIKE pattern. Case-fold fields in the database.
            query = query.Where(b => b.Name.ToUpper().Contains(term) ||
                b.City.ToUpper().Contains(term) || b.Address.ToUpper().Contains(term) ||
                (b.Phone != null && b.Phone.ToUpper().Contains(term)));
        }

        var count = await query.CountAsync(ct);
        var lastPage = count == 0 ? 1 : (count - 1) / pageSize + 1;
        var actualPage = Math.Min(page, lastPage);
        var rows = await query.OrderByDescending(b => b.IsMain).ThenBy(b => b.Name).ThenBy(b => b.Id)
            .Skip((actualPage - 1) * pageSize).Take(pageSize)
            .Select(b => new WorkspaceBranchDto(b.Id, b.Name, b.City, b.Address, b.Phone, b.IsMain))
            .ToListAsync(ct);
        return Results.Ok(new DirectoryPage<WorkspaceBranchDto>(rows, actualPage, actualPage < lastPage)
            { TotalCount = count });
    }

    public static async Task<IResult> GetBranch(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanManageBranchesAsync(current, db, ct)) return DeniedAfterAuthentication();
        if (id == Guid.Empty) return Results.NotFound();
        var tenantId = current.ActiveTenantId!.Value;
        var branch = await db.Branches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.Id == id && b.TenantId == tenantId, ct);
        return branch is null ? Results.NotFound() : Results.Ok(BranchDto(branch));
    }

    // Self-context; no branch-administration grant needed.
    public static async Task<IResult> GetBranchContext(ITenantContext current, IdentityDbContext db, HttpContext http,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var preference = http.Features.Get<ITenantBranchPreference>();
        var preferred = preference?.Read();
        try
        {
            var result = await TenantBranchContextReader.ReadAsync(current, db, preferred, ct);
            if (result is null) return DeniedAfterAuthentication();
            if (preferred is not null && !result.Items.Any(x => x.Id == preferred))
                preference?.Write(null);
            return Results.Ok(result);
        }
        catch (BranchContextLimitException) { return Results.Conflict(); }
    }

    public static async Task<IResult> SelectBranchContext(ITenantContext current, IdentityDbContext db, HttpContext http,
        TenantBranchContextReader.Selection request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var preference = http.Features.Get<ITenantBranchPreference>();
        // Bearer clients may read eligibility, but cannot write a browser preference.
        if (preference is null) return DeniedAfterAuthentication();
        if (request is null || request.BranchId == Guid.Empty) return Results.BadRequest();
        try
        {
            var result = await TenantBranchContextReader.ReadAsync(current, db, request.BranchId, ct);
            if (result is null || !result.Items.Any(x => x.Id == request.BranchId))
                return DeniedAfterAuthentication();
            if (result.Items.Count < 2) return Results.Conflict();
            preference.Write(request.BranchId);
            return Results.Ok(result);
        }
        catch (BranchContextLimitException) { return Results.Conflict(); }
    }

    public static async Task<IResult> GetBranchMembers(ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, int page = 1, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await TenantBranchMemberWriter.ReadAsync(current, db, id, page, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (BranchMemberValidationException) { return Results.BadRequest(); }
        catch (BranchMemberConflictException) { return Results.Conflict(); }
    }

    public static async Task<IResult> ChangeBranchMember(ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, Guid userId, TenantBranchMemberWriter.ChangeRequest request,
        TrustedTenantWriteScope trustedWrites, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var version = await TenantBranchMemberWriter.ChangeAsync(current, db, id, userId, request, trustedWrites, ct);
            return version is null ? Results.NotFound() : Results.Ok(new { version });
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (BranchMemberValidationException) { return Results.BadRequest(); }
        catch (BranchMemberConflictException) { return Results.Conflict(); }
        catch (DbUpdateException) { return Results.Conflict(); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01") { return Results.Conflict(); }
        catch (SqlException e) when (e.Number is 1205 or 3960) { return Results.Conflict(); }
    }

    public static async Task<IResult> GetMainBranchChange(ITenantContext current, IdentityDbContext db,
        HttpContext http, Guid id, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var preview = await TenantMainBranchWriter.ReadAsync(current, db, id, ct);
            return preview is null ? Results.NotFound() : Results.Ok(preview);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (MainBranchConflictException) { return Results.Conflict(new { code = "main_branch_conflict" }); }
    }

    public static async Task<IResult> ChangeMainBranch(ITenantContext current, IdentityDbContext db,
        HttpContext http, Guid id, TenantMainBranchWriter.ChangeRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await TenantMainBranchWriter.ChangeAsync(current, db, id, request, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (MainBranchValidationException) { return Results.BadRequest(); }
        catch (MainBranchConflictException) { return Results.Conflict(new { code = "main_branch_conflict" }); }
        catch (DbUpdateException) { return Results.Conflict(new { code = "main_branch_conflict" }); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01")
        { return Results.Conflict(new { code = "main_branch_conflict" }); }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        { return Results.Conflict(new { code = "main_branch_conflict" }); }
    }

    // FR-10A: Limited branch writes. Tenant/actor identity is resolved
    // server-side and the explicit writable scope is required on every mutation.
    // Main designation is only changed by the dedicated owner action; deletion
    // and branch/member reassignment are not supported here.
    public sealed record BranchWriteRequest(string? Name, string? City, string? Address, string? Phone,
        string? ExpectedVersion = null);

    private static async Task<bool> CanManageBranchesAsync(
        ITenantContext current, IdentityDbContext db, CancellationToken ct)
        => current.ActiveTenantId is Guid active &&
           current.WritableTenantIds.Contains(active) &&
           await TenantWorkspacePermissionEvaluator.AllowsAsync(
               current, db, TenantWorkspacePermissionCatalog.BranchesManage, ct);

    private static Dictionary<string, string[]> ValidateBranch(BranchWriteRequest? request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request is null)
        {
            errors["branch"] = ["اطلاعات شعبه الزامی است."];
            return errors;
        }
        void Required(string field, string? value, int limit)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > limit)
                errors[field] = [$"مقدار الزامی است و حداکثر {limit} کاراکتر دارد."];
        }
        Required("name", request.Name, 120);
        Required("city", request.City, 80);
        Required("address", request.Address, 400);
        if (request.Phone?.Trim().Length > 20)
            errors["phone"] = ["شماره تماس حداکثر ۲۰ کاراکتر دارد."];
        return errors;
    }

    private static WorkspaceBranchDto BranchDto(Branch branch) =>
        new(branch.Id, branch.Name, branch.City, branch.Address, branch.Phone, branch.IsMain)
        {
            Version = branch.RowVersion is { Length: 8 } ? Convert.ToBase64String(branch.RowVersion) : null
        };

    private static void ApplyBranchFields(Branch branch, BranchWriteRequest request)
    {
        branch.Name = request.Name!.Trim();
        branch.City = request.City!.Trim();
        branch.Address = request.Address!.Trim();
        branch.Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim();
    }

    public static async Task<IResult> CreateBranch(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        BranchWriteRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanManageBranchesAsync(current, db, ct)) return DeniedAfterAuthentication();
        var errors = ValidateBranch(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        // Never accept TenantId/IsMain from a client body. The existing Main
        // branch is always preserved; this action creates a non-main branch.
        var branch = new Branch
        {
            TenantId = current.ActiveTenantId!.Value,
            IsMain = false
        };
        ApplyBranchFields(branch, request);
        db.Branches.Add(branch);
        await db.SaveChangesAsync(ct);
        return Results.Ok(BranchDto(branch));
    }

    public static async Task<IResult> UpdateBranch(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, BranchWriteRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await CanManageBranchesAsync(current, db, ct)) return DeniedAfterAuthentication();
        if (id == Guid.Empty) return Results.NotFound();

        // The exact active tenant is a predicate, not merely an EF query filter.
        var tenantId = current.ActiveTenantId!.Value;
        var branch = await db.Branches
            .SingleOrDefaultAsync(b => b.Id == id && b.TenantId == tenantId, ct);
        if (branch is null) return Results.NotFound();

        var errors = ValidateBranch(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var expected = new byte[8];
        var version = request.ExpectedVersion;
        if (version is not { Length: 12 } ||
            !Convert.TryFromBase64String(version, expected, out var written) || written != 8 ||
            Convert.ToBase64String(expected) != version)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["expectedVersion"] = ["نسخه معتبر شعبه الزامی است."]
            });

        if (branch.RowVersion is not { Length: 8 } || !branch.RowVersion.SequenceEqual(expected))
            return Results.Conflict(new { code = "branch_version_conflict" });

        ApplyBranchFields(branch, request);
        // Even a no-op edit must perform the concurrency check at the database.
        // TenantId and IsMain never change; EF checks the original RowVersion.
        db.Entry(branch).Property(b => b.Name).IsModified = true;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(branch).State = EntityState.Detached;
            return Results.Conflict(new { code = "branch_version_conflict" });
        }
        return Results.Ok(BranchDto(branch));
    }

    // FR-11A: Permission decisions are live, scoped and individually evaluated.
    // The evaluated actor ID and tenant are never client-selected.
    public sealed record UiAccessItem(string Key, string Kind, string Route, bool Allowed);

    /// <summary>
    /// FR-14C-1: server-authorized dynamic navigation, matching the same
    /// current authenticated Tenant / live PAGE grants used by workspace APIs.
    /// Does not accept RoleId, TenantId or branch from query/body.
    /// </summary>
    public static async Task<IResult> GetTenantNavigation(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        var navigation = await TenantWorkspaceNavigationService.GetAsync(
            current, db, http.User, ct);
        return navigation is null ? DeniedAfterAuthentication() : Results.Ok(navigation);
    }

    public static async Task<IResult> GetCurrentUiAccess(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (current.IsSystemContext || current.ActiveTenantId is not Guid tenantId ||
            current.HomeTenantId != tenantId || !current.ReadableTenantIds.Contains(tenantId))
            return DeniedAfterAuthentication();
        if (!await db.Tenants.AsNoTracking().AnyAsync(
                t => t.Id == tenantId && t.IsActive, ct))
            return Results.NotFound();

        var entries = new List<UiAccessItem>();
        foreach (var definition in TenantWorkspacePermissionCatalog.Definitions)
        {
            var allowed = await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, definition.Key, ct);
            // Writable scope is a separate mandatory bound for write actions.
            if (definition.Key is TenantWorkspacePermissionCatalog.BranchesManage
                or TenantWorkspacePermissionCatalog.RolesAssignPermissions
                or TenantWorkspacePermissionCatalog.GroupsCreate
                or TenantWorkspacePermissionCatalog.GroupsUpdate
                or TenantWorkspacePermissionCatalog.GroupsChangeState
                or TenantWorkspacePermissionCatalog.GroupsAssignMembers
                or TenantWorkspacePermissionCatalog.GroupsAssignRoles
                or TenantWorkspacePermissionCatalog.RolesCreate
                or TenantWorkspacePermissionCatalog.RolesUpdate
                or TenantWorkspacePermissionCatalog.RolesChangeState
                or TenantWorkspacePermissionCatalog.MembersAssignRoles
                or TenantWorkspacePermissionCatalog.MembersCreate
                or TenantWorkspacePermissionCatalog.MembersInvite
                or TenantWorkspacePermissionCatalog.MembersIssueTempPassword)
                allowed = allowed && current.WritableTenantIds.Contains(tenantId);
            // IAM writes also require a live local Owner, independent of
            // delegated read/group permissions.
            if (definition.Key is TenantWorkspacePermissionCatalog.RolesAssignPermissions
                or TenantWorkspacePermissionCatalog.GroupsCreate
                or TenantWorkspacePermissionCatalog.GroupsUpdate
                or TenantWorkspacePermissionCatalog.GroupsChangeState
                or TenantWorkspacePermissionCatalog.GroupsAssignMembers
                or TenantWorkspacePermissionCatalog.GroupsAssignRoles
                or TenantWorkspacePermissionCatalog.RolesCreate
                or TenantWorkspacePermissionCatalog.RolesUpdate
                or TenantWorkspacePermissionCatalog.RolesChangeState
                or TenantWorkspacePermissionCatalog.MembersAssignRoles
                or TenantWorkspacePermissionCatalog.MembersCreate
                or TenantWorkspacePermissionCatalog.MembersInvite
                or TenantWorkspacePermissionCatalog.MembersIssueTempPassword)
                allowed = allowed && await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(
                    current, db, ct);
            // New name-maintenance ACTION must reflect the complete live writer gate.
            if (definition.Key == TenantWorkspacePermissionCatalog.MembersUpdate)
                allowed = allowed && await TenantMemberProfileWriter.CanUpdateAsync(current, db, ct);
            if (definition.Key == TenantWorkspacePermissionCatalog.MembersChangeState)
                allowed = allowed && await TenantMemberStateWriter.CanWriteAsync(current, db, ct);
            if (definition.Key == TenantWorkspacePermissionCatalog.WebsiteManage)
                allowed = allowed && await TenantWebsiteManagement.CanWriteAsync(current, db, ct);
            if (definition.Key == TenantWorkspacePermissionCatalog.BusinessUpdate)
                allowed = allowed && await TenantBusinessProfileWriter.CanWriteAsync(current, db, ct);
            if (definition.Key == TenantWorkspacePermissionCatalog.BranchesChangeMain)
                allowed = allowed && await TenantMainBranchWriter.CanWriteAsync(current, db, ct);
            if (definition.Key == TenantWorkspacePermissionCatalog.BranchesAssignMembers)
                allowed = allowed && await TenantBranchMemberWriter.CanWriteAsync(current, db, ct);
            if (definition.Key == TenantWorkspacePermissionCatalog.SubscriptionRead)
                allowed = allowed && await CanReadOrdersAsync(current, db, ct);
            if (definition.Key == TenantWorkspacePermissionCatalog.SubscriptionOrder)
                allowed = allowed && await CanCreateOrderAsync(current, db, ct);
            if (definition.Key == TenantWorkspacePermissionCatalog.SubscriptionCancel)
                allowed = allowed && await CanCancelOrderAsync(current, db, ct);
            entries.Add(new UiAccessItem(
                definition.Key, definition.Kind, definition.Route, allowed));
        }
        return Results.Ok(new { entries });
    }

    public static async Task<IResult> GetAdministrationCapabilities(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (current.IsSystemContext || current.ActiveTenantId is not Guid tenantId ||
            !current.ReadableTenantIds.Contains(tenantId))
            return DeniedAfterAuthentication();
        if (!await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && t.IsActive, ct))
            return Results.NotFound();
        var members = await TenantWorkspacePermissionEvaluator.AllowsAsync(
            current, db, TenantWorkspacePermissionCatalog.MembersRead, ct);
        var roles = await TenantWorkspacePermissionEvaluator.AllowsAsync(
            current, db, TenantWorkspacePermissionCatalog.RolesRead, ct);
        var groups = await TenantWorkspacePermissionEvaluator.AllowsAsync(
            current, db, TenantWorkspacePermissionCatalog.GroupsRead, ct);
        return Results.Ok(new
        {
            canViewAdministration = members || roles || groups,
            canViewMembers = members,
            canViewMemberAudit = members &&
                await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct),
            canViewMemberEffectivePermissions =
                await TenantMemberEffectivePermissionReader.CanReadAsync(current, db, ct),
            canViewRoles = roles,
            canViewRoleAudit = roles && members && groups && TenantSecuritySql.Supports(db) &&
                await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct),
            canAssignRolePermissions = await TenantRolePermissionGrantWriter.CanManageAsync(current, db, ct),
            canViewGroups = groups,
            canViewGroupAudit = groups && members && roles &&
                await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct),
            canCreateGroups = await TenantGroupLifecycleWriter.CanWriteAsync(
                current, db, TenantWorkspacePermissionCatalog.GroupsCreate, ct),
            canUpdateGroups = await TenantGroupLifecycleWriter.CanWriteAsync(
                current, db, TenantWorkspacePermissionCatalog.GroupsUpdate, ct),
            canChangeGroupState = await TenantGroupLifecycleWriter.CanWriteAsync(
                current, db, TenantWorkspacePermissionCatalog.GroupsChangeState, ct),
            canAssignGroupMembers = await TenantGroupMemberAssignmentWriter.CanManageAsync(
                current, db, ct),
            canAssignGroupRoles = await TenantGroupRoleAssignmentWriter.CanManageAsync(
                current, db, ct),
            canManageBranches = await CanManageBranchesAsync(current, db, ct),
            canCreateRoles = await TenantRoleLifecycleWriter.CanWriteAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesCreate, ct),
            canUpdateRoles = await TenantRoleLifecycleWriter.CanWriteAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesUpdate, ct),
            canChangeRoleState = await TenantRoleLifecycleWriter.CanWriteAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesChangeState, ct),
            canAssignMemberRoles = await TenantMemberRoleAssignmentWriter.CanManageAsync(
                current, db, ct),
            canChangeMemberState = await TenantMemberStateWriter.CanWriteAsync(current, db, ct),
            canUpdateMembers = await TenantMemberProfileWriter.CanUpdateAsync(current, db, ct),
            canCreateMembers = await TenantPendingMemberWriter.CanCreateAsync(current, db, ct),
            canInviteMembers = await TenantMemberInvitationWriter.CanInviteAsync(current, db, ct),
            canIssueTemporaryPassword = configuration.GetValue<bool>(
                "Identity:TenantFirstLogin:Enabled") &&
                await TenantFirstLoginWriter.CanIssueAsync(current, db, ct)
        });
    }

    public sealed record DirectoryPage<T>(IReadOnlyList<T> Items, int Page, bool HasNext)
    {
        // Only returned by endpoints that explicitly calculate an exact count.
        [global::System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalCount { get; init; }
    }
    public sealed record WorkspaceMemberDto(
        Guid Id, string UserName, string? Email, string? FirstName, string? LastName, bool IsActive)
    {
        public bool CanUpdate { get; init; }
        public string LifecycleStatus { get; init; } = "inactive_unknown";
        public bool CanChangeState { get; init; }
        public byte[]? StateVersion { get; init; }
    }
    public sealed record WorkspaceRoleDto(
        Guid Id, string Name, string? Description, bool IsActive, bool IsOwner, string Version)
    {
        [global::System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? CanModify { get; init; }
    }
    public sealed record WorkspaceGroupDto(
        Guid Id, string Name, string? Description, bool IsActive, string Version = "")
    {
        [global::System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? CanModify { get; init; }
    }
    private const int DirectoryPageSize = 20;

    public static async Task<IResult> GetMembers(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        int page = 1, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.MembersRead, ct))
            return DeniedAfterAuthentication();
        if (page < 1 || page > 1000) return Results.BadRequest();

        var tenantId = current.ActiveTenantId!.Value;
        var query = db.Users.AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.UserType == UserType.Tenant);
        var canUpdate = await TenantMemberProfileWriter.CanUpdateAsync(current, db, ct);
        var canChangeState = await TenantMemberStateWriter.CanWriteAsync(current, db, ct);
        var eligible = TenantMemberProfileWriter.Eligible(db, tenantId, current.UserId!.Value);
        var totalCount = await query.CountAsync(ct);
        var rows = await query.OrderBy(u => u.UserName).ThenBy(u => u.Id)
            .Skip((page - 1) * DirectoryPageSize)
            .Take(DirectoryPageSize + 1)
            .Select(u => new WorkspaceMemberDto(
                u.Id, u.UserName, u.Email, u.FirstName, u.LastName, u.IsActive)
                {
                    CanUpdate = canUpdate && eligible.Any(e => e.Id == u.Id),
                    StateVersion = canChangeState && eligible.Any(e => e.Id == u.Id) &&
                        !string.IsNullOrWhiteSpace(u.PasswordHash) && !string.IsNullOrWhiteSpace(u.SecurityStamp)
                        ? u.RowVersion : null
                })
            .ToListAsync(ct);
        var slice = rows.Take(DirectoryPageSize).ToArray();
        var inactive = await TenantMemberLifecycleSql.ReadInactiveStatesAsync(db, tenantId,
            slice.Where(row => !row.IsActive).Select(row => row.Id).ToArray(), ct);
        var classified = slice.Select(row =>
        {
            var state = row.IsActive ? "active" : inactive[row.Id];
            var canChange = row.StateVersion is { Length: 8 } &&
                (row.IsActive || state == TenantMemberLifecycleSql.PreviouslyActivated);
            return row with { LifecycleStatus = state, CanChangeState = canChange,
                StateVersion = canChange ? row.StateVersion : null };
        }).ToArray();
        return Results.Ok(new DirectoryPage<WorkspaceMemberDto>(
            classified, page, rows.Count > DirectoryPageSize)
            { TotalCount = totalCount });
    }


    public static async Task<IResult> ChangeMemberState(ITenantContext current, IdentityDbContext db,
        HttpContext http, Guid id, TenantMemberStateWriter.StateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await TenantMemberStateWriter.ChangeAsync(current, db, id, request, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantMemberProfileValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid member state request", detail: e.Message); }
        catch (TenantMemberProfileConflictException)
        { return Results.Problem(statusCode: 409, title: "Member changed; reload before saving"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Concurrent member change"); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01")
        { return Results.Problem(statusCode: 409, title: "Concurrent member change"); }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Concurrent member change"); }
    }

    public static async Task<IResult> GetMyProfile(ITenantContext current, IdentityDbContext db,
        HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var profile = await TenantSelfProfileWriter.ReadAsync(current, db, ct);
        return profile is null ? DeniedAfterAuthentication() : Results.Ok(profile);
    }

    // Intrinsic self-service like profile/me, not a separately grantable tenant
    // administration action. The existing cookie bridge validates CSRF/origin
    // before resolving trusted Identity scope; explicit bearer remains unchanged.
    public static async Task<IResult> GetMyAvatar(ITenantContext current, IdentityDbContext db,
        [FromServices] IUserAvatarMediaReader media, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var binding = await TenantSelfProfileWriter.ReadAvatarBindingAsync(current, db, ct);
        if (binding is null) return DeniedAfterAuthentication();
        if (binding.MediaId is not Guid id || id == Guid.Empty) return Results.NotFound();
        var thumbnail = await media.OpenThumbnailAsync(id, binding.Profile.Id, binding.Profile.TenantId, ct);
        if (thumbnail is null) return Results.NotFound();
        return Results.File(thumbnail.Content, thumbnail.ContentType, enableRangeProcessing: false);
    }

    public static async Task<IResult> ReplaceMyAvatar(ITenantContext current, IdentityDbContext db,
        [FromServices] IUserAvatarMediaWriter media, [FromServices] IUserAvatarUploadAdmission admission,
        HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            // Live scope and optimistic precondition before accepting untrusted bytes.
            var before = await TenantSelfProfileWriter.ReadAvatarBindingAsync(current, db, ct);
            if (before is null || !before.Profile.CanEdit) return DeniedAfterAuthentication();
            var version = TenantAvatarUploadReader.ReadVersion(http.Request);
            if (version is null) return Results.BadRequest(new { code = "invalid_avatar_version" });
            if (version != before.Profile.Version)
                return Results.Conflict(new { code = "avatar_profile_changed" });

            using var permit = admission.TryAcquire();
            if (permit.Status == AvatarUploadAdmissionStatus.Limited)
                return Results.Json(new { code = "avatar_rate_limited" }, statusCode: 429);
            if (permit.Status != AvatarUploadAdmissionStatus.Granted || permit.Lease is null)
                return DeniedAfterAuthentication();

            var upload = await TenantAvatarUploadReader.ReadAsync(http.Request,
                Math.Min(admission.MaxInputBytes, TenantAvatarUploadReader.MaxRawBodyBytes), ct);
            if (upload.StatusCode != StatusCodes.Status200OK)
                return Results.StatusCode(upload.StatusCode);
            if (upload.Bytes is null || upload.ExpectedVersion != version)
                return Results.BadRequest(new { code = "invalid_avatar" });

            if (current.IsFilterDisabled || current.UserId != before.Profile.Id || current.ActiveTenantId != before.Profile.TenantId)
                return DeniedAfterAuthentication();

            // Existing writer rechecks live scope/version after the read and
            // after media preparation. Never accept a client media ID.
            var result = await TenantSelfProfileWriter.ReplaceAvatarAsync(current, db, media,
                upload.Bytes, upload.ContentType, version, ct);
            return result is null ? DeniedAfterAuthentication() : Results.Ok(result.Profile);
        }
        catch (ForbiddenAccessException) { return DeniedAfterAuthentication(); }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (UserAvatarMediaRejectedException)
        { return Results.BadRequest(new { code = "invalid_avatar" }); }
        catch (UserAvatarStorageCapacityException)
        { return Results.Conflict(new { code = "avatar_capacity" }); }
        catch (UserAvatarStorageContentionException)
        { return Results.Json(new { code = "avatar_storage_busy" }, statusCode: 429); }
        catch (TenantMemberProfileValidationException)
        { return Results.BadRequest(new { code = "invalid_avatar_version" }); }
        catch (TenantMemberProfileConflictException)
        { return Results.Conflict(new { code = "avatar_profile_changed" }); }
        catch (DbUpdateException)
        { return Results.Conflict(new { code = "avatar_profile_changed" }); }
        catch (Exception ex) when (TenantFirstLoginWriter.IsSerializationAbort(ex))
        { return Results.Conflict(new { code = "avatar_profile_changed" }); }
    }

    public static async Task<IResult> ChangeMyPassword(ITenantContext current, IdentityDbContext db,
        IPasswordHasher<User> hasher, HttpContext http, TenantSelfProfileWriter.ChangePasswordRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        try
        {
            var result = await TenantSelfProfileWriter.ChangePasswordAsync(current, db, hasher, request, ct);
            return result switch
            {
                TenantSelfProfileWriter.PasswordChangeStatus.Changed => Results.NoContent(),
                TenantSelfProfileWriter.PasswordChangeStatus.Invalid => Results.BadRequest(new { code = "invalid_password_change" }),
                _ => DeniedAfterAuthentication()
            };
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (Exception ex) when (TenantFirstLoginWriter.IsSerializationAbort(ex))
        { return Results.Conflict(new { code = "concurrent_password_change" }); }
    }

    public static async Task<IResult> UpdateMyProfile(ITenantContext current, IdentityDbContext db,
        HttpContext http, TenantSelfProfileWriter.UpdateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var profile = await TenantSelfProfileWriter.UpdateAsync(current, db, request, ct);
            return profile is null ? DeniedAfterAuthentication() : Results.Ok(profile);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantMemberProfileValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid personal profile", detail: e.Message); }
        catch (TenantMemberProfileConflictException)
        { return Results.Problem(statusCode: 409, title: "Profile changed; reload before saving"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Concurrent profile change"); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01")
        { return Results.Problem(statusCode: 409, title: "Concurrent profile change"); }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Concurrent profile change"); }
    }

    public static async Task<IResult> GetMemberProfile(ITenantContext current, IdentityDbContext db,
        HttpContext http, Guid id, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var profile = await TenantMemberProfileWriter.ReadAsync(current, db, id, ct);
            return profile is null ? Results.NotFound() : Results.Ok(profile);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
    }

    public static async Task<IResult> UpdateMemberProfile(ITenantContext current, IdentityDbContext db,
        HttpContext http, Guid id, TenantMemberProfileWriter.UpdateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var profile = await TenantMemberProfileWriter.UpdateAsync(current, db, id, request, ct);
            return profile is null ? Results.NotFound() : Results.Ok(profile);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantMemberProfileValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid member profile", detail: e.Message); }
        catch (TenantMemberProfileConflictException)
        { return Results.Problem(statusCode: 409, title: "Member changed; reload before saving"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Concurrent member change"); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01")
        { return Results.Problem(statusCode: 409, title: "Concurrent member change"); }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Concurrent member change"); }
    }

    /// <summary>
    /// Explain live Tenant PAGE/ACTION permission decisions for a specific
    /// member, including direct overrides and active role/group paths.
    /// This report does not itself authorize privileged endpoint operations.
    /// </summary>
    public static async Task<IResult> GetMemberEffectivePermissions(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (id == Guid.Empty) return Results.BadRequest();
        if (!await TenantMemberEffectivePermissionReader.CanReadAsync(current, db, ct))
            return DeniedAfterAuthentication();
        var report = await TenantMemberEffectivePermissionReader.ReadAsync(
            current, db, id, ct);
        return report is null ? Results.NotFound() : Results.Ok(report);
    }

    /// <summary>
    /// Read-only, Owner-only member security audit. A normal member with
    /// MEMBERS.READ still cannot read staff lifecycle/role-change history.
    /// The SQL reader further restricts all rows and joins to the live tenant.
    /// </summary>
    public static async Task<IResult> GetMemberAudit(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        int page = 1, Guid? memberId = null, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (page is < 1 or > 1000 || memberId == Guid.Empty)
            return Results.BadRequest();
        if (current.ActiveTenantId is not Guid tenantId ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.MembersRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct))
            return DeniedAfterAuthentication();
        if (!TenantSecuritySql.Supports(db))
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        var audit = await TenantMemberAuditReader.ReadAsync(
            db, tenantId, page, memberId, ct);
        return Results.Ok(audit);
    }

    // FR-13B-1: only create a disabled, non-login local member with a
    // random undisclosed password and append-only SQL audit. Invitation and
    // activation are separate reviewed operations, NOT simulated here.
    public static async Task<IResult> CreatePendingMember(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        IPasswordHasher<User> hasher, TenantPendingMemberWriter.CreateRequest request,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await TenantPendingMemberWriter.CreateAsync(
                current, db, hasher, request, ct));
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantMemberCreateValidationException e)
        {
            return Results.Problem(statusCode: 400,
                title: "Invalid Tenant member", detail: e.Message);
        }
        catch (TenantMemberCreateConflictException e)
        {
            return Results.Problem(statusCode: 409,
                title: "Tenant member already exists", detail: e.Message);
        }
        catch (DbUpdateException)
        {
            return Results.Problem(statusCode: 409, title: "Tenant member conflict");
        }
        catch (PostgresException e) when (e.SqlState is "23505" or "40001" or "40P01")
        {
            return Results.Problem(statusCode: 409, title: "Concurrent Tenant member creation");
        }
        catch (SqlException e) when (e.Number is 2601 or 2627 or 1205 or 3960)
        {
            return Results.Problem(statusCode: 409,
                title: "Concurrent Tenant member creation");
        }
    }

    // FR-13B-3B: optional atomic creation + initial credential. Both explicit
    // Tenant Actions are rechecked inside the SQL transaction. The one-time
    // password is returned ONLY in this no-store, authenticated HTTPS response.
    public static async Task<IResult> CreateMemberWithInitialPassword(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        IConfiguration configuration, IPasswordHasher<User> hasher,
        TenantPendingMemberWriter.CreateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (!configuration.GetValue<bool>("Identity:TenantFirstLogin:Enabled"))
            return Results.NotFound();
        if (!http.Request.IsHttps)
            return Results.Problem(statusCode: 400, title: "HTTPS required");
        try
        {
            return Results.Ok(await TenantPendingMemberWriter.CreateWithInitialPasswordAsync(
                current, db, hasher, request, ct));
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantMemberCreateValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid Tenant member", detail: e.Message); }
        catch (TenantMemberCreateConflictException e)
        { return Results.Problem(statusCode: 409, title: "Tenant member already exists", detail: e.Message); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Tenant member conflict"); }
        catch (PostgresException e) when (e.SqlState is "23505" or "40001" or "40P01")
        { return Results.Problem(statusCode: 409, title: "Concurrent Tenant member creation"); }
        catch (SqlException e) when (e.Number is 2601 or 2627 or 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Concurrent Tenant member creation"); }
        catch (Exception e) when (TenantFirstLoginWriter.IsSerializationAbort(e))
        { return Results.Problem(statusCode: 409, title: "Concurrent Tenant member creation"); }
    }

    // FR-13B-2: SMTP relay acceptance is not proof of inbox delivery.
    // No token enters an Owner API response. Missing relay -> fail closed 503.
    public static async Task<IResult> InvitePendingMember(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        ITenantInvitationSender sender, Guid id, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var receipt = await TenantMemberInvitationWriter.InviteAsync(
                current, db, sender, id, ct);
            return Results.Ok(receipt);
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantInvitationTargetException) { return Results.NotFound(); }
        catch (TenantInvitationDeliveryException)
        { return Results.Problem(statusCode: 503, title: "Invitation delivery unavailable"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Tenant invitation conflict"); }
        catch (PostgresException e) when (e.SqlState is "23505" or "40001" or "40P01")
        { return Results.Problem(statusCode: 409, title: "Tenant invitation conflict"); }
        catch (SqlException e) when (e.Number is 1205 or 2601 or 2627 or 3960)
        { return Results.Problem(statusCode: 409, title: "Tenant invitation conflict"); }
    }

    // Token possession is the ONLY activation authority, and the request uses
    // no cookies or authenticated principal. Enforce real HTTPS except explicit
    // Development loopback (disposable local test server).
    public static async Task<IResult> ActivateInvitedMember(
        HttpContext http, IHostEnvironment environment, IdentityDbContext db,
        IPasswordHasher<User> hasher,
        TenantMemberInvitationWriter.ActivateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps &&
            !(environment.IsDevelopment() &&
              http.Connection.RemoteIpAddress is { } remote &&
              IPAddress.IsLoopback(remote)))
            return Results.Problem(statusCode: 400, title: "HTTPS required");
        try
        {
            await TenantMemberInvitationWriter.ActivateAsync(db, hasher, request, ct);
            return Results.Ok(new { activated = true });
        }
        catch (TenantInvitationValidationException)
        { return Results.Problem(statusCode: 400, title: "Invalid or expired invitation"); }
        catch (DbUpdateConcurrencyException)
        { return Results.Problem(statusCode: 400, title: "Invalid or expired invitation"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Account activation unavailable"); }
        catch (PostgresException e) when (e.SqlState is "40001" or "40P01")
        { return Results.Problem(statusCode: 400, title: "Invalid or expired invitation"); }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        { return Results.Problem(statusCode: 400, title: "Invalid or expired invitation"); }
    }

    // A separate feature toggle, explicit registered ACTION and live Owner
    // permission protect the only endpoint that reveals the temporary secret.
    public static async Task<IResult> IssueTemporaryPassword(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        IConfiguration configuration, IPasswordHasher<User> hasher,
        Guid id, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (!configuration.GetValue<bool>("Identity:TenantFirstLogin:Enabled"))
            return Results.NotFound();
        if (!http.Request.IsHttps) return Results.Problem(
            statusCode: 400, title: "HTTPS required");
        try
        {
            var result = await TenantFirstLoginWriter.IssueAsync(current, db, hasher, id, ct);
            // Exactly one response; no database, log or further GET can reveal it.
            return Results.Ok(result);
        }
        catch (FirstLoginDeniedException) { return DeniedAfterAuthentication(); }
        catch (FirstLoginTargetException) { return Results.NotFound(); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Temporary credential conflict"); }
        catch (PostgresException e) when (e.SqlState is "23505" or "40001" or "40P01")
        { return Results.Problem(statusCode: 409, title: "Temporary credential conflict"); }
        catch (SqlException e) when (e.Number is 1205 or 2601 or 2627 or 3960)
        { return Results.Problem(statusCode: 409, title: "Temporary credential conflict"); }
        catch (Exception e) when (TenantFirstLoginWriter.IsSerializationAbort(e))
        { return Results.Problem(statusCode: 409, title: "Temporary credential conflict"); }
    }

    // Clients must use HTTPS on the exact tenant host. A valid first-login
    // challenge is deliberately NOT an app token/JWT or authenticated session.
    private static bool FirstLoginTransportAllowed(
        HttpContext http, IConfiguration configuration, IHostEnvironment environment,
        string? slug)
    {
        if (!configuration.GetValue<bool>("Identity:TenantFirstLogin:Enabled") ||
            string.IsNullOrWhiteSpace(slug) ||
            !global::System.Text.RegularExpressions.Regex.IsMatch(slug,
                @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z") ||
            !http.Request.IsHttps)
            return false;
        var baseDomain = configuration["Tenant:WorkspaceBaseDomain"]?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(baseDomain)) return false;
        var expectedHost = slug + "." + baseDomain;
        return string.Equals(http.Request.Host.Host, expectedHost,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Opt-in companion to the EXISTING Tenant login form. Not an OAuth
    /// endpoint and never signs in an inactive user. A verified temporary
    /// password yields only a short-lived change-only challenge. Unknown
    /// and ordinary credentials get the same continue_login response.
    /// The normal login/captcha handler still owns normal authentication.
    /// </summary>
    public static async Task<IResult> ResolveTenantLogin(
        HttpContext http, IConfiguration configuration, IHostEnvironment environment,
        IdentityDbContext db, IPasswordHasher<User> hasher,
        TenantFirstLoginWriter.StartRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (!configuration.GetValue<bool>("Identity:TenantFirstLogin:Enabled"))
            return Results.NotFound();
        if (!FirstLoginTransportAllowed(http, configuration, environment, request.TenantSlug))
            return Results.Problem(statusCode: 400, title: "Secure tenant host required");
        return Results.Ok(await TenantFirstLoginWriter.ResolveForLoginAsync(
            db, hasher, request, ct));
    }

    public static async Task<IResult> StartFirstLogin(
        HttpContext http, IConfiguration configuration, IHostEnvironment environment,
        IdentityDbContext db, IPasswordHasher<User> hasher,
        TenantFirstLoginWriter.StartRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (!configuration.GetValue<bool>("Identity:TenantFirstLogin:Enabled"))
            return Results.NotFound();
        if (!FirstLoginTransportAllowed(http, configuration, environment, request.TenantSlug))
            return Results.Problem(statusCode: 400, title: "Secure tenant host required");
        try
        {
            return Results.Ok(await TenantFirstLoginWriter.StartAsync(db, hasher, request, ct));
        }
        catch (FirstLoginValidationException)
        { return Results.Problem(statusCode: 401, title: "Invalid first-login credentials"); }
    }

    public static async Task<IResult> CompleteFirstLogin(
        HttpContext http, IConfiguration configuration, IHostEnvironment environment,
        IdentityDbContext db, IPasswordHasher<User> hasher,
        TenantFirstLoginWriter.CompleteRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (!configuration.GetValue<bool>("Identity:TenantFirstLogin:Enabled"))
            return Results.NotFound();
        if (!FirstLoginTransportAllowed(http, configuration, environment, request.TenantSlug))
            return Results.Problem(statusCode: 400, title: "Secure tenant host required");
        try
        {
            await TenantFirstLoginWriter.CompleteAsync(db, hasher, request, ct);
            return Results.Ok(new { passwordChanged = true, requiresRelogin = true });
        }
        catch (FirstLoginValidationException)
        { return Results.Problem(statusCode: 400, title: "Invalid or expired password-change challenge"); }
        catch (DbUpdateConcurrencyException)
        { return Results.Problem(statusCode: 400, title: "Invalid or expired password-change challenge"); }
    }

    // FR-12D: direct UserRole matrix for one active tenant; never an
    // effective-permission or cross-tenant membership read.
    public static async Task<IResult> GetMemberRoles(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.MembersRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesRead, ct))
            return DeniedAfterAuthentication();
        var matrix = await TenantMemberRoleAssignmentWriter.ReadAsync(
            current, db, id, ct);
        return matrix is null ? Results.NotFound() : Results.Ok(matrix);
    }

    public static async Task<IResult> ReplaceMemberRoles(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, TenantMemberRoleAssignmentWriter.ReplaceRequest request,
        TrustedTenantWriteScope trustedWrites, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var version = await TenantMemberRoleAssignmentWriter.ReplaceAsync(
                current, db, id, request, ct, trustedWrites);
            return Results.Ok(new { version });
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantMemberRoleValidationException e)
        {
            return Results.Problem(statusCode: 400,
                title: "Invalid Tenant member role request", detail: e.Message);
        }
        catch (TenantMemberRoleConflictException e)
        {
            return Results.Problem(statusCode: 409,
                title: "Tenant member roles changed", detail: e.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Problem(statusCode: 409,
                title: "Tenant member role version conflict");
        }
        catch (DbUpdateException)
        {
            return Results.Problem(statusCode: 409,
                title: "Tenant member role write conflict");
        }
        catch (SqlException e) when (e.Number is 1205 or 2601 or 2627 or 3960)
        {
            return Results.Problem(statusCode: 409,
                title: "Concurrent Tenant member role assignment");
        }
    }

    public static async Task<IResult> GetRoles(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        int page = 1, CancellationToken ct = default, Guid? roleId = null)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesRead, ct))
            return DeniedAfterAuthentication();
        if (page < 1 || page > 1000 || roleId == Guid.Empty) return Results.BadRequest();

        var tenantId = current.ActiveTenantId!.Value;
        var query = db.Roles.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.Scope != RoleScope.System);
        if (roleId is Guid requestedId)
            query = query.Where(r => r.Id == requestedId);
        var totalCount = await query.CountAsync(ct);
        var rows = await query.OrderBy(r => r.Name).ThenBy(r => r.Id)
            .Skip((page - 1) * DirectoryPageSize)
            .Take(DirectoryPageSize + 1)
            .Select(r => new { r.Id, r.Name, r.Description, r.IsActive,
                r.NormalizedName, r.RowVersion })
            .ToListAsync(ct);
        var items = rows.Take(DirectoryPageSize)
                .Select(r => new WorkspaceRoleDto(r.Id, r.Name, r.Description, r.IsActive,
                    r.NormalizedName == "OWNER", r.RowVersion is { Length: > 0 }
                        ? Convert.ToBase64String(r.RowVersion) : ""))
                .ToArray();
        // Detail lookup uses the same scoped PAGE and bounded directory contract.
        // Eligibility is advisory; the writer revalidates it transactionally.
        if (roleId.HasValue && items.Length == 1)
        {
            var canWrite = await TenantRoleLifecycleWriter.CanWriteAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesUpdate, ct) ||
                await TenantRoleLifecycleWriter.CanWriteAsync(
                    current, db, TenantWorkspacePermissionCatalog.RolesChangeState, ct);
            items[0] = items[0] with { CanModify = canWrite &&
                await TenantRoleLifecycleWriter.CanModifyRoleAsync(current, db, items[0].Id, ct) };
        }
        return Results.Ok(new DirectoryPage<WorkspaceRoleDto>(
            items, page, rows.Count > DirectoryPageSize) { TotalCount = totalCount });
    }



    // FR-12C: write only role metadata/state, not assignments, from the live
    // Tenant Owner and matching explicit action grant; audit atomically.
    public static async Task<IResult> CreateRole(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        TenantRoleLifecycleWriter.CreateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await TenantRoleLifecycleWriter.CreateAsync(current, db, request, ct));
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantRoleLifecycleValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid Tenant role", detail: e.Message); }
        catch (TenantRoleLifecycleConflictException e)
        { return Results.Problem(statusCode: 409, title: "Tenant role already exists", detail: e.Message); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Tenant role changed during write"); }
        catch (SqlException e) when (e.Number is 2601 or 2627 or 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Tenant role conflict"); }
    }

    public static async Task<IResult> UpdateRole(
        ITenantContext current, IdentityDbContext db, HttpContext http, Guid id,
        TenantRoleLifecycleWriter.UpdateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await TenantRoleLifecycleWriter.UpdateAsync(current, db, id, request, ct));
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantRoleLifecycleValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid Tenant role", detail: e.Message); }
        catch (TenantRoleLifecycleConflictException e)
        { return Results.Problem(statusCode: 409, title: "Tenant role version conflict", detail: e.Message); }
        catch (DbUpdateConcurrencyException)
        { return Results.Problem(statusCode: 409, title: "Tenant role version conflict"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Tenant role changed during write"); }
        catch (SqlException e) when (e.Number is 2601 or 2627 or 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Tenant role conflict"); }
    }

    public static async Task<IResult> ChangeRoleState(
        ITenantContext current, IdentityDbContext db, HttpContext http, Guid id,
        TenantRoleLifecycleWriter.ChangeStateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await TenantRoleLifecycleWriter.ChangeStateAsync(current, db, id, request, ct));
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantRoleLifecycleValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid Tenant role", detail: e.Message); }
        catch (TenantRoleLifecycleConflictException e)
        { return Results.Problem(statusCode: 409, title: "Tenant role version conflict", detail: e.Message); }
        catch (DbUpdateConcurrencyException)
        { return Results.Problem(statusCode: 409, title: "Tenant role version conflict"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Tenant role changed during write"); }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Tenant role concurrent change"); }
    }

    // FR-12A: A read-only, local-role direct-grant matrix. These booleans are
    // not a claim that the requesting user has a given effective permission.
    public sealed record TenantRolePermissionItem(
        string Code, string Name, string Kind, string Route, bool Registered, bool Granted);
    public sealed record TenantRolePermissionMatrix(
        Guid RoleId, string RoleName, IReadOnlyList<TenantRolePermissionItem> Permissions,
        string Version, bool CanEdit);

    public static async Task<IResult> GetRolePermissions(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesRead, ct))
            return DeniedAfterAuthentication();
        if (id == Guid.Empty) return Results.NotFound();
        var tenantId = current.ActiveTenantId!.Value;
        var role = await db.Roles.AsNoTracking()
            .Where(x => x.Id == id && x.TenantId == tenantId &&
                        x.Scope != RoleScope.System)
            .Select(x => new { x.Id, x.Name, x.RowVersion, x.IsActive, x.Scope, x.NormalizedName })
            .SingleOrDefaultAsync(ct);
        if (role is null) return Results.NotFound();

        var codes = TenantWorkspacePermissionCatalog.Definitions.Select(x => x.Key).ToArray();
        var stored = await db.Permissions.AsNoTracking()
            .Where(x => codes.Contains(x.Code))
            .Select(x => new { x.Id, x.Code, x.IsActive })
            .ToListAsync(ct);
        var links = await db.RolePermissions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RoleId == id)
            .Select(x => x.PermissionId)
            .ToListAsync(ct);
        var assigned = links.ToHashSet();
        var items = TenantWorkspacePermissionCatalog.Definitions.Select(def =>
        {
            var candidates = stored.Where(x => x.Code == def.Key).ToList();
            var p = candidates.Count == 1 && candidates[0].IsActive ? candidates[0] : null;
            return new TenantRolePermissionItem(
                def.Key, def.Name, def.Kind, def.Route, p is not null,
                p is not null && assigned.Contains(p.Id));
        }).ToArray();
        var eligible = items.All(x => x.Registered);
        var editable = eligible && await TenantRolePermissionGrantWriter.CanEditAsync(
            current, db, id, ct) && await TenantRolePermissionGrantWriter.IsRegistryReadyAsync(db, ct);
        return Results.Ok(new TenantRolePermissionMatrix(
            role.Id, role.Name, items,
            role.RowVersion is { Length: > 0 } ? Convert.ToBase64String(role.RowVersion) : "",
            editable));
    }


    // FR-12B: only explicit, reviewed Tenant PAGE/ACTION codes are writable.
    // The client supplies neither actor nor TenantId. Every mutation runs
    // behind server-side Owner, scoped SQL CAS and append-only audit.
    public static async Task<IResult> ReplaceRolePermissions(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, TenantRolePermissionGrantWriter.ReplaceRequest request,
        TrustedTenantWriteScope trustedWrites, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var version = await TenantRolePermissionGrantWriter.ReplaceAsync(
                current, db, id, request, ct, trustedWrites);
            return Results.Ok(new { version });
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantRoleGrantMissingException) { return Results.NotFound(); }
        catch (TenantRoleGrantValidationException error)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid Tenant role permission request", detail: error.Message);
        }
        catch (TenantRoleGrantConflictException error)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Tenant role permissions changed", detail: error.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Tenant grant conflict; reload role permissions");
        }
        catch (DbUpdateException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Tenant grant state changed during save");
        }
        catch (SqlException error) when (error.Number is 1205 or 2601 or 2627 or 3960)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Concurrent Tenant grant change; reload and retry");
        }
    }

    // Group metadata/state ONLY. Privileged UserGroup/GroupRole links remain
    // fail-closed in TenantSaveChangesInterceptor until separately audited.
    public static async Task<IResult> CreateGroup(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        TenantGroupLifecycleWriter.CreateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try { return Results.Ok(await TenantGroupLifecycleWriter.CreateAsync(current, db, request, ct)); }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantGroupLifecycleValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid Tenant Group", detail: e.Message); }
        catch (TenantGroupLifecycleConflictException e)
        { return Results.Problem(statusCode: 409, title: "Tenant Group already exists", detail: e.Message); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Tenant Group create conflict"); }
        catch (SqlException e) when (e.Number is 2601 or 2627 or 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Tenant Group SQL conflict"); }
    }

    public static async Task<IResult> UpdateGroup(
        ITenantContext current, IdentityDbContext db, HttpContext http, Guid id,
        TenantGroupLifecycleWriter.UpdateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try { return Results.Ok(await TenantGroupLifecycleWriter.UpdateAsync(current, db, id, request, ct)); }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantGroupLifecycleValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid Tenant Group", detail: e.Message); }
        catch (TenantGroupLifecycleConflictException e)
        { return Results.Problem(statusCode: 409, title: "Tenant Group version conflict", detail: e.Message); }
        catch (DbUpdateConcurrencyException)
        { return Results.Problem(statusCode: 409, title: "Tenant Group concurrency conflict"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Tenant Group write conflict"); }
        catch (SqlException e) when (e.Number is 2601 or 2627 or 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Tenant Group SQL conflict"); }
    }

    public static async Task<IResult> ChangeGroupState(
        ITenantContext current, IdentityDbContext db, HttpContext http, Guid id,
        TenantGroupLifecycleWriter.ChangeStateRequest request, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try { return Results.Ok(await TenantGroupLifecycleWriter.ChangeStateAsync(current, db, id, request, ct)); }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantGroupLifecycleValidationException e)
        { return Results.Problem(statusCode: 400, title: "Invalid Tenant Group", detail: e.Message); }
        catch (TenantGroupLifecycleConflictException e)
        { return Results.Problem(statusCode: 409, title: "Tenant Group version conflict", detail: e.Message); }
        catch (DbUpdateConcurrencyException)
        { return Results.Problem(statusCode: 409, title: "Tenant Group concurrency conflict"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Tenant Group state conflict"); }
        catch (SqlException e) when (e.Number is 1205 or 3960)
        { return Results.Problem(statusCode: 409, title: "Tenant Group SQL conflict"); }
    }

    /// <summary>
    /// Local Owner-only, read-only history and historical relationship triage.
    /// Requires all three relevant live PAGE grants, not simply Group write.
    /// </summary>
    public static async Task<IResult> GetGroupAudit(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, int page = 1, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (id == Guid.Empty || page is < 1 or > 1000) return Results.BadRequest();
        if (current.IsSystemContext || current.ActiveTenantId is not Guid tenantId ||
            current.HomeTenantId != tenantId ||
            !current.ReadableTenantIds.Contains(tenantId) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.GroupsRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.MembersRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct))
            return DeniedAfterAuthentication();
        if (!TenantSecuritySql.Supports(db))
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        var group = await db.Groups.AsNoTracking()
            .Where(g => g.TenantId == tenantId && g.Id == id)
            .Select(g => new { g.Id, g.Name })
            .SingleOrDefaultAsync(ct);
        if (group is null) return Results.NotFound();
        return Results.Ok(await TenantGroupSecurityAuditReader.ReadAsync(
            db, tenantId, group.Id, group.Name, page, ct));
    }

    /// <summary>Owner-only role history, including member and group grant events.</summary>
    public static async Task<IResult> GetRoleAudit(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, int page = 1, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (id == Guid.Empty || page is < 1 or > 1000) return Results.BadRequest();
        if (current.IsSystemContext || current.ActiveTenantId is not Guid tenantId ||
            current.HomeTenantId != tenantId || !current.ReadableTenantIds.Contains(tenantId) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(current, db, TenantWorkspacePermissionCatalog.RolesRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(current, db, TenantWorkspacePermissionCatalog.MembersRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(current, db, TenantWorkspacePermissionCatalog.GroupsRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.IsLocalOwnerAsync(current, db, ct))
            return DeniedAfterAuthentication();
        if (!TenantSecuritySql.Supports(db))
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        var role = await db.Roles.AsNoTracking()
            .Where(r => r.Id == id && r.TenantId == tenantId &&
                r.Scope == RoleScope.Tenant && r.NormalizedName != "OWNER")
            .Select(r => new { r.Id, r.Name }).SingleOrDefaultAsync(ct);
        if (role is null) return Results.NotFound();
        return Results.Ok(await TenantRoleSecurityAuditReader.ReadAsync(
            db, tenantId, role.Id, role.Name, page, ct));
    }

    /// <summary>Only Tenant Groups + Roles PAGE permissions expose the role matrix.</summary>
    public static async Task<IResult> GetGroupRoles(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, int page = 1, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (page is < 1 or > 1000) return Results.BadRequest();
        if (!await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.GroupsRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.RolesRead, ct))
            return DeniedAfterAuthentication();
        var matrix = await TenantGroupRoleAssignmentWriter.ReadAsync(
            current, db, id, page, ct);
        return matrix is null ? Results.NotFound() : Results.Ok(matrix);
    }

    public static async Task<IResult> ChangeGroupRole(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, Guid roleId, TenantGroupRoleAssignmentWriter.ChangeRequest request,
        TrustedTenantWriteScope trustedWrites, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var version = await TenantGroupRoleAssignmentWriter.ChangeAsync(
                current, db, id, roleId, request, trustedWrites, ct);
            return Results.Ok(new { version });
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantGroupRoleValidationException error)
        { return Results.Problem(statusCode: 400,
            title: "Invalid Group role request", detail: error.Message); }
        catch (TenantGroupRoleConflictException error)
        { return Results.Problem(statusCode: 409,
            title: "Group role conflict", detail: error.Message); }
        catch (DbUpdateConcurrencyException)
        { return Results.Problem(statusCode: 409, title: "Group role concurrent edit"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Group role storage conflict"); }
        catch (SqlException error) when (error.Number is 1205 or 2601 or 2627 or 3960)
        { return Results.Problem(statusCode: 409,
            title: "Group role concurrent SQL operation"); }
    }

    public static async Task<IResult> GetGroupMembers(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, int page = 1, CancellationToken ct = default)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (page is < 1 or > 1000) return Results.BadRequest();
        if (!await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.GroupsRead, ct) ||
            !await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.MembersRead, ct))
            return DeniedAfterAuthentication();
        var matrix = await TenantGroupMemberAssignmentWriter.ReadAsync(
            current, db, id, page, ct);
        return matrix is null ? Results.NotFound() : Results.Ok(matrix);
    }

    public static async Task<IResult> ChangeGroupMember(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        Guid id, Guid userId, TenantGroupMemberAssignmentWriter.ChangeRequest request,
        TrustedTenantWriteScope trustedWrites, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var version = await TenantGroupMemberAssignmentWriter.ChangeAsync(
                current, db, id, userId, request, trustedWrites, ct);
            return Results.Ok(new { version });
        }
        catch (UnauthorizedAccessException) { return DeniedAfterAuthentication(); }
        catch (TenantGroupMemberValidationException error)
        { return Results.Problem(statusCode: 400,
            title: "Invalid Group member request", detail: error.Message); }
        catch (TenantGroupMemberConflictException error)
        { return Results.Problem(statusCode: 409,
            title: "Group membership conflict", detail: error.Message); }
        catch (DbUpdateConcurrencyException)
        { return Results.Problem(statusCode: 409, title: "Group membership concurrent edit"); }
        catch (DbUpdateException)
        { return Results.Problem(statusCode: 409, title: "Group membership storage conflict"); }
        catch (SqlException error) when (error.Number is 1205 or 2601 or 2627 or 3960)
        { return Results.Problem(statusCode: 409,
            title: "Group membership concurrent SQL operation"); }
    }

    public static async Task<IResult> GetGroups(
        ITenantContext current, IdentityDbContext db, HttpContext http,
        int page = 1, CancellationToken ct = default, Guid? groupId = null)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await TenantWorkspacePermissionEvaluator.AllowsAsync(
                current, db, TenantWorkspacePermissionCatalog.GroupsRead, ct))
            return DeniedAfterAuthentication();
        if (page < 1 || page > 1000 || groupId == Guid.Empty) return Results.BadRequest();

        var tenantId = current.ActiveTenantId!.Value;
        var query = db.Groups.AsNoTracking().Where(g => g.TenantId == tenantId);
        if (groupId is Guid requestedId)
            query = query.Where(g => g.Id == requestedId);
        var totalCount = await query.CountAsync(ct);
        var rows = await query.OrderBy(g => g.Name).ThenBy(g => g.Id)
            .Skip((page - 1) * DirectoryPageSize)
            .Take(DirectoryPageSize + 1)
            .Select(g => new { g.Id, g.Name, g.Description, g.IsActive, g.RowVersion })
            .ToListAsync(ct);
        var items = rows.Take(DirectoryPageSize)
            .Select(g => new WorkspaceGroupDto(g.Id, g.Name, g.Description,
                g.IsActive, g.RowVersion is { Length: > 0 }
                    ? Convert.ToBase64String(g.RowVersion) : ""))
            .ToArray();
        // Detail eligibility is advisory; every write revalidates the live actor and target.
        if (groupId.HasValue && items.Length == 1)
        {
            var canWrite = await TenantGroupLifecycleWriter.CanWriteAsync(
                current, db, TenantWorkspacePermissionCatalog.GroupsUpdate, ct) ||
                await TenantGroupLifecycleWriter.CanWriteAsync(
                    current, db, TenantWorkspacePermissionCatalog.GroupsChangeState, ct);
            items[0] = items[0] with { CanModify = canWrite && !string.IsNullOrEmpty(items[0].Version) };
        }
        return Results.Ok(new DirectoryPage<WorkspaceGroupDto>(
            items, page, rows.Count > DirectoryPageSize) { TotalCount = totalCount });
    }
}
