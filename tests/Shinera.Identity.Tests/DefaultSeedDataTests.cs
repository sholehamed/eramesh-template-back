using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Web.Endpoints;
using Modules.System.Identity.Web.Util;
using Xunit;
using Web.Shared.Util;

namespace Shinera.Identity.Tests;

/// <summary>
/// Guards against returning to the abandoned, non-executable DefaultSeedData
/// lists or changing historical Master Tenant IDs during a seed refactor.
/// </summary>
public sealed class DefaultSeedDataTests
{
    [Fact]
    public void Master_storage_id_and_slug_stay_stable_but_EF_entities_are_fresh()
    {
        var first = DefaultSeedData.MasterTenant;
        var second = DefaultSeedData.CreateMasterTenant();
        Assert.Equal(DefaultSeedData.MasterTenantId, first.Id);
        Assert.Equal(first.Id, second.Id);
        Assert.NotSame(first, second);
        Assert.Equal("shinera", first.Slug);
        Assert.True(first.IsActive);

        // Do NOT reuse a tracked/mutated static Tenant object in a second
        // migration, seed run or isolated DbContext fixture.
        first.Name = "changed in a different DbContext";
        Assert.Equal("Master Tenant", DefaultSeedData.MasterTenant.Name);
    }

    [Fact]
    public void Missing_development_domain_does_not_bind_master_to_localhost()
    {
        var product = new ProductConfiguration("eramesh", "EraMesh", "localhost", null, null, null);
        var tenant = DefaultSeedData.CreateMasterTenant(product, false);
        Assert.Equal(DefaultSeedData.MasterTenantId, tenant.Id);
        Assert.Equal("eramesh", tenant.Slug);
        Assert.Null(tenant.Domain);
        Assert.Null(DefaultSeedData.CreateMasterTenant(product, true).Domain);
    }

    [Fact]
    public void Development_admin_blueprint_is_fresh_and_cannot_be_tenant_user()
    {
        var a = DefaultSeedData.CreateDevelopmentAdmin();
        var b = DefaultSeedData.CreateDevelopmentAdmin();
        Assert.NotSame(a, b);
        Assert.Equal(UserType.System, a.UserType);
        Assert.Null(a.TenantId);
        Assert.Equal("admin", a.UserName);
        Assert.Equal("admin@master.ir", a.Email);
        Assert.Equal(DefaultSeedData.SuperAdminRoleName, "superadmin");
    }

    [Fact]
    public void Actual_System_and_Tenant_access_are_declared_in_reviewed_catalogs()
    {
        Assert.Contains(FeatureRegistryDefinitions.Features,
            x => x.Route == "/system/dashboard" &&
                 x.ReadPermission == "DASHBOARD.READ");
        Assert.Contains(FeatureRegistryDefinitions.Features,
            x => x.Route == "/system/menu-management" &&
                 x.ReadPermission == "MENU-MANAGEMENT.READ");
        Assert.Contains(FeatureRegistryDefinitions.Features,
            x => x.Route == "/system/feature-registry" &&
                 x.ReadPermission == "FEATURE-REGISTRY.READ");

        Assert.Equal(26, TenantWorkspacePermissionCatalog.Definitions.Count);
        var website = Assert.Single(TenantWorkspacePermissionCatalog.Definitions,
            x => x.Key == TenantWorkspacePermissionCatalog.WebsiteManage);
        Assert.Equal("ACTION", website.Kind);
        Assert.Equal("/dashboard/business", website.Route);
        Assert.Equal("tenant.workspace.website.manage", website.UiKey);
        var cancel = Assert.Single(TenantWorkspacePermissionCatalog.Definitions,
            x => x.Key == "TENANT.SUBSCRIPTION.CANCEL");
        Assert.Equal("ACTION", cancel.Kind);
        Assert.Equal("/dashboard/subscription", cancel.Route);
        Assert.Equal("tenant.workspace.subscription.cancel", cancel.UiKey);
        Assert.Contains(TenantWorkspacePermissionCatalog.Definitions, x => x.Key == TenantWorkspacePermissionCatalog.BranchesAssignMembers);
        var mainChange = Assert.Single(TenantWorkspacePermissionCatalog.Definitions,
            x => x.Key == TenantWorkspacePermissionCatalog.BranchesChangeMain);
        Assert.Equal("ACTION", mainChange.Kind);
        Assert.Equal("/dashboard/branches", mainChange.Route);
        var update = Assert.Single(TenantWorkspacePermissionCatalog.Definitions,
            x => x.Key == "TENANT.MEMBERS.UPDATE");
        Assert.Equal("ACTION", update.Kind);
        Assert.Equal("/dashboard/members", update.Route);
        Assert.Equal("tenant.workspace.members.update", update.UiKey);
        var routes = TenantWorkspaceNavigationService.RoutePermissions;
        Assert.Equal(7, routes.Count);
        Assert.Equal(TenantWorkspacePermissionCatalog.MembersRead,
            routes["/dashboard/members"]);
        Assert.Equal(TenantWorkspacePermissionCatalog.RolesRead,
            routes["/dashboard/roles"]);
        Assert.Equal(TenantWorkspacePermissionCatalog.GroupsRead,
            routes["/dashboard/groups"]);
        Assert.Equal(TenantWorkspacePermissionCatalog.SubscriptionRead, routes["/dashboard/subscription"]);
        Assert.Null(routes["/dashboard"]);
        Assert.Null(routes["/dashboard/business"]);
        Assert.Null(routes["/dashboard/branches"]);
        Assert.DoesNotContain(FeatureRegistryDefinitions.Features,
            x => x.Route.StartsWith("/system/admin/", StringComparison.Ordinal));
    }
}
