using Dapper;
using Infrastructure.Shared.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;

namespace Foundation.Database.Tests;

/// <summary>Same relational assertions on two real providers. Synthetic database only; never use production.</summary>
public sealed class ProviderContractTests
{
    [Fact]
    public async Task Shared_EF_and_Dapper_preserve_query_unique_and_rollback_behavior()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<ProbeContext>();
        database.ConfigureContext(options, "ProviderProbe", typeof(ProbeContext), typeof(ProbeContext).Assembly.FullName);
        await using var db = new ProbeContext(options.Options);

        try
        {
            // Isolated shared probe model, not application migrations.
            Assert.True(await db.Database.EnsureCreatedAsync());
            var id = Guid.NewGuid();
            db.Rows.Add(new ProbeRow { Id = id, Code = "sample", Amount = 12.34m });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Assert.Equal(12.34m, await db.Rows.AsNoTracking().Where(x => x.Code == "sample")
                .Select(x => x.Amount).SingleAsync());

            using var connection = database.CreateConnection();
            Assert.Equal(12.34m, await connection.QuerySingleAsync<decimal>(
                "SELECT amount FROM provider_probe WHERE id = @id", new { id }));

            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                var row = await db.Rows.SingleAsync(x => x.Id == id);
                row.Amount = 99.99m;
                await db.SaveChangesAsync();
                await transaction.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            Assert.Equal(12.34m, await connection.QuerySingleAsync<decimal>(
                "SELECT amount FROM provider_probe WHERE id = @id", new { id }));

            db.Rows.Add(new ProbeRow { Id = Guid.NewGuid(), Code = "sample", Amount = 1m });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            Assert.Equal(1, await db.Rows.CountAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task FileStorage_preserves_binary_data_and_rejects_stale_concurrency_token()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(options, "mediastorage", typeof(AppDbContext), typeof(MediaPostgreSqlContextFactory).Assembly.FullName);

        await using var db = new AppDbContext(options.Options);
        try
        {
            // Apply the committed provider-specific migrations, never EnsureCreated for the module.
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var id = Guid.NewGuid();
            var bytes = new byte[] { 0, 1, 200, 255 };
            var media = Media.Create(id, "fixture.bin", "application/octet-stream", bytes.Length, MediaType.File);
            media.AddBinary(MediaBinary.Create(Guid.NewGuid(), id, MediaVariantType.Original,
                "fixture.bin", "application/octet-stream", ".bin", bytes));
            db.Media.Add(media);
            await db.SaveChangesAsync();
            Assert.Equal(8, media.RowVersion.Length);
            var original = media.RowVersion.ToArray();
            Assert.Equal(bytes, await db.MediaBinaries.AsNoTracking().Where(x => x.MediaId == id)
                .Select(x => x.Data).SingleAsync());

            await using var rival = new AppDbContext(options.Options);
            var stale = await rival.Media.SingleAsync(x => x.Id == id);
            media.MarkProcessing();
            await db.SaveChangesAsync();
            Assert.False(original.SequenceEqual(media.RowVersion));
            stale.MarkFailed("stale");
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => rival.SaveChangesAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Identity_model_preserves_filtered_unique_main_branch_and_tenant_read_scope()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var tenantContext = new TenantContext();
        await using var db = new IdentityDbContext(options.Options, tenantContext);

        try
        {
            // Committed migrations include migration-only ledger objects.
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var first = new Tenant { Name = "First", Slug = "first", CreatedAt = DateTime.UtcNow };
            var second = new Tenant { Name = "Second", Slug = "second", CreatedAt = DateTime.UtcNow };
            db.Tenants.AddRange(first, second);
            await db.SaveChangesAsync();

            Branch BranchFor(Guid tenant, string name, bool main) => new()
            {
                TenantId = tenant, Name = name, City = "Test", Address = "Test",
                IsMain = main, CreatedAt = DateTime.UtcNow
            };

            db.Branches.AddRange(BranchFor(first.Id, "Main", true), BranchFor(first.Id, "Other 1", false),
                BranchFor(first.Id, "Other 2", false), BranchFor(second.Id, "Main", true));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            tenantContext.InitializeTenant(Guid.NewGuid(), first.Id, [first.Id], [first.Id], first.Id);
            Assert.Equal(3, await db.Branches.CountAsync());
            Assert.All(await db.Branches.AsNoTracking().ToListAsync(), branch => Assert.Equal(first.Id, branch.TenantId));

            db.Branches.Add(BranchFor(first.Id, "Duplicate Main", true));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            Assert.Equal(3, await db.Branches.CountAsync());
            await AssertAppendOnlyLedgers(database);
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Identity_initial_credentials_preserve_expiry_hash_uniqueness_reference_and_single_use()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            using var connection = database.CreateConnection();

            string Q(string identifier) => database.Provider == DatabaseProvider.PostgreSql
                ? $"\"{identifier}\"" : $"[{identifier}]";

            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var tenant = Guid.NewGuid();
            var target = Guid.NewGuid();
            var issuer = Guid.NewGuid();

            Dictionary<string, object> Common(Guid id, bool tenantScoped, DateTime expiry)
            {
                var values = new Dictionary<string, object>
                {
                    ["Id"] = id, ["TargetUserId"] = target,
                    ["CreatedAtUtc"] = now, ["ExpiresAtUtc"] = expiry
                };
                if (tenantScoped) values["TenantId"] = tenant;
                return values;
            }

            Task<int> Insert(string table, Dictionary<string, object> values)
            {
                var parameters = new DynamicParameters();
                foreach (var (key, value) in values)
                {
                    if (value is byte[] bytes)
                        parameters.Add(key, bytes, System.Data.DbType.Binary, size: bytes.Length);
                    else
                        parameters.Add(key, value);
                }
                return connection.ExecuteAsync(
                    $"INSERT INTO {Q(table)} ({string.Join(", ", values.Keys.Select(Q))}) " +
                    $"VALUES ({string.Join(", ", values.Keys.Select(k => "@" + k))})", parameters);
            }

            // Assert actual relational failures, not unrelated connection or SQL syntax errors.
            async Task Reject(Func<Task> operation, string pgCode, params int[] sqlCodes)
            {
                var ex = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(operation);
                if (database.Provider == DatabaseProvider.PostgreSql)
                    Assert.Equal(pgCode, Assert.IsType<PostgresException>(ex).SqlState);
                else
                    Assert.Contains(Assert.IsType<SqlException>(ex).Number, sqlCodes);
            }

            async Task AssertSingleUse(string table, Guid id)
            {
                // Storage-level compare-and-set contract; this does not certify the existing runtime writers.
                var sql = $"UPDATE {Q(table)} SET {Q("UsedAtUtc")} = @used " +
                    $"WHERE {Q("Id")} = @id AND {Q("UsedAtUtc")} IS NULL " +
                    $"AND {Q("RevokedAtUtc")} IS NULL AND {Q("ExpiresAtUtc")} > @used";
                async Task<int> Consume()
                {
                    using var rival = database.CreateConnection();
                    return await rival.ExecuteAsync(sql, new { id, used = now.AddMinutes(1) });
                }
                var outcomes = await Task.WhenAll(Consume(), Consume());
                Assert.Equal(new[] { 0, 1 }, outcomes.OrderBy(x => x).ToArray());
                Assert.Equal(0, await Consume());
                var persisted = await connection.QuerySingleAsync<DateTime>(
                    $"SELECT {Q("UsedAtUtc")} FROM {Q(table)} WHERE {Q("Id")} = @id", new { id });
                Assert.Equal(now.AddMinutes(1).Ticks, persisted.Ticks);
            }

            const string invitation = "TenantMemberInvitations";
            var inviteId = Guid.NewGuid();
            var invite = Common(inviteId, true, now.AddHours(1));
            invite["IssuedByUserId"] = issuer;
            invite["TokenHash"] = Enumerable.Repeat((byte)11, 32).ToArray();
            invite["RecipientEmailHash"] = Enumerable.Repeat((byte)12, 32).ToArray();
            Assert.Equal(1, await Insert(invitation, invite));
            var invalidInvite = new Dictionary<string, object>(invite) { ["Id"] = Guid.NewGuid() };
            await Reject(() => Insert(invitation, invalidInvite), "23505", 2601, 2627);
            invalidInvite["TokenHash"] = new byte[32];
            invalidInvite["ExpiresAtUtc"] = now;
            await Reject(() => Insert(invitation, invalidInvite), "23514", 547);
            invalidInvite["ExpiresAtUtc"] = now.AddHours(1);
            invalidInvite["RecipientEmailHash"] = new byte[33];
            await Reject(() => Insert(invitation, invalidInvite), "23514", 547);
            invalidInvite["RecipientEmailHash"] = new byte[32];
            invalidInvite["TokenHash"] = new byte[33];
            await Reject(() => Insert(invitation, invalidInvite), "23514", 547);
            await AssertSingleUse(invitation, inviteId);

            foreach (var (credentialTable, challengeTable, tenantScoped) in new[]
            {
                ("TenantMemberTemporaryCredentials", "TenantMemberFirstLoginChallenges", true),
                ("SystemAccountTemporaryCredentials", "SystemAccountFirstLoginChallenges", false)
            })
            {
                var credentialId = Guid.NewGuid();
                var credential = Common(credentialId, tenantScoped, now.AddHours(1));
                credential["IssuedByUserId"] = issuer;
                credential["PasswordHash"] = "synthetic-hash-fixture";
                Assert.Equal(1, await Insert(credentialTable, credential));
                Assert.Equal(0, await connection.QuerySingleAsync<int>(
                    $"SELECT {Q("FailedAttempts")} FROM {Q(credentialTable)} WHERE {Q("Id")} = @id",
                    new { id = credentialId }));
                var invalidCredential = new Dictionary<string, object>(credential)
                    { ["Id"] = Guid.NewGuid(), ["FailedAttempts"] = -1 };
                await Reject(() => Insert(credentialTable, invalidCredential), "23514", 547);
                invalidCredential["FailedAttempts"] = 0;
                invalidCredential["ExpiresAtUtc"] = now;
                await Reject(() => Insert(credentialTable, invalidCredential), "23514", 547);

                var challengeId = Guid.NewGuid();
                var challenge = Common(challengeId, tenantScoped, now.AddHours(1));
                challenge["TemporaryCredentialId"] = credentialId;
                challenge["TokenHash"] = Enumerable.Repeat((byte)20, 32).ToArray();
                Assert.Equal(1, await Insert(challengeTable, challenge));
                var invalidChallenge = new Dictionary<string, object>(challenge) { ["Id"] = Guid.NewGuid() };
                await Reject(() => Insert(challengeTable, invalidChallenge), "23505", 2601, 2627);
                invalidChallenge["TokenHash"] = new byte[32];
                invalidChallenge["TemporaryCredentialId"] = Guid.NewGuid();
                await Reject(() => Insert(challengeTable, invalidChallenge), "23503", 547);
                invalidChallenge["TemporaryCredentialId"] = credentialId;
                invalidChallenge["ExpiresAtUtc"] = now;
                await Reject(() => Insert(challengeTable, invalidChallenge), "23514", 547);
                invalidChallenge["ExpiresAtUtc"] = now.AddHours(1);
                invalidChallenge["TokenHash"] = new byte[33];
                await Reject(() => Insert(challengeTable, invalidChallenge), "23514", 547);
                await Reject(() => connection.ExecuteAsync(
                    $"DELETE FROM {Q(credentialTable)} WHERE {Q("Id")} = @id", new { id = credentialId }),
                    "23001", 547); // PostgreSQL ON DELETE RESTRICT, not NO ACTION.

                await AssertSingleUse(challengeTable, challengeId);
                await AssertSingleUse(credentialTable, credentialId);
            }
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Commercial_schema_preserves_catalog_immutability_orders_coupons_and_usage()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var tenant = new Tenant { Name = "Commercial", Slug = "commercial-test", CreatedAt = now };
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();

            using var connection = database.CreateConnection();
            string Q(string value) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{value}\"" : $"[{value}]";
            var actor = Guid.NewGuid();
            // All identifiers below are fixed test fixtures; every data value is parameterized.
            Dictionary<string, object> Row(Guid id) => new()
            {
                ["Id"] = id, ["CreatedBy"] = actor, ["CreatedAt"] = now
            };
            Task<int> Insert(string table, Dictionary<string, object> values)
            {
                var parameters = new DynamicParameters();
                foreach (var (key, value) in values) parameters.Add(key, value);
                return connection.ExecuteAsync(
                    $"INSERT INTO {Q(table)} ({string.Join(", ", values.Keys.Select(Q))}) " +
                    $"VALUES ({string.Join(", ", values.Keys.Select(k => "@" + k))})", parameters);
            }
            async Task Reject(Func<Task> operation, string pgCode, params int[] sqlCodes)
            {
                var ex = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(operation);
                if (database.Provider == DatabaseProvider.PostgreSql)
                    Assert.Equal(pgCode, Assert.IsType<PostgresException>(ex).SqlState);
                else
                    Assert.Contains(Assert.IsType<SqlException>(ex).Number, sqlCodes);
            }
            Task<int> Set(string table, string column, object value, Guid id) =>
                connection.ExecuteAsync($"UPDATE {Q(table)} SET {Q(column)} = @value WHERE {Q("Id")} = @id", new { value, id });
            Task<int> Delete(string table, Guid id) =>
                connection.ExecuteAsync($"DELETE FROM {Q(table)} WHERE {Q("Id")} = @id", new { id });

            var planId = Guid.NewGuid();
            var plan = Row(planId);
            plan["Code"] = "fixture"; plan["Name"] = "Fixture"; plan["IsActive"] = true; plan["SortOrder"] = 0;
            Assert.Equal(1, await Insert("CatalogPlans", plan));
            Dictionary<string, object> Version(Guid id, int number)
            {
                var row = Row(id);
                row["PlanId"] = planId; row["VersionNumber"] = number; row["Status"] = "Draft";
                row["DisplayTitle"] = "Fixture"; row["IsRecommended"] = false; row["DisplayOrder"] = 0;
                return row;
            }
            const string versions = "CatalogPlanVersions";
            var publishedId = Guid.NewGuid();
            var draftId = Guid.NewGuid();
            var direct = Version(Guid.NewGuid(), 3);
            direct["Status"] = "Published"; direct["PublishedAtUtc"] = now;
            direct["ContentFingerprint"] = new string('A', 64);
            await Reject(() => Insert(versions, direct), "P0001", 51021);
            Assert.Equal(1, await Insert(versions, Version(publishedId, 1)));
            Assert.Equal(1, await Insert(versions, Version(draftId, 2)));
            // A valid timestamp plus missing fingerprint isolates the publication trigger.
            await Reject(() => connection.ExecuteAsync(
                $"UPDATE {Q(versions)} SET {Q("Status")} = 'Published', {Q("PublishedAtUtc")} = @now WHERE {Q("Id")} = @publishedId",
                new { now, publishedId }), "P0001", 51023);

            var moduleId = Guid.NewGuid();
            var module = Row(moduleId);
            module["Code"] = "fixture"; module["Title"] = "Fixture"; module["SortOrder"] = 0; module["IsActive"] = true;
            await Insert("Modules", module);
            var capabilityId = Guid.NewGuid();
            var capability = Row(capabilityId);
            capability["Code"] = "fixture.feature"; capability["ModuleId"] = moduleId; capability["Title"] = "Feature";
            capability["Kind"] = "Feature"; capability["ValueKind"] = "Boolean"; capability["MergePolicy"] = "Override"; capability["IsActive"] = true;
            await Insert("CatalogCapabilityDefinitions", capability);

            Dictionary<string, object> Child(Guid id, Guid versionId)
            {
                var row = Row(id); row["PlanVersionId"] = versionId; return row;
            }
            var children = new List<(string Table, Dictionary<string, object> Values, int Error)>();
            var owned = Child(Guid.NewGuid(), publishedId); owned["ModuleId"] = moduleId;
            children.Add(("CatalogPlanVersionModules", owned, 51025));
            var feature = Child(Guid.NewGuid(), publishedId); feature["CapabilityDefinitionId"] = capabilityId;
            feature["BooleanValue"] = true; feature["IsUnlimited"] = false;
            children.Add(("CatalogPlanVersionCapabilityValues", feature, 51026));
            var price = Child(Guid.NewGuid(), publishedId); price["BillingCycle"] = "monthly";
            price["Currency"] = "IRR"; price["Amount"] = 123.45m; price["IsActive"] = true;
            children.Add(("CatalogPlanPriceOffers", price, 51027));
            var display = Child(Guid.NewGuid(), publishedId); display["Kind"] = "Benefit";
            display["Title"] = "Feature"; display["SortOrder"] = 0; display["IsHighlighted"] = false;
            children.Add(("CatalogPlanDisplayItems", display, 51028));
            foreach (var child in children)
                await Insert(child.Table, child.Values);
            var fingerprint = new string('B', 64);
            await connection.ExecuteAsync(
                $"UPDATE {Q(versions)} SET {Q("Status")} = 'Published', {Q("PublishedAtUtc")} = @now, " +
                $"{Q("ContentFingerprint")} = @fingerprint WHERE {Q("Id")} = @publishedId",
                new { now, fingerprint, publishedId });
            await Reject(() => Set(versions, "DisplayTitle", "Changed", publishedId), "P0001", 51022);
            await Reject(() => Delete(versions, publishedId), "P0001", 51022, 547);
            await Reject(() => Set("CatalogPlans", "Name", "Changed", planId), "P0001", 51024);
            Assert.Equal(1, await Set(versions, "DisplayTitle", "Draft still editable", draftId));
            foreach (var child in children)
            {
                var id = (Guid)child.Values["Id"];
                await Reject(() => Set(child.Table, "PlanVersionId", draftId, id), "P0001", child.Error);
                await Reject(() => Delete(child.Table, id), "P0001", child.Error);
                // Move a distinct editable draft child INTO a published owner.
                var draftChildId = Guid.NewGuid();
                var draftChild = new Dictionary<string, object>(child.Values)
                    { ["Id"] = draftChildId, ["PlanVersionId"] = draftId };
                if (child.Table == "CatalogPlanPriceOffers") draftChild["BillingCycle"] = "yearly";
                if (child.Table == "CatalogPlanVersionModules")
                {
                    var secondModuleId = Guid.NewGuid();
                    var secondModule = new Dictionary<string, object>(module)
                        { ["Id"] = secondModuleId, ["Code"] = "fixture-other" };
                    await Insert("Modules", secondModule);
                    draftChild["ModuleId"] = secondModuleId;
                }
                if (child.Table == "CatalogPlanVersionCapabilityValues")
                {
                    var secondCapabilityId = Guid.NewGuid();
                    var secondCapability = new Dictionary<string, object>(capability)
                        { ["Id"] = secondCapabilityId, ["Code"] = "fixture.other" };
                    await Insert("CatalogCapabilityDefinitions", secondCapability);
                    draftChild["CapabilityDefinitionId"] = secondCapabilityId;
                }
                var directChild = new Dictionary<string, object>(draftChild)
                    { ["Id"] = Guid.NewGuid(), ["PlanVersionId"] = publishedId };
                await Reject(() => Insert(child.Table, directChild), "P0001", child.Error);
                await Insert(child.Table, draftChild);
                await Reject(() => Set(child.Table, "PlanVersionId", publishedId, draftChildId),
                    "P0001", child.Error);
                Assert.Equal(1, await Delete(child.Table, draftChildId));
            }

            var orderId = Guid.NewGuid();
            var order = Row(orderId);
            order["TenantId"] = tenant.Id; order["PlanVersionId"] = publishedId; order["Status"] = "Settled";
            order["BillingCycle"] = "monthly"; order["Currency"] = "IRR";
            order["GrossAmount"] = 123.45m; order["DiscountAmount"] = 23.45m; order["NetAmount"] = 100m;
            order["QuotedAtUtc"] = now; order["SettledAtUtc"] = now; order["SettlementKind"] = "ExternalManual";
            order["SettlementReference"] = "synthetic"; order["IdempotencyKey"] = "order-fixture";
            Assert.Equal(1, await Insert("TenantPlanOrders", order));
            var invalidOrder = new Dictionary<string, object>(order) { ["Id"] = Guid.NewGuid() };
            await Reject(() => Insert("TenantPlanOrders", invalidOrder), "23505", 2601, 2627);
            invalidOrder["IdempotencyKey"] = "another-order"; invalidOrder["NetAmount"] = 99m;
            await Reject(() => Insert("TenantPlanOrders", invalidOrder), "23514", 547);
            Assert.Equal(100m, await connection.QuerySingleAsync<decimal>(
                $"SELECT {Q("NetAmount")} FROM {Q("TenantPlanOrders")} WHERE {Q("Id")} = @orderId", new { orderId }));

            var subscription = Row(Guid.NewGuid());
            subscription["TenantId"] = tenant.Id; subscription["PlanVersionId"] = publishedId; subscription["SourceOrderId"] = orderId;
            subscription["Status"] = "Active"; subscription["StartsAtUtc"] = now; subscription["EndsAtUtc"] = now.AddMonths(1);
            subscription["ActivatedAtUtc"] = now;
            await Insert("TenantSubscriptions", subscription);
            var secondOrder = new Dictionary<string, object>(order) { ["Id"] = Guid.NewGuid(), ["IdempotencyKey"] = "second-order" };
            await Insert("TenantPlanOrders", secondOrder);
            var secondSubscription = new Dictionary<string, object>(subscription)
                { ["Id"] = Guid.NewGuid(), ["SourceOrderId"] = secondOrder["Id"] };
            await Reject(() => Insert("TenantSubscriptions", secondSubscription), "23505", 2601, 2627);

            var couponId = Guid.NewGuid();
            var coupon = Row(couponId);
            coupon["CodeHash"] = new string('C', 64); coupon["Title"] = "Coupon"; coupon["Kind"] = "Percentage";
            coupon["Value"] = 20m; coupon["Currency"] = "IRR"; coupon["StartsAtUtc"] = now;
            coupon["EndsAtUtc"] = now.AddMonths(1); coupon["MaxUses"] = 5; coupon["MaxUsesPerTenant"] = 1; coupon["IsActive"] = true;
            await Insert("CatalogDiscountCoupons", coupon);
            var invalidCoupon = new Dictionary<string, object>(coupon)
                { ["Id"] = Guid.NewGuid(), ["CodeHash"] = new string('D', 64), ["Value"] = 101m };
            await Reject(() => Insert("CatalogDiscountCoupons", invalidCoupon), "23514", 547);
            var redemption = Row(Guid.NewGuid());
            redemption["TenantId"] = tenant.Id; redemption["CouponId"] = couponId; redemption["OrderId"] = orderId;
            redemption["DiscountAmount"] = 23.45m; redemption["RedeemedAtUtc"] = now;
            await Insert("CatalogCouponRedemptions", redemption);
            var duplicateRedemption = new Dictionary<string, object>(redemption) { ["Id"] = Guid.NewGuid() };
            await Reject(() => Insert("CatalogCouponRedemptions", duplicateRedemption), "23505", 2601, 2627);

            const string balances = "TenantUsageBalances";
            const string events = "TenantUsageEvents";
            var scope = new { tenantId = tenant.Id, code = "fixture.quota", start = now, end = now.AddMonths(1) };
            var predicate = $"{Q("TenantId")} = @tenantId AND {Q("CapabilityCode")} = @code AND {Q("PeriodStartUtc")} = @start";
            await connection.ExecuteAsync($"INSERT INTO {Q(balances)} ({Q("TenantId")}, {Q("CapabilityCode")}, " +
                $"{Q("PeriodStartUtc")}, {Q("PeriodEndUtc")}) VALUES (@tenantId, @code, @start, @end)", scope);

            // Two independent transactions contend for a balance with only five units available.
            // Test the relational atomic-update invariant, not the existing runtime T-SQL service.
            var update = $"UPDATE {Q(balances)} SET {Q("ConsumedUnits")} = {Q("ConsumedUnits")} + 3 " +
                $"WHERE {predicate} AND {Q("ConsumedUnits")} <= 2";
            var append = $"INSERT INTO {Q(events)} ({Q("TenantId")}, {Q("CapabilityCode")}, {Q("PeriodStartUtc")}, " +
                $"{Q("OperationKey")}, {Q("EventKind")}, {Q("Units")}, {Q("ActorUserId")}) " +
                "VALUES (@tenantId, @code, @start, @operation, 'Consume', 3, @actor)";
            async Task<int> Consume(string operation)
            {
                using var rival = database.CreateConnection();
                rival.Open();
                using var tx = rival.BeginTransaction();
                var count = await rival.ExecuteAsync(update, scope, tx);
                if (count == 1)
                    await rival.ExecuteAsync(append, new { scope.tenantId, scope.code, scope.start, operation, actor }, tx);
                tx.Commit();
                return count;
            }
            var outcomes = await Task.WhenAll(Consume("operation-1"), Consume("operation-2"));
            Assert.Equal(new[] { 0, 1 }, outcomes.OrderBy(x => x).ToArray());
            Assert.Equal(3L, await connection.QuerySingleAsync<long>(
                $"SELECT {Q("ConsumedUnits")} FROM {Q(balances)} WHERE {predicate}", scope));
            var operation = await connection.QuerySingleAsync<string>(
                $"SELECT {Q("OperationKey")} FROM {Q(events)} WHERE {predicate}", scope);
            await Reject(() => connection.ExecuteAsync(append,
                new { scope.tenantId, scope.code, scope.start, operation, actor }), "23505", 2601, 2627);
            await Reject(() => connection.ExecuteAsync(
                $"UPDATE {Q(events)} SET {Q("Units")} = 4 WHERE {predicate}", scope), "P0001", 51101);
            await Reject(() => connection.ExecuteAsync(
                $"DELETE FROM {Q(events)} WHERE {predicate}", scope), "P0001", 51101);
            Assert.Equal(1, await connection.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {Q(events)} WHERE {predicate}", scope));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static async Task AssertAppendOnlyLedgers(DatabaseConfiguration database)
    {
        // Fixed identifiers from historical migrations; only values are parameters.
        (string Table, string[] Columns)[] ledgers =
        [
            ("PlatformGrantAuditEntries", new[] { "Id", "TenantId", "ActorUserId", "Kind", "TargetId", "RelatedId", "Action" }),
            ("PlatformAccessDenialAuditEntries", new[] { "Id", "TenantId", "HttpMethod", "RouteTemplate", "Outcome" }),
            ("TenantRoleGrantAuditEntries", new[] { "Id", "TenantId", "ActorUserId", "RoleId", "PermissionId", "PermissionCode", "Action" }),
            ("TenantRoleChangeAuditEntries", new[] { "Id", "TenantId", "ActorUserId", "RoleId", "Action", "CurrentName", "CurrentActive" }),
            ("TenantMemberRoleAuditEntries", new[] { "Id", "TenantId", "ActorUserId", "TargetUserId", "RoleId", "RoleName", "Action" }),
            ("TenantMemberLifecycleAuditEntries", new[] { "Id", "TenantId", "ActorUserId", "TargetUserId", "Action" }),
            ("TenantGroupChangeAuditEntries", new[] { "Id", "TenantId", "ActorUserId", "GroupId", "Action", "CurrentName", "CurrentActive" }),
            ("TenantGroupMembershipAuditEntries", new[] { "Id", "TenantId", "ActorUserId", "GroupId", "TargetUserId", "Action" }),
            ("TenantGroupRoleAuditEntries", new[] { "Id", "TenantId", "ActorUserId", "GroupId", "RoleId", "RoleName", "Action" }),
            ("SystemAccountLifecycleAuditEntries", new[] { "Id", "ActorUserId", "TargetUserId", "Action" })
        ];
        string Quote(string identifier) => database.Provider == DatabaseProvider.PostgreSql
            ? $"\"{identifier}\"" : $"[{identifier}]";
        using var connection = database.CreateConnection();
        foreach (var ledger in ledgers)
        {
            var id = Guid.NewGuid();
            var parameters = new DynamicParameters();
            foreach (var column in ledger.Columns)
            {
                object value = column switch
                {
                    "Id" => id,
                    "CurrentActive" => true,
                    "Action" => ledger.Table == "SystemAccountLifecycleAuditEntries" ? "create_inactive" : "sample",
                    "HttpMethod" => "GET",
                    "Kind" or "PermissionCode" or "RoleName" or "CurrentName" or "RouteTemplate" or "Outcome" => "sample",
                    _ => Guid.NewGuid()
                };
                parameters.Add(column, value);
            }
            var table = Quote(ledger.Table);
            var columnList = string.Join(", ", ledger.Columns.Select(Quote));
            var valueList = string.Join(", ", ledger.Columns.Select(column => "@" + column));
            await connection.ExecuteAsync($"INSERT INTO {table} ({columnList}) VALUES ({valueList})", parameters);
            var key = Quote("Id");
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
                connection.ExecuteAsync($"UPDATE {table} SET {key} = {key} WHERE {key} = @id", new { id }));
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
                connection.ExecuteAsync($"DELETE FROM {table} WHERE {key} = @id", new { id }));
            Assert.Equal(1, await connection.QuerySingleAsync<int>(
                $"SELECT COUNT(*) FROM {table} WHERE {key} = @id", new { id }));
        }
    }

    private static DatabaseConfiguration CreateDisposableDatabase()
    {
        var provider = Environment.GetEnvironmentVariable("ERAMESH_PROVIDER_TEST_PROVIDER");
        var raw = Environment.GetEnvironmentVariable("ERAMESH_PROVIDER_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(raw) || provider is not ("SqlServer" or "PostgreSql"))
            throw new InvalidOperationException("Set the disposable provider test connection and provider.");

        var catalog = "eramesh_provider_" + Guid.NewGuid().ToString("N");
        string connectionString;
        if (provider == "SqlServer")
        {
            var sql = new SqlConnectionStringBuilder(raw);
            if (sql.DataSource is not ("127.0.0.1,1433" or "localhost,1433") ||
                !sql.InitialCatalog.Equals("master", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SQL Server probe requires disposable loopback master.");
            sql.InitialCatalog = catalog;
            connectionString = sql.ConnectionString;
        }
        else
        {
            var pg = new NpgsqlConnectionStringBuilder(raw);
            if (pg.Host is not ("127.0.0.1" or "localhost") || pg.Port != 5432 || pg.Database != "postgres")
                throw new InvalidOperationException("PostgreSQL probe requires disposable loopback postgres.");
            pg.Database = catalog;
            connectionString = pg.ConnectionString;
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = provider,
            ["ConnectionStrings:Application"] = connectionString
        }).Build();
        return DatabaseConfiguration.Read(config);
    }

    private sealed class ProbeRow
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public decimal Amount { get; set; }
    }

    private sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
    {
        public DbSet<ProbeRow> Rows => Set<ProbeRow>();
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var row = builder.Entity<ProbeRow>();
            row.ToTable("provider_probe");
            row.HasKey(x => x.Id);
            row.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            row.Property(x => x.Code).HasColumnName("code").HasMaxLength(40).IsRequired();
            row.HasIndex(x => x.Code).IsUnique();
            row.Property(x => x.Amount).HasColumnName("amount").HasPrecision(18, 2);
        }
    }
}
