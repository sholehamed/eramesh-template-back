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
    public async Task Public_signup_provisions_owner_and_main_branch_without_paid_entitlements_and_rolls_back()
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
            Assert.Equal("promo-test", profile.PromoCode);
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
        }
        finally
        {
            setup.ChangeTracker.Clear();
            await setup.Database.EnsureDeletedAsync();
        }
    }

}
