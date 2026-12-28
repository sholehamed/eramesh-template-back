using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.Identity.Web.Endpoints;
using Modules.System.Identity.Web.Util;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task System_catalog_reads_enforce_live_read_permission_including_direct_deny()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(Guid.Empty, Guid.Empty)));
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await db.Database.MigrateAsync();
            var master = DefaultSeedData.MasterTenant;
            var user = new User(null, "catalog-admin", null, "Catalog", "Admin", UserType.System)
            {
                NormalizedUserName = "CATALOG-ADMIN", PasswordHash = "synthetic-only"
            };
            var role = new Role(master.Id, "SuperAdmin", null) { Scope = RoleScope.System };
            var module = new Module("system", "System", null, 0);
            var resource = new Resource(module.Id, "plan-catalog", "Plan catalog", null, 0);
            var permission = new Permission(Guid.NewGuid(), "PLAN-CATALOG.READ", resource.Id, "Read", null);
            var plan = new CatalogPlan { Code = "catalog-test", Name = "Catalog test", IsActive = true };
            var version = new CatalogPlanVersion
                { PlanId = plan.Id, VersionNumber = 1, Status = "Draft", DisplayTitle = "Catalog test" };
            db.AddRange(master, user, role, module, resource, permission, plan, version,
                new UserRole(master.Id, user.Id, role.Id));
            await db.SaveChangesAsync();

            var actor = new TenantContext();
            actor.InitializeSystem(user.Id, true);

            async Task<IResult[]> ReadAll() =>
                [await PlanCatalog.List(actor, db, new DefaultHttpContext(), default),
                 await PlanCatalog.EligibleModules(actor, db, new DefaultHttpContext(), default),
                 await PlanCatalog.ReadDraft(actor, db, new DefaultHttpContext(), version.Id, default),
                 await PlanCatalog.Preview(actor, db, new DefaultHttpContext(), version.Id, default),
                 await PlanCatalog.ListPendingOrders(actor, db, new DefaultHttpContext(), default)];

            Assert.All(await ReadAll(), result => Assert.IsType<ForbidHttpResult>(result));
            db.RolePermissions.Add(new RolePermission(master.Id, role.Id, permission.Id));
            await db.SaveChangesAsync();
            var result = await ReadAll();
            Assert.All(result, item => Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(item).StatusCode));
            var plans = Assert.IsAssignableFrom<IReadOnlyList<SystemPlanCatalogAdminService.PlanRow>>(
                Assert.IsAssignableFrom<IValueHttpResult>(result[0]).Value);
            Assert.Equal(version.Id, Assert.Single(plans).DraftVersionId);
            var draft = Assert.IsAssignableFrom<SystemPlanCatalogAdminService.DraftDetails>(
                Assert.IsAssignableFrom<IValueHttpResult>(result[2]).Value);
            Assert.Equal(version.Id, draft.Id);
            var preview = Assert.IsAssignableFrom<SystemPlanCatalogAdminService.DraftPreview>(
                Assert.IsAssignableFrom<IValueHttpResult>(result[3]).Value);
            Assert.False(preview.CanPublish);
            Assert.Contains("no_commercial_module", preview.Issues);

            db.UserPermissions.Add(new UserPermission
                { TenantId = master.Id, UserId = user.Id, PermissionId = permission.Id, IsGranted = false });
            await db.SaveChangesAsync();
            Assert.All(await ReadAll(), denied => Assert.IsType<ForbidHttpResult>(denied));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
