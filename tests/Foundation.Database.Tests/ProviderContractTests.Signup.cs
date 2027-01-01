using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.Identity.Web.Endpoints;
using Modules.System.Identity.Web.Util;
using OpenIddict.Abstractions;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    private sealed class RejectSignupBeforeCommit : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Synthetic failure after signup SaveChanges, before commit.");
    }

    [Fact]
    public async Task Public_signup_provisions_owner_main_branch_and_pending_checkout_without_paid_entitlements()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(Guid.Empty, Guid.Empty)));
        await using var setup = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await setup.Database.MigrateAsync();
            var catalog = new TenantPermissionCatalogSync(setup);
            var preview = await catalog.PreviewAsync();
            Assert.True(preview.CanApply);
            await catalog.ApplyAsync(preview.Fingerprint);

            // Fixture manifest is code-owned in this test only. Production's
            // core-only registry must still fail closed against this DB plan.
            var module = new Module("appointments", "Appointments", null, 0);
            var plan = new CatalogPlan { Code = "signup-test", Name = "Signup", IsActive = true };
            var version = new CatalogPlanVersion
            {
                PlanId = plan.Id, VersionNumber = 1, Status = "Draft", DisplayTitle = "Signup"
            };
            setup.Modules.Add(module);
            setup.CatalogPlans.Add(plan);
            setup.CatalogPlanVersions.Add(version);
            setup.CatalogPlanVersionModules.Add(new CatalogPlanVersionModule
                { PlanVersionId = version.Id, ModuleId = module.Id });
            setup.CatalogPlanPriceOffers.Add(new CatalogPlanPriceOffer
                { PlanVersionId = version.Id, BillingCycle = "monthly", Currency = "IRR", Amount = 12000m });
            await setup.SaveChangesAsync();
            version.Status = "Published";
            version.PublishedAtUtc = DateTime.UtcNow.AddMinutes(-1);
            version.ContentFingerprint = new string('a', 64);
            await setup.SaveChangesAsync();
            setup.ChangeTracker.Clear();

            ResourceContract[] fixture = [.. ModuleResourceContracts.Current(),
                new("appointments", "bookings", ModuleProductClass.Commercial, ["APPOINTMENTS.READ"])];
            var provider = new EphemeralDataProtectionProvider();
            var captcha = new CaptchaService(provider);
            var token = provider.CreateProtector("OfflineCaptcha.v1").Protect(
                System.Text.Json.JsonSerializer.Serialize(new
                { Code = "ABCDE", ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5) }));
            var hasher = new PasswordHasher<User>();
            const string password = "SyntheticPass123!";
            var input = new PublicSignup.SignupRequest("signup-test", "monthly", "promo-test",
                new("Test salon", "signup-first", "fa-IR", "Asia/Tehran", "IRR"),
                new("Test salon", "salon", "02112345678", "Tehran", "Address", null, null),
                new("Test", "Owner", "09123456789", "owner@example.test", password),
                null, true, true, token, "ABCDE");

            async Task<IResult> Register(PublicSignup.SignupRequest request,
                IReadOnlyCollection<ResourceContract> definitions, bool failBeforeCommit = false)
            {
                var current = new TenantContext();
                var scope = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
                var scoped = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                    .AddInterceptors(new TenantSaveChangesInterceptor(current, scope));
                if (failBeforeCommit)
                    scoped.AddInterceptors(new RejectSignupBeforeCommit());
                await using var db = new IdentityDbContext(scoped.Options, current);
                return await PublicSignup.RegisterAsync(request, db, current, hasher, captcha, definitions, []);
            }
            static int? Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode;
            var initialCount = await setup.Tenants.CountAsync();
            Assert.Equal(400, Status(await Register(input, ModuleResourceContracts.Current())));
            Assert.Equal(400, Status(await Register(input with { BillingCycle = "yearly" }, fixture)));
            Assert.Equal(400, Status(await Register(input with { CaptchaCode = "WRONG" }, fixture)));
            Assert.Equal(400, Status(await Register(input with { AcceptPrivacy = false }, fixture)));
            Assert.Equal(initialCount, await setup.Tenants.CountAsync());

            await Assert.ThrowsAsync<InvalidOperationException>(() => Register(input, fixture, true));
            Assert.Equal(initialCount, await setup.Tenants.CountAsync());
            Assert.False(await setup.Users.AnyAsync(x => x.UserName == input.Owner!.Mobile));

            var receipt = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<PublicSignup.SignupReceipt>>(
                await Register(input, fixture)).Value!;
            Assert.Equal("pending_activation", receipt.PlanStatus);
            Assert.Equal("signup-first", receipt.Slug);
            Assert.Equal(input.Owner!.Mobile, receipt.AccountUsername);
            var owner = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == receipt.OwnerUserId);
            Assert.Equal(receipt.TenantId, owner.TenantId);
            Assert.Equal(UserType.Tenant, owner.UserType);
            Assert.True(owner.IsActive);
            Assert.NotEqual(password, owner.PasswordHash);
            Assert.NotEqual(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(owner, owner.PasswordHash, password));
            var role = await setup.Roles.AsNoTracking().IgnoreQueryFilters(["tenant"])
                .SingleAsync(x => x.TenantId == receipt.TenantId);
            Assert.Equal("OWNER", role.NormalizedName);
            Assert.Equal(RoleScope.Tenant, role.Scope);
            Assert.True(await setup.UserRoles.IgnoreQueryFilters(["tenant"])
                .AnyAsync(x => x.TenantId == receipt.TenantId && x.UserId == owner.Id && x.RoleId == role.Id));
            var permissions = await setup.RolePermissions.IgnoreQueryFilters(["tenant"])
                .Where(x => x.TenantId == receipt.TenantId && x.RoleId == role.Id)
                .Select(x => x.Permission!.Code).ToArrayAsync();
            Assert.Equal(TenantWorkspacePermissionCatalog.Definitions.Select(x => x.Key).OrderBy(x => x).ToArray(),
                permissions.OrderBy(x => x).ToArray());
            var branch = await setup.Branches.IgnoreQueryFilters(["tenant"])
                .SingleAsync(x => x.TenantId == receipt.TenantId);
            Assert.Equal(receipt.MainBranchId, branch.Id);
            Assert.True(branch.IsMain);
            Assert.Equal("شعبه اصلی", branch.Name);
            Assert.Equal("Tehran", branch.City);
            var profile = await setup.BusinessProfiles.IgnoreQueryFilters(["tenant"])
                .SingleAsync(x => x.TenantId == receipt.TenantId);
            Assert.Equal("signup-test", profile.RequestedPlanKey);
            Assert.Equal("monthly", profile.RequestedBillingCycle);
            Assert.Null(profile.PromoCode); // Legacy input must not persist a checkout credential.
            Assert.True(profile.AcceptedTerms && profile.AcceptedPrivacy);
            Assert.True(await setup.TenantClosure.AnyAsync(x => x.AncestorTenantId == receipt.TenantId &&
                x.DescendantTenantId == receipt.TenantId && x.Depth == 0));

            Assert.Equal(409, Status(await Register(input, fixture)));
            Assert.Equal(initialCount + 1, await setup.Tenants.CountAsync());
            var second = input with
            {
                Tenant = input.Tenant! with { Slug = "signup-second" },
                Owner = input.Owner! with { Mobile = "09123456780", Email = "second@example.test" },
                Branch = new("North", "02112345679", "Karaj", "North address")
            };
            var secondReceipt = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<PublicSignup.SignupReceipt>>(
                await Register(second, fixture)).Value!;
            var secondBranch = await setup.Branches.IgnoreQueryFilters(["tenant"])
                .SingleAsync(x => x.TenantId == secondReceipt.TenantId);
            Assert.True(secondBranch.IsMain);
            Assert.Equal("North", secondBranch.Name);
            Assert.Equal("Karaj", secondBranch.City);
            Assert.Equal(initialCount + 2, await setup.Tenants.CountAsync());

            Assert.False(await setup.TenantModules.IgnoreQueryFilters().AnyAsync(x => x.TenantId == receipt.TenantId || x.TenantId == secondReceipt.TenantId));
            Assert.False(await setup.TenantPlanOrders.IgnoreQueryFilters().AnyAsync(x => x.TenantId == receipt.TenantId || x.TenantId == secondReceipt.TenantId));
            Assert.False(await setup.TenantSubscriptions.IgnoreQueryFilters().AnyAsync(x => x.TenantId == receipt.TenantId || x.TenantId == secondReceipt.TenantId));

            // Continue the actual signup -> authenticated Tenant order flow.
            // The browser supplies selection and idempotency only; price and
            // status come from the immutable, published server offer.
            var now = DateTime.UtcNow;
            var orderRequest = new TenantPlanCheckoutService.CreateOrder(
                version.Id, "monthly", "signup-checkout-first-001");
            var tenantScope = new TenantContext();
            tenantScope.InitializeTenant(receipt.OwnerUserId, receipt.TenantId,
                [receipt.TenantId], [receipt.TenantId], receipt.TenantId);
            var orderScope = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var orderOptions = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(tenantScope, orderScope));
            Guid orderId;
            await using (var orderDb = new IdentityDbContext(orderOptions.Options, tenantScope))
            {
                var http = new DefaultHttpContext();
                var allowed = await TenantWorkspace.GetMyPlanOrders(tenantScope, orderDb, http, default);
                Assert.Equal(200, Status(allowed));
                Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
                var emptySubscription = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantCommercialEntitlementSnapshot>>(
                    await TenantWorkspace.GetSubscriptionShadow(tenantScope, orderDb, new DefaultHttpContext(), default));
                Assert.Null(emptySubscription.Value!.PlanTitle);
                Assert.Equal("signup-test", emptySubscription.Value.RequestedPlanKey);
                Assert.Equal("monthly", emptySubscription.Value.RequestedBillingCycle);
                Assert.Equal(200, Status(await TenantWorkspace.GetCurrentSubscriptionUsage(
                    tenantScope, orderDb, new DefaultHttpContext(), default)));
                // HTTP production manifest still has no product module.
                // A real owner clears the PAGE/ACTION gates but cannot buy an
                // unregistered plan, even when its ID exists in the DB.
                Assert.Equal(409, Status(await TenantWorkspace.CreateMyPlanOrder(
                    tenantScope, orderDb, new DefaultHttpContext(), orderRequest, default)));
                var strict = new TenantPlanCheckoutService(orderDb);
                Assert.False((await strict.CreatePendingAsync(receipt.TenantId,
                    orderRequest, now, default)).Ok);
                var checkout = new TenantPlanCheckoutService(orderDb, fixture);
                Assert.False((await checkout.CreatePendingAsync(receipt.TenantId,
                    orderRequest with { BillingCycle = "yearly" }, now, default)).Ok);
                Assert.Empty(await checkout.ListForTenantAsync(receipt.TenantId, default));

                var created = await checkout.CreatePendingAsync(receipt.TenantId,
                    orderRequest, now, default);
                Assert.True(created.Ok, created.Code);
                Assert.Equal("created_pending", created.Code);
                var order = Assert.IsType<TenantPlanCheckoutService.OrderView>(created.Order);
                orderId = order.Id;
                Assert.Equal(receipt.TenantId, order.TenantId);
                Assert.Equal(version.Id, order.PlanVersionId);
                Assert.Equal("IRR", order.Currency);
                Assert.Equal("Pending", order.Status);
                Assert.Equal(12000m, order.GrossAmount);
                Assert.Equal(0m, order.DiscountAmount);
                Assert.Equal(12000m, order.NetAmount);
                Assert.Null(order.SettledAtUtc);
                Assert.Null(created.SubscriptionId);

                var replay = await checkout.CreatePendingAsync(receipt.TenantId,
                    orderRequest, now, default);
                Assert.Equal("existing_order", replay.Code);
                Assert.Equal(orderId, replay.Order!.Id);
                var refresh = await checkout.CreatePendingAsync(receipt.TenantId,
                    orderRequest with { IdempotencyKey = "signup-checkout-refresh-002" }, now, default);
                Assert.Equal("existing_pending", refresh.Code);
                Assert.Equal(orderId, refresh.Order!.Id);
                var conflict = await checkout.CreatePendingAsync(receipt.TenantId,
                    orderRequest with { BillingCycle = "yearly" }, now, default);
                Assert.Equal("idempotency_conflict", conflict.Code);
                Assert.Single(await checkout.ListForTenantAsync(receipt.TenantId, default));
            }

            var secondScope = new TenantContext();
            secondScope.InitializeTenant(secondReceipt.OwnerUserId, secondReceipt.TenantId,
                [secondReceipt.TenantId], [secondReceipt.TenantId], secondReceipt.TenantId);
            await using (var other = new IdentityDbContext(options.Options, secondScope))
            {
                var checkout = new TenantPlanCheckoutService(other, fixture);
                Assert.Empty(await checkout.ListForTenantAsync(secondReceipt.TenantId, default));
                Assert.Empty(await checkout.ListForTenantAsync(receipt.TenantId, default));
            }

            var readOnly = new TenantContext();
            readOnly.InitializeTenant(receipt.OwnerUserId, receipt.TenantId,
                [receipt.TenantId], [], receipt.TenantId);
            await using (var readOnlyDb = new IdentityDbContext(options.Options, readOnly))
            {
                Assert.Equal(403, Status(await TenantWorkspace.GetMyPlanOrders(
                    readOnly, readOnlyDb, new DefaultHttpContext(), default)));
                Assert.Equal(403, Status(await TenantWorkspace.CreateMyPlanOrder(
                    readOnly, readOnlyDb, new DefaultHttpContext(), orderRequest, default)));
            }

            const string initialMemberPassword = "SyntheticMemberOld123!";
            const string nextMemberPassword = "SyntheticMemberNew456!";
            var ordinaryMember = new User(receipt.TenantId, "billing-member", null,
                "Billing", "Member", UserType.Tenant)
            {
                NormalizedUserName = "BILLING-MEMBER", SecurityStamp = Guid.NewGuid().ToString("N"), IsActive = true
            };
            ordinaryMember.PasswordHash = hasher.HashPassword(ordinaryMember, initialMemberPassword);
            var originalMemberStamp = ordinaryMember.SecurityStamp!;
            setup.Users.Add(ordinaryMember);
            await setup.SaveChangesAsync();
            var memberScope = new TenantContext();
            memberScope.InitializeTenant(ordinaryMember.Id, receipt.TenantId,
                [receipt.TenantId], [receipt.TenantId], receipt.TenantId);
            await using (var memberDb = new IdentityDbContext(options.Options, memberScope))
            {
                var profileHttp = new DefaultHttpContext();
                var selfProfile = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantSelfProfileWriter.Profile>>(
                    await TenantWorkspace.GetMyProfile(memberScope, memberDb, profileHttp, default)).Value!;
                Assert.Equal("no-store", profileHttp.Response.Headers.CacheControl.ToString());
                Assert.Equal(ordinaryMember.Id, selfProfile.Id);
                Assert.Equal(receipt.TenantId, selfProfile.TenantId);
                Assert.True(selfProfile.CanEdit);
                var edit = new TenantSelfProfileWriter.UpdateRequest("Edited", "Member", selfProfile.Version);
                var updated = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantSelfProfileWriter.Profile>>(
                    await TenantWorkspace.UpdateMyProfile(memberScope, memberDb, new DefaultHttpContext(), edit, default)).Value!;
                Assert.Equal("Edited", updated.FirstName);
                Assert.Equal(selfProfile.UserName, updated.UserName);
                Assert.NotEqual(selfProfile.Version, updated.Version);
                Assert.Equal(409, Status(await TenantWorkspace.UpdateMyProfile(
                    memberScope, memberDb, new DefaultHttpContext(), edit, default)));
                Assert.Equal(400, Status(await TenantWorkspace.UpdateMyProfile(
                    memberScope, memberDb, new DefaultHttpContext(), edit with { FirstName = "" }, default)));
                var unchangedMember = await memberDb.Users.AsNoTracking().SingleAsync(x => x.Id == ordinaryMember.Id);
                Assert.Equal(PasswordVerificationResult.Success,
                    hasher.VerifyHashedPassword(unchangedMember, unchangedMember.PasswordHash, initialMemberPassword));
                var principalFactory = new Modules.System.Identity.Application.Services.IdentityPrincipalFactory(memberDb,
                    new Modules.System.Identity.Infrastructure.DefaultSystemTenantScope());
                var memberTenant = await memberDb.Tenants.AsNoTracking().SingleAsync(x => x.Id == receipt.TenantId);
                var issuedPrincipal = await principalFactory.CreateAsync(unchangedMember,
                    Modules.System.Identity.Application.Abstractions.IdentityLoginContext.Tenant, memberTenant,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(), default);
                Modules.System.Identity.Application.Services.IdentityPrincipalDestinations.ApplyAccessSession(issuedPrincipal);
                var sessionValidator = new Modules.System.Identity.Application.Services.IdentitySessionValidator(memberDb, principalFactory);
                var refreshValidator = new RefreshGrantValidator(memberDb);
                Assert.True(await sessionValidator.IsAccessTokenCurrentAsync(issuedPrincipal));
                Assert.True(await refreshValidator.IsStillAuthorizedAsync(issuedPrincipal));
                var passwordHttp = new DefaultHttpContext();
                Assert.Equal(400, Status(await TenantWorkspace.ChangeMyPassword(memberScope, memberDb, hasher, passwordHttp,
                    new("incorrect-synthetic", nextMemberPassword), default)));
                Assert.Equal("no-store", passwordHttp.Response.Headers.CacheControl.ToString());
                Assert.Equal(400, Status(await TenantWorkspace.ChangeMyPassword(memberScope, memberDb, hasher, new DefaultHttpContext(),
                    new(initialMemberPassword, initialMemberPassword), default)));
                Assert.Equal(originalMemberStamp, (await memberDb.Users.AsNoTracking().SingleAsync(x => x.Id == ordinaryMember.Id)).SecurityStamp);
                Assert.Equal(204, Status(await TenantWorkspace.ChangeMyPassword(memberScope, memberDb, hasher, new DefaultHttpContext(),
                    new(initialMemberPassword, nextMemberPassword), default)));
                var changedMember = await memberDb.Users.AsNoTracking().SingleAsync(x => x.Id == ordinaryMember.Id);
                Assert.NotEqual(originalMemberStamp, changedMember.SecurityStamp);
                Assert.Equal(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(changedMember, changedMember.PasswordHash, initialMemberPassword));
                Assert.Equal(PasswordVerificationResult.Success, hasher.VerifyHashedPassword(changedMember, changedMember.PasswordHash, nextMemberPassword));
                Assert.False(await sessionValidator.IsAccessTokenCurrentAsync(issuedPrincipal));
                Assert.Null(await sessionValidator.ValidateAsync(issuedPrincipal));
                Assert.False(await refreshValidator.IsStillAuthorizedAsync(issuedPrincipal));
                Assert.Equal(400, Status(await TenantWorkspace.ChangeMyPassword(memberScope, memberDb, hasher, new DefaultHttpContext(),
                    new(initialMemberPassword, nextMemberPassword), default)));
                var memberAudit = await TenantMemberAuditReader.ReadAsync(memberDb, receipt.TenantId, 1, ordinaryMember.Id);
                Assert.Contains(memberAudit.Items, entry => entry.Action == "password_changed" &&
                    entry.ActorUserId == ordinaryMember.Id && entry.TargetUserId == ordinaryMember.Id);
                var summaryHttp = new DefaultHttpContext();
                var memberSummary = await TenantWorkspace.Get(memberScope, memberDb, summaryHttp, default);
                Assert.Equal(200, Status(memberSummary));
                Assert.Equal("no-store", summaryHttp.Response.Headers.CacheControl.ToString());
                var summaryJson = System.Text.Json.JsonSerializer.SerializeToElement(
                    Assert.IsAssignableFrom<IValueHttpResult>(memberSummary).Value,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                Assert.Equal(System.Text.Json.JsonValueKind.Null, summaryJson.GetProperty("subscriptionStatus").ValueKind);
                Assert.Equal(System.Text.Json.JsonValueKind.Null, summaryJson.GetProperty("profile").GetProperty("requestedPlanKey").ValueKind);
                Assert.Equal(System.Text.Json.JsonValueKind.Null, summaryJson.GetProperty("profile").GetProperty("requestedBillingCycle").ValueKind);
                Assert.Equal(403, Status(await TenantWorkspace.GetSubscriptionShadow(
                    memberScope, memberDb, new DefaultHttpContext(), default)));
                Assert.Equal(403, Status(await TenantWorkspace.GetCurrentSubscriptionUsage(
                    memberScope, memberDb, new DefaultHttpContext(), default)));
                Assert.Equal(403, Status(await TenantWorkspace.GetMyPlanOrders(
                    memberScope, memberDb, new DefaultHttpContext(), default)));
                Assert.Equal(403, Status(await TenantWorkspace.CancelMyPlanOrder(
                    memberScope, memberDb, new DefaultHttpContext(), orderId, default)));
                Assert.Equal(403, Status(await TenantWorkspace.GetMyPlanOrderHistory(
                    memberScope, memberDb, new DefaultHttpContext(), 1, 10, default)));
            }

            var foreignProfileScope = new TenantContext();
            foreignProfileScope.InitializeTenant(ordinaryMember.Id, receipt.TenantId,
                [secondReceipt.TenantId], [secondReceipt.TenantId], secondReceipt.TenantId);
            await using (var foreignProfileDb = new IdentityDbContext(options.Options, foreignProfileScope))
            {
                Assert.Equal(403, Status(await TenantWorkspace.GetMyProfile(
                    foreignProfileScope, foreignProfileDb, new DefaultHttpContext(), default)));
                Assert.Equal(403, Status(await TenantWorkspace.ChangeMyPassword(foreignProfileScope, foreignProfileDb, hasher,
                    new DefaultHttpContext(), new(initialMemberPassword, nextMemberPassword), default)));
            }
            await using var readOnlyProfileDb = new IdentityDbContext(options.Options, readOnly);
            var ownerReadOnlyProfile = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantSelfProfileWriter.Profile>>(
                await TenantWorkspace.GetMyProfile(readOnly, readOnlyProfileDb, new DefaultHttpContext(), default)).Value!;
            Assert.False(ownerReadOnlyProfile.CanEdit);
            Assert.Equal(403, Status(await TenantWorkspace.UpdateMyProfile(
                readOnly, readOnlyProfileDb, new DefaultHttpContext(), new("A", "B", ownerReadOnlyProfile.Version), default)));

            // Two different keys for the same fresh tenant: serializable
            // predicate reads allow at most one pending order. A conflicting
            // transaction may reject; the HTTP boundary maps that to 409.
            async Task<TenantPlanCheckoutService.OrderResult?> Race(string key)
            {
                var scope = new TenantContext();
                scope.InitializeTenant(secondReceipt.OwnerUserId, secondReceipt.TenantId,
                    [secondReceipt.TenantId], [secondReceipt.TenantId], secondReceipt.TenantId);
                var trusted = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
                var scoped = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                    .AddInterceptors(new TenantSaveChangesInterceptor(scope, trusted));
                await using var db = new IdentityDbContext(scoped.Options, scope);
                try
                {
                    return await new TenantPlanCheckoutService(db, fixture)
                        .CreatePendingAsync(secondReceipt.TenantId,
                            orderRequest with { IdempotencyKey = key }, now, default);
                }
                catch (DbUpdateException) { return null; }
                catch (Npgsql.PostgresException e) when (e.SqlState is "40001" or "40P01") { return null; }
                catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number is 1205 or 3960) { return null; }
            }
            var races = await Task.WhenAll(Race("signup-checkout-race-00001"),
                Race("signup-checkout-race-00002"));
            Assert.Contains(races, result => result?.Ok == true);
            var persisted = await setup.TenantPlanOrders.IgnoreQueryFilters(["tenant"])
                .AsNoTracking().Where(x => x.TenantId == secondReceipt.TenantId).ToArrayAsync();
            var single = Assert.Single(persisted);
            Assert.Equal("Pending", single.Status);
            Assert.All(races.Where(result => result?.Ok == true),
                result => Assert.Equal(single.Id, result!.Order!.Id));
            Assert.False(await setup.TenantSubscriptions.IgnoreQueryFilters()
                .AnyAsync(x => x.TenantId == receipt.TenantId || x.TenantId == secondReceipt.TenantId));
            Assert.False(await setup.TenantModules.IgnoreQueryFilters()
                .AnyAsync(x => x.TenantId == receipt.TenantId || x.TenantId == secondReceipt.TenantId));

            // Issue a one-use, version-pinned 100% coupon. The same real
            // provider and production tenant-write guard are used for redemption.
            var coupons = new SystemCouponCatalogService(setup);
            var definition = new SystemCouponCatalogService.IssueCoupon(
                "Launch", "Percentage", 100m, version.Id,
                now.AddMinutes(-1), now.AddDays(1), 1, 1);
            Assert.False((await coupons.IssueAsync(definition with { Value = 101m }, default)).Ok);
            Assert.False((await coupons.IssueAsync(definition with { PlanVersionId = Guid.NewGuid() }, default)).Ok);
            var issued = await coupons.IssueAsync(definition, default);
            Assert.True(issued.Ok, issued.Code);
            var coupon = Assert.IsType<SystemCouponCatalogService.CouponView>(issued.Coupon);
            Assert.NotNull(issued.SecretCode);
            Assert.Equal(24, issued.SecretCode!.Length);
            var stored = await setup.CatalogDiscountCoupons.AsNoTracking().SingleAsync(x => x.Id == coupon.Id);
            Assert.Equal(CatalogCouponRules.Fingerprint(issued.SecretCode), stored.CodeHash);
            Assert.NotEqual(issued.SecretCode, stored.CodeHash);
            Assert.Equal(0, Assert.Single(await coupons.ListAsync(default)).SettledUses);

            async Task<PublicSignup.SignupReceipt> RegisterAdditional(string suffix, string mobile)
            {
                return Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<PublicSignup.SignupReceipt>>(
                    await Register(input with
                    {
                        Tenant = input.Tenant! with { Slug = "signup-" + suffix },
                        Owner = input.Owner! with { Mobile = mobile, Email = suffix + "@example.test" }
                    }, fixture)).Value!;
            }
            var third = await RegisterAdditional("third", "09123456781");
            var fourth = await RegisterAdditional("fourth", "09123456782");
            var couponRequest = orderRequest with
            {
                CouponCode = issued.SecretCode,
                IdempotencyKey = "signup-launch-coupon-001"
            };
            async Task<TenantPlanCheckoutService.OrderResult> Redeem(
                PublicSignup.SignupReceipt customer, TenantPlanCheckoutService.CreateOrder request, DateTime? at = null)
            {
                var current = new TenantContext();
                current.InitializeTenant(customer.OwnerUserId, customer.TenantId,
                    [customer.TenantId], [customer.TenantId], customer.TenantId);
                var trusted = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
                var scoped = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                    .AddInterceptors(new TenantSaveChangesInterceptor(current, trusted));
                await using var db = new IdentityDbContext(scoped.Options, current);
                return await new TenantPlanCheckoutService(db, fixture)
                    .CreatePendingAsync(customer.TenantId, request, at ?? now, default);
            }

            var disabled = await coupons.IssueAsync(definition with { Title = "Disabled" }, default);
            Assert.True(disabled.Ok, disabled.Code);
            Assert.True(await coupons.DisableAsync(disabled.Coupon!.Id, default));
            Assert.Equal("coupon_invalid_or_expired", (await Redeem(third,
                couponRequest with { CouponCode = disabled.SecretCode }))?.Code);

            var expired = await coupons.IssueAsync(definition with
            {
                Title = "Expired", StartsAtUtc = now.AddDays(-2), EndsAtUtc = now.AddDays(-1)
            }, default);
            Assert.True(expired.Ok, expired.Code);
            Assert.Equal("coupon_invalid_or_expired", (await Redeem(third,
                couponRequest with { CouponCode = expired.SecretCode }))?.Code);

            var competing = await Task.WhenAll(Redeem(third, couponRequest), Redeem(fourth, couponRequest));
            var winner = Assert.Single(competing.Where(x => x.Ok));
            var rejected = Assert.Single(competing.Where(x => !x.Ok));
            Assert.Contains(rejected.Code, new[] { "order_concurrent_retry", "coupon_usage_exhausted" });
            Assert.Equal("zero_total_settled_and_activated", winner.Code);
            Assert.NotNull(winner.SubscriptionId);
            Assert.Equal("Settled", winner.Order!.Status);
            Assert.Equal("ZeroTotalCoupon", winner.Order.SettlementKind);
            Assert.Equal(12000m, winner.Order.DiscountAmount);
            Assert.Equal(0m, winner.Order.NetAmount);
            var winnerTenant = winner.Order.TenantId == third.TenantId ? third : fourth;
            var loserTenant = winner.Order.TenantId == third.TenantId ? fourth : third;
            Assert.Equal("existing_order", (await Redeem(winnerTenant, couponRequest))?.Code);
            Assert.Equal("coupon_usage_exhausted", (await Redeem(loserTenant, couponRequest))?.Code);
            var redeemed = Assert.Single(await setup.CatalogCouponRedemptions.IgnoreQueryFilters(["tenant"])
                .AsNoTracking().Where(x => x.CouponId == coupon.Id).ToArrayAsync());
            Assert.Equal(winner.Order.Id, redeemed.OrderId);
            Assert.Equal(winner.Order.TenantId, redeemed.TenantId);
            var subscription = Assert.Single(await setup.TenantSubscriptions.IgnoreQueryFilters(["tenant"])
                .AsNoTracking().Where(x => x.TenantId == third.TenantId || x.TenantId == fourth.TenantId).ToArrayAsync());
            Assert.Equal(winner.SubscriptionId, subscription.Id);
            Assert.Equal(winner.Order.Id, subscription.SourceOrderId);
            Assert.Equal("Active", subscription.Status);
            Assert.InRange(Math.Abs((subscription.EndsAtUtc - now.AddMonths(1)).Ticks), 0L, TimeSpan.TicksPerMillisecond);
            Assert.Equal(1, (await coupons.ListAsync(default)).Single(x => x.Id == coupon.Id).SettledUses);
            Assert.False(await setup.TenantModules.IgnoreQueryFilters().AnyAsync(x =>
                x.TenantId == third.TenantId || x.TenantId == fourth.TenantId));

            // The one-use race loser can still quote with a partial discount.
            // No use is consumed and no subscription exists until settlement.
            var partial = await coupons.IssueAsync(definition with { Title = "Partial", Value = 50m }, default);
            Assert.True(partial.Ok, partial.Code);
            var paid = await Redeem(loserTenant, couponRequest with { CouponCode = partial.SecretCode });
            Assert.True(paid.Ok, paid.Code);
            Assert.Equal("Pending", paid.Order!.Status);
            Assert.Equal(6000m, paid.Order.NetAmount);
            Assert.Null(paid.SubscriptionId);
            Assert.Equal(0, (await coupons.ListAsync(default)).Single(x => x.Id == partial.Coupon!.Id).SettledUses);

            var master = DefaultSeedData.MasterTenant;
            var admin = new User(null, "billing-admin", null, "Billing", "Admin", UserType.System)
            {
                NormalizedUserName = "BILLING-ADMIN", PasswordHash = "synthetic-only"
            };
            var adminRole = new Role(master.Id, "SuperAdmin", null) { Scope = RoleScope.System };
            var systemModule = new Module("system", "System", null, 0);
            var billingResource = new Resource(systemModule.Id, "plan-catalog", "Plan catalog", null, 0);
            var settlePermission = new Permission(Guid.NewGuid(), "PLAN-CATALOG.SETTLE", billingResource.Id, "Settle", null);
            setup.AddRange(master, admin, adminRole, systemModule, billingResource, settlePermission,
                new UserRole(master.Id, admin.Id, adminRole.Id));
            await setup.SaveChangesAsync();

            var systemActor = new TenantContext();
            systemActor.InitializeSystem(admin.Id, true);
            var systemWrites = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var systemOptions = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(systemActor, systemWrites));
            var proof = new TenantPlanCheckoutService.ManualAttestation("synthetic-external-001", true);
            async Task<TenantPlanCheckoutService.OrderResult> Settle(Guid id, TenantPlanCheckoutService.ManualAttestation attestation, DateTime? at = null)
            {
                await using var db = new IdentityDbContext(systemOptions.Options, systemActor);
                return await new TenantPlanCheckoutService(db, fixture)
                    .AttestExternalSettlementAsync(id, admin.Id, attestation, at ?? now, default, systemActor, systemWrites);
            }

            await using (var unauthorizedDb = new IdentityDbContext(systemOptions.Options, systemActor))
            {
                Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.ForbidHttpResult>(
                    await PlanCatalog.AttestExternalReceipt(systemActor, unauthorizedDb,
                        new DefaultHttpContext(), systemWrites, paid.Order.Id, proof, default));
                Assert.Equal("settlement_scope_required", (await new TenantPlanCheckoutService(unauthorizedDb, fixture)
                    .AttestExternalSettlementAsync(paid.Order.Id, admin.Id, proof, now, default)).Code);
                var unscopedOrder = await unauthorizedDb.TenantPlanOrders.IgnoreQueryFilters(["tenant"])
                    .SingleAsync(x => x.Id == paid.Order.Id);
                unscopedOrder.Status = "Cancelled";
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => unauthorizedDb.SaveChangesAsync());
            }
            Assert.Equal("settlement_forbidden", (await Settle(paid.Order.Id, proof)).Code);
            setup.RolePermissions.Add(new RolePermission(master.Id, adminRole.Id, settlePermission.Id));
            await setup.SaveChangesAsync();

            Assert.Equal("invalid_receipt_attestation", (await Settle(paid.Order.Id, proof with { PaymentVerified = false })).Code);
            var settled = await Settle(paid.Order.Id, proof);
            Assert.True(settled.Ok, settled.Code);
            Assert.Equal("Settled", settled.Order!.Status);
            Assert.Equal("ExternalManual", settled.Order.SettlementKind);
            Assert.NotNull(settled.SubscriptionId);
            Assert.Equal("already_settled", (await Settle(paid.Order.Id, proof)).Code);
            Assert.Equal("already_settled_conflict", (await Settle(paid.Order.Id,
                proof with { ReceiptReference = "synthetic-conflict-002" })).Code);
            // The same receipt cannot activate the other already quoted tenant.
            Assert.Equal("receipt_reference_already_used", (await Settle(orderId, proof)).Code);
            Assert.Equal(1, (await coupons.ListAsync(default)).Single(x => x.Id == partial.Coupon!.Id).SettledUses);

            var plain = await Settle(orderId, proof with { ReceiptReference = "synthetic-external-003" });
            Assert.True(plain.Ok, plain.Code);
            Assert.Equal("Settled", plain.Order!.Status);
            Assert.Equal(2, await setup.TenantSubscriptions.IgnoreQueryFilters(["tenant"])
                .CountAsync(x => x.TenantId == loserTenant.TenantId || x.TenantId == receipt.TenantId));
            Assert.False(await setup.TenantModules.IgnoreQueryFilters().AnyAsync(x =>
                x.TenantId == loserTenant.TenantId || x.TenantId == receipt.TenantId));
            // Independent fixed-value code: one code, two real Tenant Owners,
            // competing for different orders with exactly the same net amount.
            async Task<SystemPaymentCodeCatalogService.IssueResult> IssuePayment(decimal amount, DateTime? starts = null, DateTime? at = null)
            {
                await using var db = new IdentityDbContext(systemOptions.Options, systemActor);
                return await new SystemPaymentCodeCatalogService(db, systemActor, systemWrites)
                    .IssueAsync(new("Prepaid test", amount, starts ?? (at ?? now).AddMinutes(-1), (at ?? now).AddDays(1)), at ?? now, default);
            }
            var fifth = await RegisterAdditional("fifth", "09123456783");
            var sixth = await RegisterAdditional("sixth", "09123456784");
            var seventh = await RegisterAdditional("seventh", "09123456785");
            var fifthQuote = await Redeem(fifth, orderRequest);
            var sixthQuote = await Redeem(sixth, orderRequest);
            Assert.True(fifthQuote.Ok, fifthQuote.Code);
            Assert.True(sixthQuote.Ok, sixthQuote.Code);
            var prepaid = await IssuePayment(12000m);
            var wrongAmount = await IssuePayment(12001m);
            var futureCode = await IssuePayment(12000m, now.AddMinutes(10));
            Assert.True(prepaid.Ok, prepaid.Code);
            Assert.True(wrongAmount.Ok, wrongAmount.Code);
            Assert.True(futureCode.Ok, futureCode.Code);

            async Task<TenantPlanCheckoutService.OrderResult> Pay(PublicSignup.SignupReceipt customer,
                Guid id, string? code, bool writable = true, DateTime? at = null)
            {
                var current = new TenantContext();
                current.InitializeTenant(customer.OwnerUserId, customer.TenantId,
                    [customer.TenantId], writable ? [customer.TenantId] : [], customer.TenantId);
                var trusted = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
                var scoped = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                    .AddInterceptors(new TenantSaveChangesInterceptor(current, trusted));
                await using var db = new IdentityDbContext(scoped.Options, current);
                return await new TenantPlanCheckoutService(db, fixture)
                    .RedeemPaymentCodeAsync(current, trusted, id, code, at ?? now, default);
            }
            Assert.Equal("payment_code_forbidden", (await Pay(fifth, fifthQuote.Order!.Id, prepaid.SecretCode, false)).Code);
            Assert.Equal("order_not_found", (await Pay(fifth, sixthQuote.Order!.Id, prepaid.SecretCode)).Code);
            Assert.Equal("payment_code_amount_mismatch", (await Pay(fifth, fifthQuote.Order.Id, wrongAmount.SecretCode)).Code);
            Assert.Equal("payment_code_invalid_or_unavailable", (await Pay(fifth, fifthQuote.Order.Id, futureCode.SecretCode)).Code);
            Assert.Equal("invalid_payment_code", (await Pay(fifth, fifthQuote.Order.Id, issued.SecretCode)).Code);

            async Task<IResult> PayHttp(Guid id, string? code, bool writable = true)
            {
                var current = new TenantContext();
                current.InitializeTenant(fifth.OwnerUserId, fifth.TenantId,
                    [fifth.TenantId], writable ? [fifth.TenantId] : [], fifth.TenantId);
                var trusted = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
                var scoped = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                    .AddInterceptors(new TenantSaveChangesInterceptor(current, trusted));
                await using var db = new IdentityDbContext(scoped.Options, current);
                var http = new DefaultHttpContext();
                var result = await TenantWorkspace.RedeemMyPlanOrderPaymentCode(current, db, http, trusted,
                    id, new(code), default);
                Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
                return result;
            }
            Assert.Equal(403, Status(await PayHttp(fifthQuote.Order.Id, prepaid.SecretCode, false)));
            var wrongTenant = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Conflict<TenantPlanCheckoutService.OrderResult>>(
                await PayHttp(sixthQuote.Order.Id, prepaid.SecretCode));
            Assert.Equal("order_not_found", wrongTenant.Value!.Code);
            var malformed = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Conflict<TenantPlanCheckoutService.OrderResult>>(
                await PayHttp(fifthQuote.Order.Id, issued.SecretCode));
            Assert.Equal("invalid_payment_code", malformed.Value!.Code);
            // The real endpoint uses the production code-owned manifest, not this fixture.
            var notSaleable = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Conflict<TenantPlanCheckoutService.OrderResult>>(
                await PayHttp(fifthQuote.Order.Id, prepaid.SecretCode));
            Assert.Contains(notSaleable.Value!.Code, new[] { "plan_not_saleable", "plan_offer_unavailable" });
            Assert.DoesNotContain(prepaid.SecretCode!, new TenantWorkspace.RedeemPaymentCodeRequest(prepaid.SecretCode).ToString());

            var codeRace = await Task.WhenAll(Pay(fifth, fifthQuote.Order.Id, prepaid.SecretCode),
                Pay(sixth, sixthQuote.Order.Id, prepaid.SecretCode));
            var paidWithCode = Assert.Single(codeRace.Where(x => x.Ok));
            var failedPay = Assert.Single(codeRace.Where(x => !x.Ok));
            Assert.Contains(failedPay.Code, new[] { "payment_code_concurrent_retry", "payment_code_invalid_or_unavailable" });
            Assert.Equal("payment_code_settled_and_activated", paidWithCode.Code);
            Assert.Equal("PaymentCode", paidWithCode.Order!.SettlementKind);
            var paymentWinner = paidWithCode.Order.TenantId == fifth.TenantId ? fifth : sixth;
            var paymentLoser = paidWithCode.Order.TenantId == fifth.TenantId ? sixth : fifth;
            var loserOrder = paidWithCode.Order.TenantId == fifth.TenantId ? sixthQuote.Order.Id : fifthQuote.Order.Id;
            Assert.Equal("already_settled", (await Pay(paymentWinner, paidWithCode.Order.Id, prepaid.SecretCode)).Code);
            Assert.Equal("payment_code_invalid_or_unavailable", (await Pay(paymentLoser, loserOrder, prepaid.SecretCode)).Code);
            var consumed = await setup.CatalogPaymentCodes.AsNoTracking().SingleAsync(x => x.Id == prepaid.PaymentCode!.Id);
            Assert.Equal(paidWithCode.Order.Id, consumed.RedeemedOrderId);
            Assert.NotNull(consumed.RedeemedAtUtc);
            Assert.Equal("Pending", (await setup.TenantPlanOrders.IgnoreQueryFilters(["tenant"])
                .AsNoTracking().SingleAsync(x => x.Id == loserOrder)).Status);
            Assert.Single(await setup.TenantSubscriptions.IgnoreQueryFilters(["tenant"])
                .AsNoTracking().Where(x => x.TenantId == fifth.TenantId || x.TenantId == sixth.TenantId).ToArrayAsync());

            async Task<TenantCommercialEntitlementSnapshot> ReadLicense(PublicSignup.SignupReceipt customer,
                DateTime atUtc)
            {
                var current = new TenantContext();
                current.InitializeTenant(customer.OwnerUserId, customer.TenantId,
                    [customer.TenantId], [customer.TenantId], customer.TenantId);
                await using var licenseDb = new IdentityDbContext(options.Options, current);
                return await new TenantCommercialEntitlementReader(licenseDb, current)
                    .ReadCurrentAsync(atUtc, fixture, []);
            }
            var license = await ReadLicense(paymentWinner, now.AddMinutes(1));
            Assert.True(license.HasCommercialEntitlement, license.Reason);
            Assert.Equal("Active", license.Status);
            Assert.Equal(paidWithCode.SubscriptionId, license.SubscriptionId);
            var paidOwnerScope = new TenantContext();
            paidOwnerScope.InitializeTenant(paymentWinner.OwnerUserId, paymentWinner.TenantId,
                [paymentWinner.TenantId], [paymentWinner.TenantId], paymentWinner.TenantId);
            await using (var paidOwnerDb = new IdentityDbContext(options.Options, paidOwnerScope))
            {
                var paidOwnerHttp = new DefaultHttpContext();
                var paidSnapshot = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantCommercialEntitlementSnapshot>>(
                    await TenantWorkspace.GetSubscriptionShadow(paidOwnerScope, paidOwnerDb, paidOwnerHttp, default)).Value!;
                Assert.Equal(version.Id, paidSnapshot.PlanVersionId);
                Assert.Equal(version.DisplayTitle, paidSnapshot.PlanTitle);
                Assert.Null(paidSnapshot.RequestedPlanKey);
                Assert.Null(paidSnapshot.RequestedBillingCycle);
                Assert.Equal("no-store", paidOwnerHttp.Response.Headers.CacheControl.ToString());
            }
            Assert.False((await ReadLicense(paymentLoser, now.AddMinutes(1))).HasCommercialEntitlement);
            // Code validity is checked at the historical settlement instant,
            // not after its own (shorter) validity window has elapsed.
            Assert.True((await ReadLicense(paymentWinner, now.AddDays(2))).HasCommercialEntitlement);
            var expiredLicense = await ReadLicense(paymentWinner, now.AddMonths(1));
            Assert.False(expiredLicense.HasCommercialEntitlement);
            Assert.Equal("subscription_expired", expiredLicense.Reason);

            // Simulate inconsistent persisted evidence (not a supported API).
            // Both providers must fail closed even when the order says Settled.
            Assert.Equal(1, await setup.CatalogPaymentCodes.Where(x => x.Id == consumed.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(code => code.Amount, 12001m)));
            var wrongEvidence = await ReadLicense(paymentWinner, now.AddMinutes(1));
            Assert.False(wrongEvidence.HasCommercialEntitlement);
            Assert.Equal("missing_verified_payment_code_redemption", wrongEvidence.Reason);
            Assert.Equal(1, await setup.CatalogPaymentCodes.Where(x => x.Id == consumed.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(code => code.Amount, 12000m)));
            Assert.True((await ReadLicense(paymentWinner, now.AddMinutes(1))).HasCommercialEntitlement);

            // A partial discount reduces the server-priced order; prepaid value
            // settles the remainder without being recorded as another discount.
            var combinedCoupon = await coupons.IssueAsync(definition with { Title = "Combined", Value = 50m }, default);
            Assert.True(combinedCoupon.Ok, combinedCoupon.Code);
            var combinedQuote = await Redeem(seventh, orderRequest with { CouponCode = combinedCoupon.SecretCode });
            Assert.True(combinedQuote.Ok, combinedQuote.Code);
            var remainingPayment = await IssuePayment(6000m);
            Assert.True(remainingPayment.Ok, remainingPayment.Code);
            var combined = await Pay(seventh, combinedQuote.Order!.Id, remainingPayment.SecretCode);
            Assert.True(combined.Ok, combined.Code);
            Assert.Equal(12000m, combined.Order!.GrossAmount);
            Assert.Equal(6000m, combined.Order.DiscountAmount);
            Assert.Equal(6000m, combined.Order.NetAmount);
            Assert.Equal(1, (await coupons.ListAsync(default)).Single(x => x.Id == combinedCoupon.Coupon!.Id).SettledUses);
            var combinedLicense = await ReadLicense(seventh, now.AddMinutes(1));
            Assert.True(combinedLicense.HasCommercialEntitlement, combinedLicense.Reason);
            Assert.Equal(combined.SubscriptionId, combinedLicense.SubscriptionId);
            Assert.False(await setup.TenantModules.IgnoreQueryFilters().AnyAsync(x =>
                x.TenantId == fifth.TenantId || x.TenantId == sixth.TenantId || x.TenantId == seventh.TenantId));
            await using (var adminDb = new IdentityDbContext(systemOptions.Options, systemActor))
            {
                var adminCatalog = new SystemPaymentCodeCatalogService(adminDb, systemActor, systemWrites);
                Assert.Equal("payment_code_already_redeemed", (await adminCatalog.DisableAsync(consumed.Id, default)).Code);
                var unscopedCode = await adminDb.CatalogPaymentCodes.SingleAsync(x => x.Id == wrongAmount.PaymentCode!.Id);
                unscopedCode.Amount = 1m;
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => adminDb.SaveChangesAsync());
            }

            // The previous period ends before renewal. All three settlement
            // modes must retain the old immutable order/period and start one
            // fresh period only on successful settlement.
            var renewalAt = now.AddMonths(1).AddSeconds(1);
            var renewalRequest = orderRequest with { IdempotencyKey = "signup-renewal-000001" };
            Assert.Equal("active_subscription_exists", (await Redeem(paymentWinner,
                renewalRequest, now.AddMinutes(2))).Code);
            var newQuote = await Redeem(paymentWinner, renewalRequest, renewalAt);
            Assert.True(newQuote.Ok, newQuote.Code);
            Assert.Equal("Pending", newQuote.Order!.Status);
            Assert.Equal("subscription_expired", (await ReadLicense(paymentWinner, renewalAt)).Reason);
            var renewalCode = await IssuePayment(12000m, at: renewalAt);
            Assert.True(renewalCode.Ok, renewalCode.Code);
            Assert.Equal("payment_code_invalid_or_unavailable",
                (await Pay(paymentWinner, newQuote.Order.Id, prepaid.SecretCode, at: renewalAt)).Code);
            var renewed = await Pay(paymentWinner, newQuote.Order.Id, renewalCode.SecretCode, at: renewalAt);
            Assert.True(renewed.Ok, renewed.Code);
            Assert.Equal("already_settled", (await Pay(paymentWinner, newQuote.Order.Id,
                renewalCode.SecretCode, at: renewalAt)).Code);

            var manualQuote = await Redeem(receipt, renewalRequest, renewalAt);
            Assert.True(manualQuote.Ok, manualQuote.Code);
            var manualRenewed = await Settle(manualQuote.Order!.Id,
                proof with { ReceiptReference = "synthetic-external-renewal" }, renewalAt);
            Assert.True(manualRenewed.Ok, manualRenewed.Code);

            var renewalCoupon = await coupons.IssueAsync(definition with
            {
                Title = "Renewal", StartsAtUtc = renewalAt.AddMinutes(-1),
                EndsAtUtc = renewalAt.AddDays(1)
            }, default);
            Assert.True(renewalCoupon.Ok, renewalCoupon.Code);
            var freeRenewed = await Redeem(winnerTenant, renewalRequest with
            {
                CouponCode = renewalCoupon.SecretCode
            }, renewalAt);
            Assert.True(freeRenewed.Ok, freeRenewed.Code);

            async Task VerifyRenewal(PublicSignup.SignupReceipt customer, Guid? oldId,
                TenantPlanCheckoutService.OrderResult result)
            {
                var history = await setup.TenantSubscriptions.IgnoreQueryFilters(["tenant"])
                    .AsNoTracking().Where(x => x.TenantId == customer.TenantId).ToArrayAsync();
                Assert.Equal(2, history.Length);
                var old = Assert.Single(history.Where(x => x.Status == "Expired"));
                var active = Assert.Single(history.Where(x => x.Status == "Active"));
                Assert.Equal(oldId, old.Id);
                Assert.Equal(result.SubscriptionId, active.Id);
                Assert.True(old.EndsAtUtc <= active.StartsAtUtc);
                Assert.Equal(result.Order!.Id, active.SourceOrderId);
                Assert.Equal("Settled", (await setup.TenantPlanOrders.IgnoreQueryFilters(["tenant"])
                    .AsNoTracking().SingleAsync(x => x.Id == old.SourceOrderId)).Status);
                var current = await ReadLicense(customer, renewalAt.AddSeconds(1));
                Assert.True(current.HasCommercialEntitlement, current.Reason);
                Assert.Equal(active.Id, current.SubscriptionId);
            }
            await VerifyRenewal(paymentWinner, paidWithCode.SubscriptionId, renewed);
            await VerifyRenewal(receipt, plain.SubscriptionId, manualRenewed);
            await VerifyRenewal(winnerTenant, winner.SubscriptionId, freeRenewed);

            // Cancel/replay only the exact pending order in the local home Tenant.
            // No payment, coupon or subscription is created or consumed.
            async Task<TenantPlanCheckoutService.OrderResult> Cancel(PublicSignup.SignupReceipt customer,
                Guid id, DateTime at)
            {
                var current = new TenantContext();
                current.InitializeTenant(customer.OwnerUserId, customer.TenantId,
                    [customer.TenantId], [customer.TenantId], customer.TenantId);
                var writes = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
                var scoped = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                    .AddInterceptors(new TenantSaveChangesInterceptor(current, writes));
                await using var db = new IdentityDbContext(scoped.Options, current);
                return await new TenantPlanCheckoutService(db, fixture).CancelPendingAsync(current, id, at, default);
            }
            Assert.Equal("order_not_found", (await Cancel(paymentWinner, loserOrder, renewalAt)).Code);
            Assert.Equal("order_not_cancellable", (await Cancel(paymentWinner, renewed.Order!.Id, renewalAt)).Code);
            var unused = await IssuePayment(12000m, at: renewalAt);
            Assert.True(unused.Ok, unused.Code);
            var cancelled = await Cancel(paymentLoser, loserOrder, renewalAt);
            Assert.True(cancelled.Ok, cancelled.Code);
            Assert.Equal("Cancelled", cancelled.Order!.Status);
            Assert.Null(cancelled.Order.SettledAtUtc);
            Assert.Null(cancelled.Order.SettlementKind);
            Assert.Equal("already_cancelled", (await Cancel(paymentLoser, loserOrder, renewalAt)).Code);
            Assert.Equal("order_not_payable", (await Pay(paymentLoser, loserOrder, unused.SecretCode, at: renewalAt)).Code);
            Assert.Equal("order_not_payable", (await Settle(loserOrder,
                proof with { ReceiptReference = "synthetic-cancelled-order" }, renewalAt)).Code);
            Assert.Null((await setup.CatalogPaymentCodes.AsNoTracking()
                .SingleAsync(x => x.Id == unused.PaymentCode!.Id)).RedeemedOrderId);
            Assert.False(await setup.TenantSubscriptions.IgnoreQueryFilters(["tenant"])
                .AnyAsync(x => x.TenantId == paymentLoser.TenantId));
            var newAfterCancel = await Redeem(paymentLoser,
                renewalRequest with { IdempotencyKey = "signup-after-cancel-0001" }, renewalAt);
            Assert.True(newAfterCancel.Ok, newAfterCancel.Code);
            Assert.NotEqual(loserOrder, newAfterCancel.Order!.Id);
            Assert.Equal("Pending", newAfterCancel.Order.Status);

            // A tenant may have far more than the legacy 50 most recent
            // orders. Fixed tied dates exercise the ID tie-break, while the
            // pending order must remain present in the checkout read.
            setup.TenantPlanOrders.AddRange(Enumerable.Range(0, 55).Select(_ => new TenantPlanOrder
            {
                TenantId = paymentLoser.TenantId, PlanVersionId = version.Id,
                Status = "Cancelled", BillingCycle = "monthly", Currency = "IRR",
                GrossAmount = 12000m, NetAmount = 12000m, QuotedAtUtc = renewalAt.AddDays(1)
            }));
            await setup.SaveChangesAsync();
            var historyScope = new TenantContext();
            historyScope.InitializeTenant(paymentLoser.OwnerUserId, paymentLoser.TenantId,
                [paymentLoser.TenantId], [paymentLoser.TenantId], paymentLoser.TenantId);
            await using (var historyDb = new IdentityDbContext(options.Options, historyScope))
            {
                var history = new TenantPlanCheckoutService(historyDb, fixture);
                var http = new DefaultHttpContext();
                var result = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<
                    Application.Shared.Models.PagedList<TenantPlanCheckoutService.OrderHistoryView>>>(
                    await TenantWorkspace.GetMyPlanOrderHistory(historyScope, historyDb, http, 1, 10, default));
                Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
                Assert.Equal(57, result.Value!.TotalCount);
                Assert.Equal(6, result.Value.TotalPages);
                Assert.Equal(10, result.Value.Data.Count);
                var ids = new HashSet<Guid>();
                for (var page = 1; page <= 6; page++)
                {
                    var rows = await history.ListHistoryAsync(paymentLoser.TenantId, page, 10, default);
                    Assert.Equal(57, rows.TotalCount);
                    Assert.All(rows.Data, row =>
                    {
                        Assert.Equal(paymentLoser.TenantId, row.TenantId);
                        Assert.Equal(version.DisplayTitle, row.PlanTitle);
                        Assert.True(ids.Add(row.Id));
                    });
                }
                Assert.Equal(57, ids.Count);
                Assert.Contains(newAfterCancel.Order.Id, ids);
                Assert.Empty((await history.ListHistoryAsync(paymentWinner.TenantId, 1, 10, default)).Data);
                Assert.Equal(400, Status(await TenantWorkspace.GetMyPlanOrderHistory(
                    historyScope, historyDb, new DefaultHttpContext(), 0, 10, default)));
                Assert.Equal(400, Status(await TenantWorkspace.GetMyPlanOrderHistory(
                    historyScope, historyDb, new DefaultHttpContext(), 1, 51, default)));
                Assert.Contains(await history.ListForTenantAsync(paymentLoser.TenantId, default),
                    order => order.Id == newAfterCancel.Order.Id && order.Status == "Pending");
            }

            // Cancellation versus payment of the same order: exactly one
            // terminal state; a losing settlement cannot consume prepaid value.
            var raceCode = await IssuePayment(12000m, at: renewalAt);
            Assert.True(raceCode.Ok, raceCode.Code);
            var cancelRace = await Task.WhenAll(Cancel(secondReceipt, single.Id, renewalAt),
                Pay(secondReceipt, single.Id, raceCode.SecretCode, at: renewalAt));
            Assert.Single(cancelRace.Where(x => x.Ok));
            var terminal = await setup.TenantPlanOrders.IgnoreQueryFilters(["tenant"])
                .AsNoTracking().SingleAsync(x => x.Id == single.Id);
            var raceLedger = await setup.CatalogPaymentCodes.AsNoTracking()
                .SingleAsync(x => x.Id == raceCode.PaymentCode!.Id);
            Assert.Contains(terminal.Status, new[] { "Cancelled", "Settled" });
            Assert.Equal(terminal.Status == "Settled" ? single.Id : (Guid?)null, raceLedger.RedeemedOrderId);
            Assert.Equal(terminal.Status == "Settled", await setup.TenantSubscriptions.IgnoreQueryFilters(["tenant"])
                .AnyAsync(x => x.SourceOrderId == single.Id));

            // The real core-only manifest can publish, advertise, provision and
            // settle a paid base workspace without granting a commercial module.
            var baseCatalog = new SystemPlanCatalogAdminService(setup);
            Assert.Empty(await baseCatalog.CommercialModulesAsync(default));
            var baseDraft = await baseCatalog.CreateAsync(new(
                "base-workspace", "Base workspace", null, null, "Base workspace", null), default);
            Assert.True(baseDraft.Ok, baseDraft.Code);
            var baseVersion = baseDraft.Id!.Value;
            var baseSave = await baseCatalog.ReplaceDraftAsync(baseVersion, new(
                "Base workspace", null, null, false, 0, [],
                [new("monthly", "IRR", 12000m)], [],
                [new("Benefit", null, "Workspace", null, false, 0)]), default);
            Assert.True(baseSave.Ok, baseSave.Code);
            var basePreview = await baseCatalog.PreviewAsync(baseVersion, default);
            Assert.True(basePreview.CanPublish, string.Join(",", basePreview.Issues));
            Assert.Empty(basePreview.EffectiveModuleCodes);
            var basePublished = await baseCatalog.PublishAsync(baseVersion, basePreview.Fingerprint, default);
            Assert.True(basePublished.Ok, basePublished.Code);
            var publicCards = await PublicPlans.ReadCardsAsync(setup, ModuleResourceContracts.Current(), [],
                DateTime.UtcNow, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var baseCard = Assert.Single(publicCards);
            Assert.Equal(baseVersion, baseCard.VersionId);
            Assert.Equal(12000m, Assert.Single(baseCard.Prices).Amount);

            var baseCustomer = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<PublicSignup.SignupReceipt>>(
                await Register(input with
                {
                    PlanKey = "base-workspace",
                    PromoCode = null,
                    Tenant = input.Tenant! with { Slug = "base-workspace" },
                    Owner = input.Owner! with { Mobile = "09123456786", Email = "base@example.test" },
                    CaptchaToken = provider.CreateProtector("OfflineCaptcha.v1").Protect(
                        System.Text.Json.JsonSerializer.Serialize(new
                        { Code = "ABCDE", ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5) }))
                }, ModuleResourceContracts.Current())).Value!;
            Assert.Equal("pending_activation", baseCustomer.PlanStatus);
            var baseContext = new TenantContext();
            baseContext.InitializeTenant(baseCustomer.OwnerUserId, baseCustomer.TenantId,
                [baseCustomer.TenantId], [baseCustomer.TenantId], baseCustomer.TenantId);
            var baseWrites = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var baseOptions = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(baseContext, baseWrites));
            var baseCode = await IssuePayment(12000m, at: DateTime.UtcNow);
            Assert.True(baseCode.Ok, baseCode.Code);
            await using (var baseDb = new IdentityDbContext(baseOptions.Options, baseContext))
            {
                Assert.Equal(200, Status(await TenantWorkspace.Get(baseContext, baseDb, new DefaultHttpContext(), default)));
                var baseOrder = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantPlanCheckoutService.OrderResult>>(
                    await TenantWorkspace.CreateMyPlanOrder(baseContext, baseDb, new DefaultHttpContext(),
                        new(baseVersion, "monthly", "base-checkout-000001"), default)).Value!;
                Assert.True(baseOrder.Ok, baseOrder.Code);
                Assert.Equal("Pending", baseOrder.Order!.Status);
                var unpaidBase = await new TenantCommercialEntitlementReader(baseDb, baseContext)
                    .ReadCurrentAsync(DateTime.UtcNow);
                Assert.False(unpaidBase.HasCommercialEntitlement);
                Assert.Equal("NotSubscribed", unpaidBase.Status);
                var basePaid = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantPlanCheckoutService.OrderResult>>(
                    await TenantWorkspace.RedeemMyPlanOrderPaymentCode(baseContext, baseDb, new DefaultHttpContext(),
                        baseWrites, baseOrder.Order.Id, new(baseCode.SecretCode), default)).Value!;
                Assert.Equal("payment_code_settled_and_activated", basePaid.Code);
                var baseSnapshot = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantCommercialEntitlementSnapshot>>(
                    await TenantWorkspace.GetSubscriptionShadow(baseContext, baseDb, new DefaultHttpContext(), default)).Value!;
                Assert.Equal("Active", baseSnapshot.Status);
                Assert.Equal("verified_base_subscription", baseSnapshot.Reason);
                Assert.Equal("Base workspace", baseSnapshot.PlanTitle);
                Assert.Equal(basePaid.SubscriptionId, baseSnapshot.SubscriptionId);
                Assert.False(baseSnapshot.HasCommercialEntitlement);
                Assert.Empty(baseSnapshot.ModuleCodes);
                Assert.Empty(baseSnapshot.Capabilities);
                var baseUsage = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantUsageProjection>>(
                    await TenantWorkspace.GetCurrentSubscriptionUsage(baseContext, baseDb, new DefaultHttpContext(), default)).Value!;
                Assert.Equal("Active", baseUsage.Status);
                Assert.Equal(basePaid.SubscriptionId, baseUsage.SubscriptionId);
                Assert.Empty(baseUsage.Items);
                Assert.False(await baseDb.TenantModules.AnyAsync());
                var expiredBase = await new TenantCommercialEntitlementReader(baseDb, baseContext)
                    .ReadCurrentAsync(baseSnapshot.EndsAtUtc!.Value.AddSeconds(1));
                Assert.Equal("subscription_expired", expiredBase.Reason);
                Assert.False(expiredBase.HasCommercialEntitlement);
            }

            // A live explicit deny defeats the Owner fallback for cancellation.
            var cancelPermission = await setup.Permissions.AsNoTracking().SingleAsync(
                x => x.Code == TenantWorkspacePermissionCatalog.SubscriptionCancel);
            setup.UserPermissions.Add(new UserPermission
            {
                TenantId = paymentLoser.TenantId, UserId = paymentLoser.OwnerUserId,
                PermissionId = cancelPermission.Id, IsGranted = false
            });
            await setup.SaveChangesAsync();
            Assert.Equal("order_cancel_forbidden",
                (await Cancel(paymentLoser, newAfterCancel.Order.Id, renewalAt)).Code);

            setup.UserPermissions.Add(new UserPermission
            {
                TenantId = master.Id, UserId = admin.Id, PermissionId = settlePermission.Id, IsGranted = false
            });
            await setup.SaveChangesAsync();
            Assert.Equal("settlement_forbidden", (await Settle(paid.Order.Id, proof)).Code);

        }
        finally
        {
            setup.ChangeTracker.Clear();
            await setup.Database.EnsureDeletedAsync();
        }
    }

}
