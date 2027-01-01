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
            Assert.Contains("no_current_valid_price", preview.Issues);

            db.UserPermissions.Add(new UserPermission
                { TenantId = master.Id, UserId = user.Id, PermissionId = permission.Id, IsGranted = false });
            await db.SaveChangesAsync();
            Assert.All(await ReadAll(), denied => Assert.IsType<ForbidHttpResult>(denied));

            // READ alone cannot call any of the authoring endpoints.
            var createInput = new SystemPlanCatalogAdminService.NewPlan(
                "new-plan", "New plan", null, null, "New plan", null);
            var draftInput = new SystemPlanCatalogAdminService.DraftInput(
                "Updated", null, null, false, 0, [], [], [], [], draft.Fingerprint);
            var createPermission = new Permission(Guid.NewGuid(), "PLAN-CATALOG.CREATE", resource.Id, "Create", null);
            var updatePermission = new Permission(Guid.NewGuid(), "PLAN-CATALOG.UPDATE", resource.Id, "Update", null);
            var publishPermission = new Permission(Guid.NewGuid(), "PLAN-CATALOG.PUBLISH", resource.Id, "Publish", null);
            db.AddRange(createPermission, updatePermission, publishPermission);
            await db.SaveChangesAsync();

            async Task<IResult[]> WriteAll() =>
                [await PlanCatalog.Create(actor, db, new DefaultHttpContext(), createInput, default),
                 await PlanCatalog.NewRevision(actor, db, new DefaultHttpContext(), plan.Id, default),
                 await PlanCatalog.SaveDraft(actor, db, new DefaultHttpContext(), version.Id, draftInput, default),
                 await PlanCatalog.Publish(actor, db, new DefaultHttpContext(), version.Id, new(new string('a', 64)), default)];
            Assert.All(await WriteAll(), denied => Assert.IsType<ForbidHttpResult>(denied));
            db.RolePermissions.AddRange(
                new RolePermission(master.Id, role.Id, createPermission.Id),
                new RolePermission(master.Id, role.Id, updatePermission.Id),
                new RolePermission(master.Id, role.Id, publishPermission.Id));
            await db.SaveChangesAsync();
            var writes = await WriteAll();
            Assert.Equal(201, Assert.IsAssignableFrom<IStatusCodeHttpResult>(writes[0]).StatusCode);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(writes[1]).StatusCode); // existing draft
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(writes[2]).StatusCode);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await PlanCatalog.SaveDraft(actor, db, new DefaultHttpContext(), version.Id,
                    draftInput with { ExpectedFingerprint = null }, default)).StatusCode);
            var staleWrite = await PlanCatalog.SaveDraft(actor, db, new DefaultHttpContext(), version.Id,
                draftInput with { DisplayTitle = "Stale overwrite" }, default);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(staleWrite).StatusCode);
            Assert.Equal("Updated", (await db.CatalogPlanVersions.AsNoTracking().SingleAsync(x => x.Id == version.Id)).DisplayTitle);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(writes[3]).StatusCode); // missing commercial module
            db.UserPermissions.AddRange(
                new UserPermission { TenantId = master.Id, UserId = user.Id, PermissionId = createPermission.Id, IsGranted = false },
                new UserPermission { TenantId = master.Id, UserId = user.Id, PermissionId = updatePermission.Id, IsGranted = false },
                new UserPermission { TenantId = master.Id, UserId = user.Id, PermissionId = publishPermission.Id, IsGranted = false });
            await db.SaveChangesAsync();
            Assert.All(await WriteAll(), denied => Assert.IsType<ForbidHttpResult>(denied));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Admin_catalog_authoring_publish_and_revision_are_provider_neutral()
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
            var module = new Module("appointments", "Appointments", null, 0);
            db.Modules.Add(module);
            await db.SaveChangesAsync();

            var approved = new[]
            {
                new ResourceContract("appointments", "bookings",
                    ModuleProductClass.Commercial, ["APPOINTMENTS.READ"])
            };
            var admin = new SystemPlanCatalogAdminService(db, approved);
            var created = await admin.CreateAsync(new(
                "starter", "Starter", null, null, "شروع", "پلن پایه"),
                CancellationToken.None);
            Assert.True(created.Ok);
            var draftId = created.Id!.Value;
            var empty = await admin.PreviewAsync(draftId, CancellationToken.None);
            Assert.False(empty.CanPublish);
            Assert.DoesNotContain("no_commercial_module", empty.Issues);
            Assert.Contains("no_current_valid_price", empty.Issues);
            Assert.False((await admin.PublishAsync(
                draftId, empty.Fingerprint, CancellationToken.None)).Ok);

            foreach (var amount in new[] { -1m, 0m, 1.5m, 1_000_000_000_001m })
            {
                var invalid = await admin.ReplaceDraftAsync(draftId, new(
                    "انفرادی", null, null, false, 0, [],
                    [new("monthly", "IRR", amount)], [], []),
                    CancellationToken.None);
                Assert.False(invalid.Ok);
                Assert.Equal("invalid_prices", invalid.Code);
            }
            Assert.Empty(await db.CatalogPlanPriceOffers.Where(x => x.PlanVersionId == draftId).ToArrayAsync());

            // Legacy drafts may contain zero prices under the existing schema.
            var legacyOffer = new CatalogPlanPriceOffer
            {
                PlanVersionId = draftId, BillingCycle = "monthly", Currency = "IRR", Amount = 0m
            };
            db.CatalogPlanPriceOffers.Add(legacyOffer);
            await db.SaveChangesAsync();
            var invalidPreview = await admin.PreviewAsync(draftId, CancellationToken.None);
            Assert.False(invalidPreview.CanPublish);
            Assert.Contains("invalid_prices", invalidPreview.Issues);
            Assert.Contains("no_current_valid_price", invalidPreview.Issues);
            Assert.False((await admin.PublishAsync(draftId, invalidPreview.Fingerprint, CancellationToken.None)).Ok);
            db.CatalogPlanPriceOffers.Remove(legacyOffer);
            await db.SaveChangesAsync();

            var saved = await admin.ReplaceDraftAsync(draftId, new(
                "انفرادی", "مناسب شروع", "جدید", true, 1,
                ["appointments"],
                [new("monthly", "IRR", 300000m)],
                [],
                [new("Module", "appointments", "نوبت‌دهی", null, true, 0),
                 new("Benefit", null, "پشتیبانی", null, false, 1)]),
                CancellationToken.None);
            Assert.True(saved.Ok);
            var persisted = await admin.ReadDraftAsync(draftId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal("appointments", Assert.Single(persisted.Content.ModuleCodes!));
            var reviewedOffer = Assert.Single(persisted.Content.Prices!);
            Assert.Equal(300000m, reviewedOffer.Amount);
            Assert.True(reviewedOffer.IsActive);
            Assert.Null(reviewedOffer.SaleStartsAtUtc);
            Assert.Null(reviewedOffer.SaleEndsAtUtc);

            var preview = await admin.PreviewAsync(draftId, CancellationToken.None);
            Assert.True(preview.CanPublish, string.Join(",", preview.Issues));
            Assert.Equal(["appointments"], preview.EffectiveModuleCodes);
            Assert.Equal(64, preview.Fingerprint.Length);
            Assert.Equal(persisted.Fingerprint, preview.Fingerprint);

            var change = await admin.ReplaceDraftAsync(draftId, new(
                "انفرادی", "مناسب شروع", "جدید", true, 1,
                ["appointments"],
                [new("monthly", "IRR", 400000m)],
                [],
                [new("Module", "appointments", "نوبت‌دهی", null, true, 0)]),
                CancellationToken.None);
            Assert.True(change.Ok);
            var stale = await admin.PublishAsync(draftId, preview.Fingerprint, CancellationToken.None);
            Assert.False(stale.Ok);
            Assert.Equal("stale_preview", stale.Code);

            var fresh = await admin.PreviewAsync(draftId, CancellationToken.None);
            var publish = await admin.PublishAsync(draftId, fresh.Fingerprint, CancellationToken.None);
            Assert.True(publish.Ok);
            var version = await db.CatalogPlanVersions.AsNoTracking()
                .SingleAsync(x => x.Id == draftId);
            Assert.Equal("Published", version.Status);
            Assert.Equal(fresh.Fingerprint, version.ContentFingerprint);
            Assert.Null(await admin.ReadDraftAsync(draftId, CancellationToken.None));
            Assert.Equal("published_immutable", (await admin.ReplaceDraftAsync(
                draftId, new("another", null, null, false, 0, [], [], [], []),
                CancellationToken.None)).Code);
            Assert.False((await admin.PublishAsync(draftId, fresh.Fingerprint, CancellationToken.None)).Ok);

            var cards = await PublicPlans.ReadCardsAsync(db, approved, [],
                DateTime.UtcNow,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.Equal("starter", Assert.Single(cards).Code);
            Assert.Equal(400000m, Assert.Single(cards[0].Prices).Amount);

            Assert.Empty(await db.RolePermissions.IgnoreQueryFilters(["tenant"]).ToArrayAsync());
            Assert.Empty(await db.UserPermissions.IgnoreQueryFilters(["tenant"]).ToArrayAsync());
            Assert.Empty(await db.TenantModules.ToArrayAsync());
            var newDraft = await admin.CreateRevisionAsync(
                (await db.CatalogPlans.SingleAsync()).Id, CancellationToken.None);
            Assert.True(newDraft.Ok);
            var edited = await admin.ReadDraftAsync(newDraft.Id!.Value, CancellationToken.None);
            Assert.Equal(400000m, Assert.Single(edited!.Content.Prices!).Amount);
            Assert.Equal("Draft", (await db.CatalogPlanVersions.AsNoTracking()
                .SingleAsync(x => x.Id == newDraft.Id)).Status);
            // No second draft may be created while the first revision remains open.
            Assert.Equal("existing_draft", (await admin.CreateRevisionAsync(
                (await db.CatalogPlans.SingleAsync()).Id, default)).Code);
            Assert.Equal("duplicate_plan_code", (await admin.CreateAsync(
                new("starter", "Duplicate", null, null, "Duplicate", null), default)).Code);

            // The new draft can explicitly schedule or disable either offer.
            var revisionId = newDraft.Id!.Value;
            var starts = DateTime.UtcNow.Date.AddDays(2);
            var ends = starts.AddDays(2);
            var scheduled = edited!.Content with
            {
                Prices = [new("monthly", "IRR", 400000m, false, starts, ends, true),
                          new("yearly", "IRR", 4000000m, true, starts, ends, true)],
                ExpectedFingerprint = edited.Fingerprint
            };
            var badWindow = scheduled with
            {
                Prices = [new("yearly", "IRR", 4000000m, true, ends, starts, true)]
            };
            Assert.Equal("invalid_offer_window", (await admin.ReplaceDraftAsync(revisionId, badWindow, default)).Code);
            var ambiguousWindow = scheduled with
            {
                Prices = [new("yearly", "IRR", 4000000m, true,
                    DateTime.SpecifyKind(starts, DateTimeKind.Unspecified), ends, true)]
            };
            Assert.Equal("invalid_offer_window", (await admin.ReplaceDraftAsync(revisionId, ambiguousWindow, default)).Code);
            Assert.True((await admin.ReplaceDraftAsync(revisionId, scheduled, default)).Ok);
            var scheduledDraft = (await admin.ReadDraftAsync(revisionId, default))!;
            var monthly = scheduledDraft.Content.Prices!.Single(x => x.BillingCycle == "monthly");
            Assert.False(monthly.IsActive);
            Assert.Equal(starts, monthly.SaleStartsAtUtc);
            Assert.Equal(DateTimeKind.Utc, monthly.SaleStartsAtUtc!.Value.Kind);
            Assert.Equal(ends, monthly.SaleEndsAtUtc);

            // Older clients omit metadata: changing only amount preserves it.
            var amountOnly = scheduledDraft.Content with
            {
                Prices = [new("monthly", "IRR", 450000m), new("yearly", "IRR", 4000000m)],
                ExpectedFingerprint = scheduledDraft.Fingerprint
            };
            Assert.True((await admin.ReplaceDraftAsync(revisionId, amountOnly, default)).Ok);
            var retained = (await admin.ReadDraftAsync(revisionId, default))!;
            var retainedMonthly = retained.Content.Prices!.Single(x => x.BillingCycle == "monthly");
            Assert.False(retainedMonthly.IsActive);
            Assert.Equal(starts, retainedMonthly.SaleStartsAtUtc);
            Assert.Equal(ends, retainedMonthly.SaleEndsAtUtc);
            var cleared = retained.Content with
            {
                Prices = [new("monthly", "IRR", 450000m, false, null, null, true),
                          new("yearly", "IRR", 4000000m, true, starts, ends, true)],
                ExpectedFingerprint = retained.Fingerprint
            };
            Assert.True((await admin.ReplaceDraftAsync(revisionId, cleared, default)).Ok);
            var clearedDraft = (await admin.ReadDraftAsync(revisionId, default))!;
            Assert.Null(clearedDraft.Content.Prices!.Single(x => x.BillingCycle == "monthly").SaleStartsAtUtc);
            Assert.Null(clearedDraft.Content.Prices!.Single(x => x.BillingCycle == "monthly").SaleEndsAtUtc);
            var scheduledPreview = await admin.PreviewAsync(revisionId, default);
            Assert.True(scheduledPreview.CanPublish, string.Join(",", scheduledPreview.Issues));
            Assert.True((await admin.PublishAsync(revisionId, scheduledPreview.Fingerprint, default)).Ok);
            async Task<IReadOnlyList<PublicPlans.PublicPlanCard>> CardsAt(DateTime at) =>
                await PublicPlans.ReadCardsAsync(db, approved, [], at,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.Empty(await CardsAt(starts.AddSeconds(-1)));
            Assert.Equal("yearly", Assert.Single(Assert.Single(await CardsAt(starts)).Prices).BillingCycle);
            Assert.Empty(await CardsAt(ends));

            // Independent connections race for the same catalog code.
            async Task<bool> RaceCreate()
            {
                await using var rival = new IdentityDbContext(options.Options, new TenantContext());
                try
                {
                    return (await new SystemPlanCatalogAdminService(rival, approved).CreateAsync(
                        new("race-plan", "Race", null, null, "Race", null), default)).Ok;
                }
                catch (DbUpdateException) { return false; }
                catch (Npgsql.PostgresException ex) when (ex.SqlState is "23505" or "40001" or "40P01") { return false; }
                catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2601 or 2627 or 1205 or 3960) { return false; }
            }
            var concurrent = await Task.WhenAll(RaceCreate(), RaceCreate());
            Assert.Single(concurrent.Where(x => x));
            var raced = await db.CatalogPlans.AsNoTracking().SingleAsync(x => x.Code == "race-plan");
            Assert.Single(await db.CatalogPlanVersions.AsNoTracking().Where(x => x.PlanId == raced.Id).ToArrayAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Draft_capability_options_require_active_matching_commercial_source()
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
            var module = new Module("appointments", "Appointments", null, 0);
            var resource = new Resource(module.Id, "bookings", "Bookings", null, 0);
            var legitimate = new CatalogCapabilityDefinition
            {
                Code = "appointments.monthly", ModuleId = module.Id, ResourceId = resource.Id,
                Title = "Monthly", Kind = "PeriodQuota", ValueKind = "Integer", MergePolicy = "Additive"
            };
            var ghost = new CatalogCapabilityDefinition
            {
                Code = "appointments.fake", ModuleId = module.Id, ResourceId = resource.Id,
                Title = "Fake", Kind = "PeriodQuota", ValueKind = "Integer", MergePolicy = "Additive"
            };
            var wrongType = new CatalogCapabilityDefinition
            {
                Code = "appointments.feature", ModuleId = module.Id, ResourceId = resource.Id,
                Title = "Wrong type", Kind = "CountLimit", ValueKind = "Integer", MergePolicy = "Override"
            };
            db.AddRange(module, resource, legitimate, ghost, wrongType);
            await db.SaveChangesAsync();
            ResourceContract[] resources = [new("appointments", "bookings",
                ModuleProductClass.Commercial, ["APPOINTMENTS.READ"])];
            CapabilityContract[] capabilities = [
                new("appointments.monthly", "appointments", "bookings", CapabilityKind.PeriodQuota,
                    CapabilityValueKind.Integer, CapabilityMergePolicy.Additive),
                new("appointments.feature", "appointments", "bookings", CapabilityKind.Feature,
                    CapabilityValueKind.Boolean, CapabilityMergePolicy.Override)];
            var admin = new SystemPlanCatalogAdminService(db, resources, capabilities);
            var option = Assert.Single(await admin.CommercialCapabilitiesAsync(default));
            Assert.Equal(legitimate.Code, option.Code);
            Assert.Equal("Integer", option.ValueKind);
            Assert.Empty(await new SystemPlanCatalogAdminService(db).CommercialCapabilitiesAsync(default));
            var created = await admin.CreateAsync(new("cap-test", "Test", null, null, "Test", null), default);
            Assert.True(created.Ok);
            var draft = await admin.ReadDraftAsync(created.Id!.Value, default);
            Assert.Equal(legitimate.Code, Assert.Single(draft!.EligibleCapabilities!).Code);
            // Zero is a real allowance, not unlimited.
            var result = await admin.ReplaceDraftAsync(draft.Id, new("Test", null, null, false, 0,
                ["appointments"], [new("monthly", "IRR", 12000m)],
                [new(legitimate.Code, null, 0, false, null)],
                [new("Capability", legitimate.Code, "Quota", null, false, 1)],
                draft.Fingerprint), default);
            Assert.True(result.Ok);
            var saved = await admin.ReadDraftAsync(draft.Id, default);
            Assert.Equal(0L, Assert.Single(saved!.Content.Capabilities!).IntegerValue);
            resource.IsActive = false;
            await db.SaveChangesAsync();
            Assert.Empty(await admin.CommercialCapabilitiesAsync(default));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
