using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Modules.System.Identity.Web.Endpoints;
using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Persistence.Interceptors;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Migrations.PostgreSql;
using Modules.System.Identity.Web.Util;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Payment_code_catalog_is_independent_fixed_value_hash_only_and_live_authorized()
    {
        var database = CreateDisposableDatabase();
        var master = DefaultSeedData.MasterTenant;
        var admin = new User(null, "payment-code-admin", null, "Payment", "Admin", UserType.System)
        {
            NormalizedUserName = "PAYMENT-CODE-ADMIN", PasswordHash = "synthetic-only"
        };
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(admin.Id, master.Id)));
        await using var setup = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            Assert.False(setup.Database.HasPendingModelChanges());
            await setup.Database.MigrateAsync();
            var role = new Role(master.Id, "SuperAdmin", null) { Scope = RoleScope.System };
            var module = new Module("system", "System", null, 0);
            var resource = new Resource(module.Id, "plan-catalog", "Plan catalog", null, 0);
            var permission = new Permission(Guid.NewGuid(), "PLAN-CATALOG.SETTLE", resource.Id, "Settle", null);
            setup.AddRange(master, admin, role, module, resource, permission,
                new UserRole(master.Id, admin.Id, role.Id));
            await setup.SaveChangesAsync();

            var actor = new TenantContext();
            actor.InitializeSystem(admin.Id, true);
            var writes = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var scoped = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(actor, writes));
            await using var db = new IdentityDbContext(scoped.Options, actor);
            var service = new SystemPaymentCodeCatalogService(db, actor, writes);
            var now = DateTime.UtcNow;
            var input = new SystemPaymentCodeCatalogService.IssuePaymentCode("Offline sale", 5_000_000m,
                now.AddMinutes(-1), now.AddDays(1));
            Assert.Equal("payment_code_forbidden", (await service.IssueAsync(input, now, default)).Code);
            Assert.False((await service.ListAsync(default)).Ok);
            var http = new DefaultHttpContext();
            Assert.IsType<ForbidHttpResult>(await PlanCatalog.IssuePaymentCode(actor, db, http, writes, input, default));
            Assert.IsType<ForbidHttpResult>(await PlanCatalog.ListPaymentCodes(actor, db, http, writes, default));
            Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());

            setup.RolePermissions.Add(new RolePermission(master.Id, role.Id, permission.Id));
            await setup.SaveChangesAsync();
            Assert.Equal("invalid_payment_code_fields", (await service.IssueAsync(input with { Amount = 0m }, now, default)).Code);
            Assert.Equal("invalid_payment_code_fields", (await service.IssueAsync(input with { Amount = 1.5m }, now, default)).Code);
            Assert.Equal("invalid_payment_code_fields", (await service.IssueAsync(input with { EndsAtUtc = now.AddDays(-1) }, now, default)).Code);
            var first = Assert.IsType<Ok<SystemPaymentCodeCatalogService.IssueResult>>(
                await PlanCatalog.IssuePaymentCode(actor, db, http, writes, input, default)).Value!;
            var second = await service.IssueAsync(input, now, default);
            Assert.True(first.Ok, first.Code);
            Assert.True(second.Ok, second.Code);
            Assert.NotEqual(first.SecretCode, second.SecretCode);
            Assert.StartsWith("PAY-", first.SecretCode!);
            Assert.Equal(36, first.SecretCode!.Length);
            Assert.True(SystemPaymentCodeCatalogService.TryFingerprint(first.SecretCode, out var hash));
            Assert.True(SystemPaymentCodeCatalogService.TryFingerprint(first.SecretCode.ToLowerInvariant(), out var sameHash));
            Assert.Equal(hash, sameHash);
            Assert.False(SystemPaymentCodeCatalogService.TryFingerprint(CatalogCouponRules.GenerateCode(), out _));
            var stored = await setup.CatalogPaymentCodes.AsNoTracking().SingleAsync(x => x.Id == first.PaymentCode!.Id);
            Assert.Equal(hash, stored.CodeHash);
            Assert.NotEqual(first.SecretCode, stored.CodeHash);
            Assert.Equal(admin.Id, stored.CreatedBy);
            Assert.Equal(5_000_000m, stored.Amount);
            Assert.Equal("IRR", stored.Currency);
            Assert.Null(stored.RedeemedOrderId);
            Assert.Null(stored.RedeemedAtUtc);
            var list = await service.ListAsync(default);
            Assert.True(list.Ok);
            Assert.Equal(2, list.Items.Count);
            var listResponse = Assert.IsType<Ok<IReadOnlyList<SystemPaymentCodeCatalogService.PaymentCodeView>>>(
                await PlanCatalog.ListPaymentCodes(actor, db, http, writes, default));
            Assert.Equal(2, listResponse.Value!.Count);
            Assert.DoesNotContain(first.SecretCode, first.ToString());
            var listJson = System.Text.Json.JsonSerializer.Serialize(listResponse.Value);
            Assert.DoesNotContain(first.SecretCode, listJson);
            Assert.DoesNotContain(hash, listJson);
            Assert.Empty(await setup.CatalogDiscountCoupons.ToArrayAsync());
            Assert.Empty(await setup.TenantPlanOrders.IgnoreQueryFilters().ToArrayAsync());
            Assert.Empty(await setup.TenantSubscriptions.IgnoreQueryFilters().ToArrayAsync());

            Assert.True(Assert.IsType<Ok<SystemPaymentCodeCatalogService.DisableResult>>(
                await PlanCatalog.DisablePaymentCode(actor, db, http, writes, stored.Id, default)).Value!.Ok);
            Assert.Equal("payment_code_already_disabled", (await service.DisableAsync(stored.Id, default)).Code);
            Assert.False((await service.ListAsync(default)).Items.Single(x => x.Id == stored.Id).IsActive);

            // The database enforces hash uniqueness and all-or-nothing consumption evidence.
            await using (var invalid = new IdentityDbContext(options.Options, new TenantContext()))
            {
                invalid.CatalogPaymentCodes.Add(new CatalogPaymentCode
                {
                    Title = "Duplicate", Amount = 100m, CodeHash = hash, StartsAtUtc = now,
                    EndsAtUtc = now.AddDays(1)
                });
                await Assert.ThrowsAsync<DbUpdateException>(() => invalid.SaveChangesAsync());
            }
            await using (var invalid = new IdentityDbContext(options.Options, new TenantContext()))
            {
                var row = await invalid.CatalogPaymentCodes.SingleAsync(x => x.Id == second.PaymentCode!.Id);
                row.RedeemedAtUtc = now; // missing the required actual order link
                await Assert.ThrowsAsync<DbUpdateException>(() => invalid.SaveChangesAsync());
            }

            setup.UserPermissions.Add(new UserPermission
            {
                TenantId = master.Id, UserId = admin.Id, PermissionId = permission.Id, IsGranted = false
            });
            await setup.SaveChangesAsync();
            Assert.False((await service.ListAsync(default)).Ok);
            Assert.Equal("payment_code_forbidden", (await service.DisableAsync(second.PaymentCode!.Id, default)).Code);
        }
        finally
        {
            setup.ChangeTracker.Clear();
            await setup.Database.EnsureDeletedAsync();
        }
    }
}
