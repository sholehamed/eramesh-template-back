using Dapper;
using Modules.System.Identity.Application.Features.Roles.Commands;
using Modules.System.Identity.Application.Features.Roles.Queries;
using Infrastructure.Shared.Persistence.Interceptors;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Web.Endpoints;
using Infrastructure.Shared.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using Microsoft.AspNetCore.Http;
using Modules.System.Identity.Web.Util;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence;
using System.Security.Claims;
using OpenIddict.Abstractions;
using Modules.System.Identity.Migrations.PostgreSql;

namespace Foundation.Database.Tests;

/// <summary>Same relational assertions on two real providers. Synthetic database only; never use production.</summary>
public sealed partial class ProviderContractTests
{
    private sealed class OperationalBranchProbe : Domain.Shared.Common.IMustHaveTenant, Domain.Shared.Common.IMustHaveBranch
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public Guid TenantId { get; set; }
        public Guid BranchId { get; set; }
    }

    private sealed class BranchPreferenceFixture : ITenantBranchPreference
    {
        public Guid? Value { get; set; }
        public Guid? Read() => Value;
        public void Write(Guid? branchId) => Value = branchId;
    }

    private sealed class RejectMainPromotion : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Branch>().Any(e =>
                    e.State == EntityState.Modified && e.Property(b => b.IsMain).IsModified && e.Entity.IsMain))
                throw new DbUpdateException("Synthetic failure during main branch promotion.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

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

    private static readonly ResourceContract[] Sources =
    [
        new("appointments", "bookings", ModuleProductClass.Commercial,
            ["APPOINTMENTS.READ", "APPOINTMENTS.CREATE"])
    ];

    private static readonly CapabilityContract[] Definitions =
    [
        new("appointments.monthly", "appointments", "bookings",
            CapabilityKind.PeriodQuota, CapabilityValueKind.Integer,
            CapabilityMergePolicy.Override, QuotaPeriodCadence.MonthlyAnniversary),
        new("appointments.unlimited", "appointments", "bookings",
            CapabilityKind.PeriodQuota, CapabilityValueKind.Integer,
            CapabilityMergePolicy.Override, QuotaPeriodCadence.SubscriptionTerm),
        new("appointments.no-cadence", "appointments", "bookings",
            CapabilityKind.PeriodQuota, CapabilityValueKind.Integer,
            CapabilityMergePolicy.Override),
        new("appointments.max-active", "appointments", "bookings",
            CapabilityKind.CountLimit, CapabilityValueKind.Integer,
            CapabilityMergePolicy.Override)
    ];

    private static TenantContext Context(Guid user, Guid tenant)
    {
        var current = new TenantContext();
        current.InitializeTenant(user, tenant, [tenant], [tenant], tenant);
        return current;
    }

    [Fact]
    public async Task Usage_service_and_projection_share_real_provider_contract()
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
            string Q(string value) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{value}\"" : $"[{value}]";
            var a = new Tenant { Name = "Usage A", Slug = "usage-a-" + Guid.NewGuid().ToString("N") };
            var b = new Tenant { Name = "Usage B", Slug = "usage-b-" + Guid.NewGuid().ToString("N") };
            var notSubscribed = new Tenant {
                Name = "Usage C", Slug = "usage-c-" + Guid.NewGuid().ToString("N") };
            var module = new Module("appointments", "Appointments", null, 0);
            var bookings = new Resource(module.Id, "bookings", "Bookings", null, 0);
            var plan = new CatalogPlan { Code = "usage-test", Name = "Usage Test" };
            var version = new CatalogPlanVersion {
                PlanId = plan.Id, VersionNumber = 1, DisplayTitle = "Usage Test", Status = "Draft" };
            var now = DateTime.UtcNow;
            // Deliberate six-digit fraction: exact for datetime2/timestamptz, not legacy datetime.
            now = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond + 1234560, DateTimeKind.Utc);
            var starts = now.AddDays(-2);
            var ends = now.AddMonths(2);

            db.Tenants.AddRange(a, b, notSubscribed);
            db.Modules.Add(module);
            db.Resources.Add(bookings);
            db.CatalogPlans.Add(plan);
            db.CatalogPlanVersions.Add(version);
            db.CatalogPlanVersionModules.Add(new CatalogPlanVersionModule
                { PlanVersionId = version.Id, ModuleId = module.Id });

            foreach (var definition in Definitions)
            {
                var entity = new CatalogCapabilityDefinition
                {
                    Code = definition.Code, Title = definition.Code,
                    ModuleId = module.Id, ResourceId = bookings.Id,
                    Kind = definition.Kind.ToString(),
                    ValueKind = definition.ValueKind.ToString(),
                    MergePolicy = definition.MergePolicy.ToString()
                };
                db.CatalogCapabilityDefinitions.Add(entity);
                db.CatalogPlanVersionCapabilityValues.Add(
                    new CatalogPlanVersionCapabilityValue
                    {
                        PlanVersionId = version.Id,
                        CapabilityDefinitionId = entity.Id,
                        IntegerValue = definition.Code switch
                        {
                            "appointments.monthly" => 5,
                            "appointments.max-active" => 2,
                            "appointments.no-cadence" => 9,
                            _ => null
                        },
                        IsUnlimited = definition.Code == "appointments.unlimited"
                    });
            }
            db.CatalogPlanPriceOffers.Add(new CatalogPlanPriceOffer
            {
                PlanVersionId = version.Id, BillingCycle = "monthly",
                Currency = "IRR", Amount = 200000
            });
            // Explicit UTC fixture audit fields: production audit conversion is a separate concern.
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added))
                if (entry.Metadata.FindProperty("CreatedAt") is not null)
                    entry.Property("CreatedAt").CurrentValue = now;
            await db.SaveChangesAsync();
            version.Status = "Published";
            version.PublishedAtUtc = now.AddDays(-5);
            version.ContentFingerprint = new string('d', 64);
            // Explicit UTC fixture audit fields: production audit conversion is a separate concern.
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added))
                if (entry.Metadata.FindProperty("CreatedAt") is not null)
                    entry.Property("CreatedAt").CurrentValue = now;
            await db.SaveChangesAsync();

            static User UserFor(Tenant tenant)
            {
                var id = Guid.NewGuid();
                return new User(id, tenant.Id, "meter-" + id.ToString("N"),
                    null, "Meter", "Tester", UserType.Tenant)
                {
                    PasswordHash = "test-only",
                    NormalizedUserName = "METER-" + id.ToString("N").ToUpperInvariant()
                };
            }
            var actorA = UserFor(a);
            var actorB = UserFor(b);
            db.Users.AddRange(actorA, actorB);

            foreach (var tenant in new[] { a, b })
            {
                var order = new TenantPlanOrder
                {
                    TenantId = tenant.Id, PlanVersionId = version.Id,
                    Status = "Settled", BillingCycle = "monthly", Currency = "IRR",
                    GrossAmount = 200000m, DiscountAmount = 0m, NetAmount = 200000m,
                    QuotedAtUtc = now.AddDays(-6),
                    SettledAtUtc = now.AddDays(-5),
                    SettlementKind = "ExternalManual",
                    SettlementReference = "test-reviewed-" + tenant.Id.ToString("N"),
                    IdempotencyKey = "meter-test-" + tenant.Id.ToString("N")
                };
                db.TenantPlanOrders.Add(order);
                db.TenantSubscriptions.Add(new TenantSubscription
                {
                    TenantId = tenant.Id, PlanVersionId = version.Id,
                    SourceOrderId = order.Id, Status = "Active",
                    StartsAtUtc = starts, EndsAtUtc = ends,
                    ActivatedAtUtc = now.AddDays(-4)
                });
            }
            // Explicit UTC fixture audit fields: production audit conversion is a separate concern.
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added))
                if (entry.Metadata.FindProperty("CreatedAt") is not null)
                    entry.Property("CreatedAt").CurrentValue = now;
            await db.SaveChangesAsync();

            var currentWindow = QuotaPeriodResolver.Resolve(
                starts, ends, now, QuotaPeriodCadence.MonthlyAnniversary)!;

            async Task<TenantUsageProjection> Read(Guid actor, Guid tenant)
            {
                var context = Context(actor, tenant);
                await using var scoped = new IdentityDbContext(options.Options, context);
                return await new TenantUsageProjectionReader(
                    scoped, context, Sources, Definitions).ReadCurrentAsync(DateTime.UtcNow);
            }

            var emptyA = await Read(actorA.Id, a.Id);
            Assert.Equal("Active", emptyA.Status);
            Assert.DoesNotContain(emptyA.Items, x => x.Code == "unregistered");
            var initial = Assert.Single(emptyA.Items,
                x => x.Code == "appointments.monthly");
            Assert.Equal("Measured", initial.State);
            Assert.Equal("0", initial.CurrentUsage);
            Assert.Equal("5", initial.Remaining);
            Assert.Equal(currentWindow.StartUtc, initial.PeriodStartUtc);
            Assert.Equal(currentWindow.EndUtc, initial.PeriodEndUtc);

            async Task<TenantUsageResult> Charge(Guid actor, Guid tenant,
                string key, long amount, string capability = "appointments.monthly")
            {
                var context = Context(actor, tenant);
                await using var scoped = new IdentityDbContext(options.Options, context);
                await using var tx = await scoped.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable);
                var interval = capability == "appointments.unlimited"
                    ? QuotaPeriodResolver.Resolve(starts, ends, DateTime.UtcNow,
                        QuotaPeriodCadence.SubscriptionTerm)!
                    : currentWindow;
                var result = await new TenantAtomicUsageService(scoped, context)
                    .ConsumeWithinTransactionAsync(
                        new("appointments", "bookings", "APPOINTMENTS.CREATE",
                            "APPOINTMENTS.BOOKINGS.CREATE", [capability]),
                        Definitions.Single(x => x.Code == capability),
                        capability == "appointments.unlimited"
                            ? new(capability, null, null, true, [])
                            : new(capability, null, 5, false, []),
                        interval.StartUtc, interval.EndUtc,
                        key, amount);
                if (result.Ok) await tx.CommitAsync();
                return result;
            }

            Assert.True((await Charge(actorA.Id, a.Id, "usage-a-request-001", 3)).Ok);
            Assert.True((await Charge(actorB.Id, b.Id, "usage-b-request-001", 1)).Ok);
            Assert.True((await Charge(actorA.Id, a.Id, "usage-a-unlimited-01", 7,
                "appointments.unlimited")).Ok);

            var replay = await Charge(actorA.Id, a.Id, "usage-a-request-001", 3);
            Assert.Equal("already_consumed", replay.Code);
            Assert.Equal("idempotency_conflict", (await Charge(actorA.Id, a.Id, "usage-a-request-001", 2)).Code);
            Assert.Equal("limit_exceeded", (await Charge(actorA.Id, a.Id, "usage-a-over-limit", 3)).Code);

            // The caller owns rollback of the complete business transaction.
            var rollbackContext = Context(actorA.Id, a.Id);
            await using (var scoped = new IdentityDbContext(options.Options, rollbackContext))
            {
                var service = new TenantAtomicUsageService(scoped, rollbackContext);
                var operation = new ResourceOperationContract("appointments", "bookings", "APPOINTMENTS.CREATE",
                    "APPOINTMENTS.BOOKINGS.CREATE", ["appointments.monthly"]);
                var definition = Definitions.Single(x => x.Code == "appointments.monthly");
                var allowance = new ResolvedCatalogCapability(definition.Code, null, 5, false, []);
                Assert.Equal("serializable_sql_transaction_required", (await service.ConsumeWithinTransactionAsync(
                    operation, definition, allowance, currentWindow.StartUtc, currentWindow.EndUtc, "rollback-charge", 1)).Code);
                await using var tx = await scoped.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                Assert.Equal("consumed", (await service.ConsumeWithinTransactionAsync(
                    operation, definition, allowance, currentWindow.StartUtc, currentWindow.EndUtc, "rollback-charge", 1)).Code);
                await tx.RollbackAsync();
            }
            Assert.Equal("3", Assert.Single((await Read(actorA.Id, a.Id)).Items,
                x => x.Code == "appointments.monthly").CurrentUsage);

            var aResult = await Read(actorA.Id, a.Id);
            var am = Assert.Single(aResult.Items, x => x.Code == "appointments.monthly");
            Assert.Equal("3", am.CurrentUsage);
            Assert.Equal("2", am.Remaining);
            Assert.False(am.IsUnlimited);
            var au = Assert.Single(aResult.Items, x => x.Code == "appointments.unlimited");
            Assert.Equal("7", au.CurrentUsage);
            Assert.True(au.IsUnlimited);
            Assert.Null(au.Limit);
            Assert.Null(au.Remaining);
            var count = Assert.Single(aResult.Items, x => x.Code == "appointments.max-active");
            Assert.Equal("DomainCountUnavailable", count.State);
            Assert.Equal("2", count.Limit);
            Assert.Null(count.CurrentUsage);
            Assert.Null(count.Remaining);
            var noCadence = Assert.Single(aResult.Items, x => x.Code == "appointments.no-cadence");
            Assert.Equal("PeriodNotConfigured", noCadence.State);
            Assert.Null(noCadence.CurrentUsage);
            Assert.Null(noCadence.PeriodStartUtc);

            var bResult = await Read(actorB.Id, b.Id);
            Assert.Equal("1", Assert.Single(bResult.Items,
                x => x.Code == "appointments.monthly").CurrentUsage);
            // In PostgreSQL SERIALIZABLE, waiting on an advisory lock does
            // not refresh the original snapshot. Retry the WHOLE transaction
            // on serialization/deadlock errors, never just a meter statement.
            async Task<TenantUsageResult> Compete(string key)
            {
                for (var attempt = 0; ; attempt++)
                {
                    try { return await Charge(actorB.Id, b.Id, key, 4); }
                    catch (PostgresException ex) when (attempt < 4 && (ex.SqlState is "40001" or "40P01"))
                    { await Task.Delay(20 * (attempt + 1)); }
                    catch (SqlException ex) when (attempt < 4 && ex.Number == 1205)
                    { await Task.Delay(20 * (attempt + 1)); }
                }
            }

            var contenders = await Task.WhenAll(
                Task.Run(() => Compete("usage-b-race-01")), Task.Run(() => Compete("usage-b-race-02")));
            Assert.Single(contenders, x => x.Ok);
            Assert.Single(contenders, x => x.Code == "limit_exceeded");
            Assert.Equal("5", Assert.Single((await Read(actorB.Id, b.Id)).Items,
                x => x.Code == "appointments.monthly").CurrentUsage);

            // CountLimit reads an authoritative table in the caller's transaction.
            var countContext = Context(actorA.Id, a.Id);
            await using (var scoped = new IdentityDbContext(options.Options, countContext))
            {
                var countDefinition = Definitions.Single(x => x.Code == "appointments.max-active");
                var countOperation = new ResourceOperationContract("appointments", "bookings", "APPOINTMENTS.CREATE",
                    "APPOINTMENTS.BOOKINGS.CREATE", [countDefinition.Code]);
                var allowance = new ResolvedCatalogCapability(countDefinition.Code, null, 1, false, []);
                var service = new TenantAtomicUsageService(scoped, countContext);
                await using (var tx = await scoped.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
                {
                    var first = await service.CheckCountWithinTransactionAsync(countOperation, countDefinition, allowance, 1,
                        ct => scoped.Branches.LongCountAsync(ct));
                    Assert.True(first.Ok, first.Code);
                    scoped.Branches.Add(new Branch { TenantId = a.Id, Name = "Usage branch", City = "Test",
                        Address = "Test", IsMain = true, CreatedAt = now });
                    await scoped.SaveChangesAsync();
                    await tx.CommitAsync();
                }
                await using (var tx = await scoped.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
                {
                    Assert.Equal("limit_exceeded", (await service.CheckCountWithinTransactionAsync(
                        countOperation, countDefinition, allowance, 1, ct => scoped.Branches.LongCountAsync(ct))).Code);
                    await tx.RollbackAsync();
                }
            }

            var cContext = Context(Guid.NewGuid(), notSubscribed.Id);
            await using (var scoped = new IdentityDbContext(options.Options, cContext))
            {
                var unavailable = await new TenantUsageProjectionReader(
                    scoped, cContext, Sources, Definitions).ReadCurrentAsync(now);
                Assert.Equal("NotSubscribed", unavailable.Status);
                Assert.Empty(unavailable.Items);
            }

            var reverseContext = Context(actorA.Id, a.Id);
            await using (var scoped = new IdentityDbContext(options.Options, reverseContext))
            {
                var service = new TenantAtomicUsageService(scoped, reverseContext);
                await using (var tx = await scoped.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
                {
                    Assert.Equal("reversed", (await service.ReverseWithinTransactionAsync(
                        "appointments.monthly", currentWindow.StartUtc, "usage-a-request-001")).Code);
                    await tx.CommitAsync();
                }
                await using (var tx = await scoped.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
                {
                    Assert.Equal("already_reversed", (await service.ReverseWithinTransactionAsync(
                        "appointments.monthly", currentWindow.StartUtc, "usage-a-request-001")).Code);
                    await tx.CommitAsync();
                }
            }
            Assert.Equal("already_reversed", (await Charge(actorA.Id, a.Id, "usage-a-request-001", 3)).Code);
            Assert.Equal("0", Assert.Single((await Read(actorA.Id, a.Id)).Items,
                x => x.Code == "appointments.monthly").CurrentUsage);

            // Any mismatched period definition is not reported as "0 used".
            using (var connection = database.CreateConnection())
            {
                // Dapper's inferred SqlClient DateTime uses legacy datetime precision.
                // Match the exact persisted period key, as the real adapter does.
                var timestampType = database.Provider == DatabaseProvider.SqlServer
                    ? System.Data.DbType.DateTime2 : System.Data.DbType.DateTime;
                var parameters = new DynamicParameters();
                parameters.Add("end", currentWindow.EndUtc.AddMinutes(1), timestampType);
                parameters.Add("start", currentWindow.StartUtc, timestampType);
                parameters.Add("tenant", a.Id, System.Data.DbType.Guid);
                parameters.Add("code", "appointments.monthly", System.Data.DbType.String, size: 150);
                Assert.Equal(1, await connection.ExecuteAsync(
                    $"UPDATE {Q("TenantUsageBalances")} SET {Q("PeriodEndUtc")}=@end " +
                    $"WHERE {Q("TenantId")}=@tenant AND {Q("CapabilityCode")}=@code AND {Q("PeriodStartUtc")}=@start",
                    parameters));
            }
            var conflicted = await Read(actorA.Id, a.Id);
            var item = Assert.Single(conflicted.Items,
                x => x.Code == "appointments.monthly");
            Assert.Equal("PeriodConflict", item.State);
            Assert.Null(item.CurrentUsage);
            Assert.Null(item.Remaining);

            // Deleting the deployed code-owned Commercial manifest makes even
            // previously settled license data unavailable to the projection.
            var contextA = Context(actorA.Id, a.Id);
            await using var production = new IdentityDbContext(options.Options, contextA);
            var closed = await new TenantUsageProjectionReader(
                production, contextA).ReadCurrentAsync(now);
            Assert.NotEqual("Active", closed.Status);
            Assert.Empty(closed.Items);
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Identity_audit_services_keep_transactions_tenant_scope_and_stable_pages()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await db.Database.MigrateAsync();
            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var first = new Tenant { Name = "First audit", Slug = "audit-first", CreatedAt = now };
            var second = new Tenant { Name = "Second audit", Slug = "audit-second", CreatedAt = now };
            db.Tenants.AddRange(first, second);
            User CreateUser(Guid tenantId, string name) =>
                new(Guid.NewGuid(), tenantId, name, null, "Audit", "Fixture", UserType.Tenant)
                { NormalizedUserName = name.ToUpperInvariant(), PasswordHash = "synthetic-hash", CreatedAt = now };
            var local = CreateUser(first.Id, "local-auditor");
            var foreign = CreateUser(second.Id, "foreign-private-name");
            db.Users.AddRange(local, foreign);
            var group = new Group { TenantId = first.Id, Name = "Staff", NormalizedName = "STAFF", CreatedAt = now };
            var role = new Role(first.Id, "Scheduler", null) { Scope = RoleScope.Tenant, CreatedAt = now };
            var owner = new Role(first.Id, "Owner", null) { Scope = RoleScope.Tenant, CreatedAt = now };
            db.Groups.Add(group);
            db.Roles.AddRange(role, owner);
            db.UserGroups.Add(new UserGroup { TenantId = first.Id, UserId = local.Id, GroupId = group.Id, CreatedAt = now });
            db.GroupRoles.Add(new GroupRole { TenantId = first.Id, RoleId = role.Id, GroupId = group.Id, CreatedAt = now });
            db.UserRoles.Add(new UserRole(first.Id, local.Id, owner.Id) { CreatedAt = now });
            await db.SaveChangesAsync();

            string Q(string value) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{value}\"" : $"[{value}]";
            using var connection = database.CreateConnection();
            Task<int> Insert(string table, Dictionary<string, object> values)
            {
                var parameters = new DynamicParameters();
                foreach (var (key, value) in values) parameters.Add(key, value);
                return connection.ExecuteAsync(
                    $"INSERT INTO {Q(table)} ({string.Join(", ", values.Keys.Select(Q))}) " +
                    $"VALUES ({string.Join(", ", values.Keys.Select(k => "@" + k))})", parameters);
            }
            Dictionary<string, object> Event(Guid id, Guid tenant, Guid actor, string action) => new()
            {
                ["Id"] = id, ["TenantId"] = tenant, ["ActorUserId"] = actor,
                ["Action"] = action, ["OccurredAtUtc"] = now
            };

            var expected = new List<Guid>();
            for (var i = 0; i < 21; i++)
            {
                var id = Guid.NewGuid();
                var row = Event(id, first.Id, local.Id, "reactivated");
                row["TargetUserId"] = local.Id;
                await Insert("TenantMemberLifecycleAuditEntries", row);
                expected.Add(id);
            }
            var crossId = Guid.NewGuid();
            var cross = Event(crossId, first.Id, foreign.Id, "grant");
            cross["TargetUserId"] = foreign.Id; cross["RoleId"] = role.Id; cross["RoleName"] = "Scheduler";
            await Insert("TenantMemberRoleAuditEntries", cross);
            expected.Add(crossId);
            var hidden = Event(Guid.NewGuid(), second.Id, foreign.Id, "suspended");
            hidden["TargetUserId"] = foreign.Id;
            await Insert("TenantMemberLifecycleAuditEntries", hidden);

            var firstPage = await TenantMemberAuditReader.ReadAsync(db, first.Id, 1, null);
            var nextPage = await TenantMemberAuditReader.ReadAsync(db, first.Id, 2, null);
            Assert.True(firstPage.HasNext);
            Assert.False(nextPage.HasNext);
            Assert.Equal(20, firstPage.Items.Count);
            Assert.Equal(2, nextPage.Items.Count);
            var entries = firstPage.Items.Concat(nextPage.Items).ToArray();
            Assert.Equal(expected.OrderByDescending(x => x.ToString("D"), StringComparer.Ordinal).ToArray(),
                entries.Select(x => x.Id).ToArray());
            Assert.All(entries, x => Assert.Equal(DateTimeKind.Utc, x.OccurredAtUtc.Kind));
            var crossEntry = Assert.Single(entries, x => x.Id == crossId);
            Assert.Null(crossEntry.ActorUserName);
            Assert.Null(crossEntry.TargetUserName);
            Assert.Equal("member_role", crossEntry.Category);
            Assert.All(entries.Where(x => x.Id != crossId), x => Assert.Equal(local.UserName, x.ActorUserName));
            var filtered = await TenantMemberAuditReader.ReadAsync(db, first.Id, 1, foreign.Id);
            Assert.Equal(crossId, Assert.Single(filtered.Items).Id);
            var foreignPage = await TenantMemberAuditReader.ReadAsync(db, second.Id, 1, null);
            Assert.Equal((Guid)hidden["Id"], Assert.Single(foreignPage.Items).Id);

            var change = Event(Guid.NewGuid(), first.Id, local.Id, "updated");
            change["GroupId"] = group.Id; change["CurrentName"] = "Staff"; change["CurrentActive"] = true;
            await Insert("TenantGroupChangeAuditEntries", change);
            var membership = Event(Guid.NewGuid(), first.Id, foreign.Id, "revoke");
            membership["GroupId"] = group.Id; membership["TargetUserId"] = foreign.Id;
            await Insert("TenantGroupMembershipAuditEntries", membership);
            var groupRole = Event(Guid.NewGuid(), first.Id, local.Id, "grant");
            groupRole["GroupId"] = group.Id; groupRole["RoleId"] = role.Id; groupRole["RoleName"] = role.Name;
            await Insert("TenantGroupRoleAuditEntries", groupRole);
            var foreignGroup = new Dictionary<string, object>(change)
                { ["Id"] = Guid.NewGuid(), ["TenantId"] = second.Id, ["ActorUserId"] = foreign.Id };
            await Insert("TenantGroupChangeAuditEntries", foreignGroup);
            var groupPage = await TenantGroupSecurityAuditReader.ReadAsync(db, first.Id, group.Id, group.Name, 1);
            Assert.Equal(3, groupPage.Items.Count);
            Assert.Equal(new[] { "group", "group_member", "group_role" },
                groupPage.Items.Select(x => x.Category).OrderBy(x => x, StringComparer.Ordinal).ToArray());
            var member = Assert.Single(groupPage.Items, x => x.Category == "group_member");
            Assert.Null(member.ActorUserName);
            Assert.Null(member.TargetUserName);
            Assert.Equal(new TenantGroupSecurityAuditReader.Integrity(1, 1, 1, 0, 0, 1, 0), groupPage.Integrity);
            Assert.Empty((await TenantGroupSecurityAuditReader.ReadAsync(db, first.Id, Guid.NewGuid(), "Missing", 1)).Items);

            var roleEventIds = new List<Guid> { crossId, (Guid)groupRole["Id"] };
            for (var i = 0; i < 21; i++)
            {
                var eventId = Guid.NewGuid();
                var roleChange = Event(eventId, first.Id, local.Id, "update");
                roleChange["RoleId"] = role.Id;
                roleChange["CurrentName"] = "Scheduler";
                roleChange["CurrentActive"] = true;
                await Insert("TenantRoleChangeAuditEntries", roleChange);
                roleEventIds.Add(eventId);
            }
            var foreignRoleChange = Event(Guid.NewGuid(), second.Id, foreign.Id, "update");
            foreignRoleChange["RoleId"] = role.Id;
            foreignRoleChange["CurrentName"] = "Foreign private role history";
            foreignRoleChange["CurrentActive"] = true;
            await Insert("TenantRoleChangeAuditEntries", foreignRoleChange);
            var differentRoleChange = Event(Guid.NewGuid(), first.Id, local.Id, "update");
            differentRoleChange["RoleId"] = owner.Id;
            differentRoleChange["CurrentName"] = "Owner";
            differentRoleChange["CurrentActive"] = true;
            await Insert("TenantRoleChangeAuditEntries", differentRoleChange);
            var roleFirst = await TenantRoleSecurityAuditReader.ReadAsync(db, first.Id, role.Id, role.Name, 1);
            var roleNext = await TenantRoleSecurityAuditReader.ReadAsync(db, first.Id, role.Id, role.Name, 2);
            Assert.True(roleFirst.HasNext);
            Assert.False(roleNext.HasNext);
            Assert.Equal(20, roleFirst.Items.Count);
            Assert.Equal(3, roleNext.Items.Count);
            var roleEvents = roleFirst.Items.Concat(roleNext.Items).ToArray();
            Assert.Equal(roleEventIds.OrderByDescending(x => x.ToString("D"), StringComparer.Ordinal).ToArray(),
                roleEvents.Select(x => x.Id).ToArray());
            Assert.All(roleEvents, entry => Assert.Equal(DateTimeKind.Utc, entry.OccurredAtUtc.Kind));
            var roleCross = Assert.Single(roleEvents, entry => entry.Id == crossId);
            Assert.Null(roleCross.ActorUserName);
            Assert.Null(roleCross.TargetUserName);
            Assert.Equal(group.Name, Assert.Single(roleEvents, entry => entry.Category == "group_role").GroupName);

            // The grant ledger follows the caller's transaction; access denials
            // use an independently committed connection, never the request DbContext.
            var platformActor = Guid.NewGuid();
            var target = Guid.NewGuid();
            var related = Guid.NewGuid();
            var route = "/api/platform/fixture/{id}";
            Microsoft.AspNetCore.Http.DefaultHttpContext Request(bool authenticated)
            {
                var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
                http.Request.Method = "GET";
                http.Request.Path = "/api/platform/fixture/private-id";
                http.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?secret=never-store");
                http.SetEndpoint(new Microsoft.AspNetCore.Routing.RouteEndpoint(
                    _ => Task.CompletedTask,
                    Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse(route), 0,
                    Microsoft.AspNetCore.Http.EndpointMetadataCollection.Empty, "Fixture"));
                if (authenticated)
                    http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    [
                        new System.Security.Claims.Claim("account_type", "system"),
                        new System.Security.Claims.Claim(OpenIddict.Abstractions.OpenIddictConstants.Claims.Subject, platformActor.ToString())
                    ], "test"));
                return http;
            }

            using var factory = database.CreateConnection();
            var denial = new PlatformAccessDenialAudit(factory);
            await Assert.ThrowsAsync<InvalidOperationException>(() => PlatformGrantAuditWriter.RecordAsync(db,
                platformActor, "UserRole", target, related, "grant", null, true, default));
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                await PlatformGrantAuditWriter.RecordAsync(db, platformActor, "UserRole", target, related, "grant", null, true, default);
                await denial.RecordAsync(Request(false), true, default);
                await tx.RollbackAsync();
            }
            Assert.Equal(0, await connection.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {Q("PlatformGrantAuditEntries")}"));
            Assert.Equal(1, await connection.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {Q("PlatformAccessDenialAuditEntries")}"));
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                await PlatformGrantAuditWriter.RecordAsync(db, platformActor, "UserRole", target, related, "grant", null, true, default);
                await tx.CommitAsync();
            }
            await denial.RecordAsync(Request(true), false, default);
            Assert.Equal(1, await connection.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {Q("PlatformGrantAuditEntries")} WHERE {Q("PreviousGrant")} IS NULL"));
            var challengeActor = await connection.QuerySingleAsync<Guid?>(
                $"SELECT {Q("ActorUserId")} FROM {Q("PlatformAccessDenialAuditEntries")} WHERE {Q("Outcome")} = 'challenge'");
            Assert.Null(challengeActor);
            var recordedActor = await connection.QuerySingleAsync<Guid>(
                $"SELECT {Q("ActorUserId")} FROM {Q("PlatformAccessDenialAuditEntries")} WHERE {Q("Outcome")} = 'forbidden'");
            Assert.Equal(platformActor, recordedActor);
            Assert.Equal(2, await connection.QuerySingleAsync<int>(
                $"SELECT COUNT(*) FROM {Q("PlatformAccessDenialAuditEntries")} WHERE {Q("RouteTemplate")} = @route", new { route }));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }


    [Fact]
    public async Task Identity_real_tenant_security_writers_preserve_versions_grants_and_audits()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var own = new Tenant(Guid.NewGuid(), null, "Owner workspace", "security-own", "own.test") { IsActive = true };
        var other = new Tenant(Guid.NewGuid(), null, "Other workspace", "security-other", "other.test") { IsActive = true };
        var actor = new User(Guid.NewGuid(), own.Id, "owner", "owner@example.test", "Test", "Owner", UserType.Tenant)
        { IsActive = true, NormalizedUserName = "OWNER", NormalizedEmail = "OWNER@EXAMPLE.TEST", PasswordHash = "fixture" };
        var member = new User(Guid.NewGuid(), own.Id, "member", "member@example.test", "Test", "Member", UserType.Tenant)
        { IsActive = true, NormalizedUserName = "MEMBER", NormalizedEmail = "MEMBER@EXAMPLE.TEST", PasswordHash = "fixture" };
        var ownerRole = new Role(own.Id, "Owner", null) { Scope = RoleScope.Tenant };
        var foreignRole = new Role(other.Id, "Foreign", null) { Scope = RoleScope.Tenant };
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(actor.Id, own.Id)));
        await using var setup = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.AddRange(own, other);
            setup.Users.AddRange(actor, member);
            setup.Roles.AddRange(ownerRole, foreignRole);
            setup.UserRoles.Add(new UserRole(own.Id, actor.Id, ownerRole.Id));
            await setup.SaveChangesAsync();
            var catalog = new TenantPermissionCatalogSync(setup);
            var preview = await catalog.PreviewAsync();
            Assert.True(preview.CanApply);
            await catalog.ApplyAsync(preview.Fingerprint);
            var current = new TenantContext();
            current.InitializeTenant(actor.Id, own.Id, [own.Id], [own.Id], own.Id);
            var scope = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var scopedOptions = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(current, scope));
            await using var db = new IdentityDbContext(scopedOptions.Options, current);

            var createdBranch = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.WorkspaceBranchDto>>(
                await TenantWorkspace.CreateBranch(current, db, new DefaultHttpContext(),
                    new("North", "City", "Address", null), default)).Value!;
            var branchDetail = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.WorkspaceBranchDto>>(
                await TenantWorkspace.GetBranch(current, db, new DefaultHttpContext(), createdBranch.Id, default)).Value!;
            Assert.Equal(8, Convert.FromBase64String(branchDetail.Version!).Length);
            var foreignBranch = new Branch { TenantId = other.Id, Name = "Foreign", City = "City", Address = "Secret", IsMain = true };
            setup.Branches.Add(foreignBranch);
            await setup.SaveChangesAsync();
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetBranch(current, db, new DefaultHttpContext(), foreignBranch.Id, default)).StatusCode);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.UpdateBranch(current, db, new DefaultHttpContext(), foreignBranch.Id,
                    new("Attack", "City", "Address", null, branchDetail.Version), default)).StatusCode);
            // Exercise the real provider's search translation, escaped substrings,
            // tenant filtering and SQL-side page/count contract.
            for (var i = 0; i < 12; i++)
                db.Branches.Add(new Branch { TenantId = own.Id, Name = $"Page {i:D2}", City = "تهران",
                    Address = i == 0 ? "Unit 100%" : "Street", IsMain = i == 11 });
            await db.SaveChangesAsync();
            var firstBranchPage = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceBranchDto>>>(
                await TenantWorkspace.GetBranchPage(current, db, new DefaultHttpContext(), search: "page")).Value!;
            Assert.Equal(12, firstBranchPage.TotalCount);
            Assert.Equal(10, firstBranchPage.Items.Count);
            Assert.True(firstBranchPage.Items[0].IsMain);
            var lastBranchPage = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceBranchDto>>>(
                await TenantWorkspace.GetBranchPage(current, db, new DefaultHttpContext(), page: 9, search: "تهران")).Value!;
            Assert.Equal(2, lastBranchPage.Page);
            Assert.Equal(2, lastBranchPage.Items.Count);
            Assert.Empty(firstBranchPage.Items.Select(x => x.Id).Intersect(lastBranchPage.Items.Select(x => x.Id)));
            var literalBranchPage = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceBranchDto>>>(
                await TenantWorkspace.GetBranchPage(current, db, new DefaultHttpContext(), search: "%")).Value!;
            Assert.Equal("Page 00", Assert.Single(literalBranchPage.Items).Name);
            var foreignBranchPage = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceBranchDto>>>(
                await TenantWorkspace.GetBranchPage(current, db, new DefaultHttpContext(), search: "Foreign")).Value!;
            Assert.Empty(foreignBranchPage.Items);
            Assert.Equal(0, foreignBranchPage.TotalCount);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetBranchPage(current, db, new DefaultHttpContext(), pageSize: 100)).StatusCode);

            var newMainId = literalBranchPage.Items.Single().Id;
            var previewMain = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMainBranchWriter.Preview>>(
                await TenantWorkspace.GetMainBranchChange(current, db, new DefaultHttpContext(), newMainId, default)).Value!;
            Assert.Equal("Page 11", previewMain.CurrentMain.Name);
            Assert.Equal("Page 00", previewMain.Target.Name);
            var mainChange = new TenantMainBranchWriter.ChangeRequest(previewMain.CurrentMain.Id,
                previewMain.CurrentMain.Version, previewMain.Target.Version);
            var mainAction = await setup.Permissions.SingleAsync(x => x.Code == TenantWorkspacePermissionCatalog.BranchesChangeMain);
            var delegatedMain = new UserPermission { TenantId = own.Id, UserId = member.Id, PermissionId = mainAction.Id, IsGranted = true };
            var denyOwnerMain = new UserPermission { TenantId = own.Id, UserId = actor.Id, PermissionId = mainAction.Id, IsGranted = false };
            setup.UserPermissions.AddRange(delegatedMain, denyOwnerMain);
            await setup.SaveChangesAsync();
            var ordinaryActor = new TenantContext();
            ordinaryActor.InitializeTenant(member.Id, own.Id, [own.Id], [own.Id], own.Id);
            Assert.False(await TenantMainBranchWriter.CanWriteAsync(ordinaryActor, db, default));
            Assert.False(await TenantMainBranchWriter.CanWriteAsync(current, db, default));
            setup.UserPermissions.RemoveRange(delegatedMain, denyOwnerMain);
            await setup.SaveChangesAsync();
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetMainBranchChange(current, db, new DefaultHttpContext(), foreignBranch.Id, default)).StatusCode);
            var readOnly = new TenantContext();
            readOnly.InitializeTenant(actor.Id, own.Id, [own.Id], [], own.Id);
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeMainBranch(readOnly, db, new DefaultHttpContext(), newMainId, mainChange, default)).StatusCode);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeMainBranch(current, db, new DefaultHttpContext(), newMainId,
                    mainChange with { ExpectedTargetVersion = "AAAAAAAAAAA=" }, default)).StatusCode);

            // A failure in the promotion SaveChanges must roll back demotion.
            var failingOptions = new DbContextOptionsBuilder<IdentityDbContext>(scopedOptions.Options)
                .AddInterceptors(new RejectMainPromotion()).Options;
            await using (var failingDb = new IdentityDbContext(failingOptions, current))
            {
                Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                    await TenantWorkspace.ChangeMainBranch(current, failingDb, new DefaultHttpContext(), newMainId, mainChange, default)).StatusCode);
            }
            Assert.Equal(previewMain.CurrentMain.Id, await db.Branches.AsNoTracking().Where(x => x.IsMain).Select(x => x.Id).SingleAsync());
            var mainChanged = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMainBranchWriter.BranchSnapshot>>(
                await TenantWorkspace.ChangeMainBranch(current, db, new DefaultHttpContext(), newMainId, mainChange, default)).Value!;
            Assert.Equal(newMainId, mainChanged.Id);
            Assert.NotEqual(previewMain.Target.Version, mainChanged.Version);
            Assert.Equal(newMainId, await db.Branches.AsNoTracking().Where(x => x.IsMain).Select(x => x.Id).SingleAsync());
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeMainBranch(current, db, new DefaultHttpContext(), newMainId, mainChange, default)).StatusCode);

            var preference = new BranchPreferenceFixture();
            var memberHttp = new DefaultHttpContext();
            memberHttp.Features.Set<ITenantBranchPreference>(preference);
            var zero = (await TenantBranchContextReader.ReadAsync(ordinaryActor, db, newMainId, default))!;
            Assert.Empty(zero.Items);
            Assert.Null(zero.SelectedBranchId);
            // Headers are not grants; no operational scope without live assignment.
            memberHttp.Request.Headers["X-Branch-Id"] = newMainId.ToString();
            Assert.Null(await TenantOperationalBranchScope.ResolveAsync(ordinaryActor, db, memberHttp, default));
            var ownerContext = (await TenantBranchContextReader.ReadAsync(current, db, null, default))!;
            Assert.True(ownerContext.Items.Count > 1);
            Assert.DoesNotContain(ownerContext.Items, x => x.Id == foreignBranch.Id);
            Assert.Null(ownerContext.SelectedBranchId);
            Assert.Null(await TenantOperationalBranchScope.ResolveAsync(current, db, new DefaultHttpContext(), default));
            var system = new TenantContext();
            system.InitializeSystem(Guid.NewGuid(), true);
            Assert.Null(await TenantOperationalBranchScope.ResolveAsync(system, db, memberHttp, default));

            var allocation = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantBranchMemberWriter.MemberPage>>(
                await TenantWorkspace.GetBranchMembers(current, db, new DefaultHttpContext(), newMainId, 1, default)).Value!;
            Assert.DoesNotContain(allocation.Items, x => x.Id == actor.Id);
            Assert.False(Assert.Single(allocation.Items.Where(x => x.Id == member.Id)).Assigned);
            Assert.False(await TenantBranchMemberWriter.CanWriteAsync(ordinaryActor, db, default));
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeBranchMember(current, db, new DefaultHttpContext(), newMainId, actor.Id,
                    new(true, allocation.Version), scope, default)).StatusCode);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeBranchMember(current, db, new DefaultHttpContext(), newMainId, member.Id,
                    new(null, allocation.Version), scope, default)).StatusCode);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeBranchMember(current, db, new DefaultHttpContext(), newMainId, member.Id,
                    new(true, allocation.Version), scope, default)).StatusCode);
            var granted = await db.BranchMemberships.AsNoTracking().SingleAsync(x => x.BranchId == newMainId && x.UserId == member.Id);
            Assert.True(granted.IsAssigned);
            Assert.Equal(actor.Id, granted.CreatedBy);
            var one = (await TenantBranchContextReader.ReadAsync(ordinaryActor, db, foreignBranch.Id, default))!;
            Assert.Equal(newMainId, Assert.Single(one.Items).Id);
            Assert.Equal(newMainId, one.SelectedBranchId);
            var soleScope = Assert.IsType<TenantOperationalBranchScope>(
                await TenantOperationalBranchScope.ResolveAsync(ordinaryActor, db, memberHttp, default));
            Assert.Equal(newMainId, soleScope.BranchId);
            Assert.Equal(own.Id, soleScope.TenantId);
            var fresh = new OperationalBranchProbe();
            soleScope.StampNew(fresh);
            Assert.Equal(own.Id, fresh.TenantId);
            Assert.Equal(newMainId, fresh.BranchId);
            Assert.Throws<UnauthorizedAccessException>(() =>
                soleScope.StampNew(new OperationalBranchProbe { BranchId = foreignBranch.Id }));
            Assert.Throws<UnauthorizedAccessException>(() =>
                soleScope.StampNew(new OperationalBranchProbe { TenantId = foreignBranch.TenantId }));
            var readOnlyMember = new TenantContext();
            readOnlyMember.InitializeTenant(member.Id, own.Id, [own.Id], [], own.Id);
            var readScope = Assert.IsType<TenantOperationalBranchScope>(
                await TenantOperationalBranchScope.ResolveAsync(readOnlyMember, db, memberHttp, default));
            Assert.False(readScope.CanWrite);
            Assert.Throws<UnauthorizedAccessException>(() => readScope.StampNew(new OperationalBranchProbe()));
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.SelectBranchContext(ordinaryActor, db, memberHttp, new(newMainId), default)).StatusCode);
            var secondBranchId = firstBranchPage.Items.First(x => x.Id != newMainId && x.Id != branchDetail.Id).Id;
            var secondPreview = (await TenantBranchMemberWriter.ReadAsync(current, db, secondBranchId, 1, default))!;
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeBranchMember(current, db, new DefaultHttpContext(), secondBranchId, member.Id,
                    new(true, secondPreview.Version), scope, default)).StatusCode);
            var many = (await TenantBranchContextReader.ReadAsync(ordinaryActor, db, null, default))!;
            Assert.Equal(2, many.Items.Count);
            Assert.Null(many.SelectedBranchId);
            Assert.Null(await TenantOperationalBranchScope.ResolveAsync(ordinaryActor, db, memberHttp, default));
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.SelectBranchContext(ordinaryActor, db, memberHttp, new(foreignBranch.Id), default)).StatusCode);
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.SelectBranchContext(ordinaryActor, db, new DefaultHttpContext(), new(newMainId), default)).StatusCode);
            var picked = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantBranchContextReader.Context>>(
                await TenantWorkspace.SelectBranchContext(ordinaryActor, db, memberHttp, new(newMainId), default)).Value!;
            Assert.Equal(newMainId, picked.SelectedBranchId);
            Assert.Equal(newMainId, preference.Value);
            // The same scope composes into relational queries on both real providers.
            // Project administrative allocation rows into a synthetic product record;
            // this does not change the administrative entity's own query scope.
            var selectedScope = Assert.IsType<TenantOperationalBranchScope>(
                await TenantOperationalBranchScope.ResolveAsync(ordinaryActor, db, memberHttp, default));
            var records = db.BranchMemberships.AsNoTracking().IgnoreQueryFilters()
                .Where(x => x.UserId == member.Id)
                .Select(x => new OperationalBranchProbe { TenantId = x.TenantId, BranchId = x.BranchId });
            Assert.Equal(2, await records.CountAsync());
            var selectedRecord = await selectedScope.Restrict(records).SingleAsync();
            Assert.Equal(own.Id, selectedRecord.TenantId);
            Assert.Equal(newMainId, selectedRecord.BranchId);
            preference.Value = secondBranchId;
            var siblingScope = Assert.IsType<TenantOperationalBranchScope>(
                await TenantOperationalBranchScope.ResolveAsync(ordinaryActor, db, memberHttp, default));
            preference.Value = newMainId;
            await VerifyOperationalBranchPersistenceAsync(selectedScope, readScope, siblingScope, foreignBranch.TenantId);

            using (ordinaryActor.DisableFilter())
                Assert.Null(await TenantOperationalBranchScope.ResolveAsync(ordinaryActor, db, memberHttp, default));
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeBranchMember(current, db, new DefaultHttpContext(), newMainId, member.Id,
                    new(false, allocation.Version), scope, default)).StatusCode);
            var allocated = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantBranchMemberWriter.MemberPage>>(
                await TenantWorkspace.GetBranchMembers(current, db, new DefaultHttpContext(), newMainId, 1, default)).Value!;
            Assert.True(Assert.Single(allocated.Items.Where(x => x.Id == member.Id)).Assigned);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeBranchMember(current, db, new DefaultHttpContext(), newMainId, member.Id,
                    new(false, allocated.Version), scope, default)).StatusCode);
            var revoked = await db.BranchMemberships.AsNoTracking().SingleAsync(x => x.Id == granted.Id);
            Assert.False(revoked.IsAssigned);
            Assert.Equal(actor.Id, revoked.LastModifiedBy);
            // Old preference must not redirect a mutation to the other branch.
            Assert.Null(await TenantOperationalBranchScope.ResolveAsync(ordinaryActor, db, memberHttp, default));
            var remaining = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantBranchContextReader.Context>>(
                await TenantWorkspace.GetBranchContext(ordinaryActor, db, memberHttp, default)).Value!;
            Assert.Equal(secondBranchId, Assert.Single(remaining.Items).Id);
            Assert.Equal(secondBranchId, remaining.SelectedBranchId);
            Assert.Null(preference.Value);
            var recoveredScope = Assert.IsType<TenantOperationalBranchScope>(
                await TenantOperationalBranchScope.ResolveAsync(ordinaryActor, db, memberHttp, default));
            Assert.Equal(secondBranchId, recoveredScope.BranchId);
            var secondCurrent = (await TenantBranchMemberWriter.ReadAsync(current, db, secondBranchId, 1, default))!;
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeBranchMember(current, db, new DefaultHttpContext(), secondBranchId, member.Id,
                    new(false, secondCurrent.Version), scope, default)).StatusCode);
            Assert.Empty((await TenantBranchContextReader.ReadAsync(ordinaryActor, db, newMainId, default))!.Items);
            await using (var denyDb = new IdentityDbContext(scopedOptions.Options, current))
            {
                denyDb.BranchMemberships.Add(new BranchMembership { TenantId = own.Id, UserId = member.Id, BranchId = newMainId });
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denyDb.SaveChangesAsync());
            }

            var changedBranch = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.WorkspaceBranchDto>>(
                await TenantWorkspace.UpdateBranch(current, db, new DefaultHttpContext(), branchDetail.Id,
                    new("Updated", "City", "Address", null, branchDetail.Version), default)).Value!;
            Assert.NotEqual(branchDetail.Version, changedBranch.Version);
            Assert.False(changedBranch.IsMain);
            await using (var staleDb = new IdentityDbContext(scopedOptions.Options, current))
            {
                Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                    await TenantWorkspace.UpdateBranch(current, staleDb, new DefaultHttpContext(), branchDetail.Id,
                        new("Stale", "City", "Address", null, branchDetail.Version), default)).StatusCode);
                Assert.Equal("Updated", (await staleDb.Branches.AsNoTracking().SingleAsync(x => x.Id == branchDetail.Id)).Name);
            }

            var started = DateTime.UtcNow.AddSeconds(-1);
            var role = await TenantRoleLifecycleWriter.CreateAsync(current, db, new("Scheduler", null));
            var group = await TenantGroupLifecycleWriter.CreateAsync(current, db, new("Support", null));
            Assert.Equal(8, Convert.FromBase64String(role.Version).Length);
            Assert.Equal(8, Convert.FromBase64String(group.Version).Length);
            var directory = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceGroupDto>>>(
                await TenantWorkspace.GetGroups(current, db, new DefaultHttpContext())).Value!;
            Assert.Equal(1, directory.TotalCount);
            Assert.Null(Assert.Single(directory.Items).CanModify);
            var detail = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceGroupDto>>>(
                await TenantWorkspace.GetGroups(current, db, new DefaultHttpContext(), groupId: group.Id)).Value!;
            Assert.Equal(1, detail.TotalCount);
            Assert.Equal(group.Version, Assert.Single(detail.Items).Version);
            Assert.True(detail.Items[0].CanModify == true);
            var hiddenGroup = new Group(Guid.NewGuid()) { TenantId = other.Id, Name = "Foreign group", NormalizedName = "FOREIGN GROUP", IsActive = true };
            setup.Groups.Add(hiddenGroup);
            await setup.SaveChangesAsync();
            var hidden = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceGroupDto>>>(
                await TenantWorkspace.GetGroups(current, db, new DefaultHttpContext(), groupId: hiddenGroup.Id)).Value!;
            Assert.Empty(hidden.Items);
            Assert.Equal(0, hidden.TotalCount);
            var scopedDirectory = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceGroupDto>>>(
                await TenantWorkspace.GetGroups(current, db, new DefaultHttpContext())).Value!;
            Assert.Equal(1, scopedDirectory.TotalCount);
            Assert.Equal(group.Id, Assert.Single(scopedDirectory.Items).Id);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetGroups(current, db, new DefaultHttpContext(), groupId: Guid.Empty)).StatusCode);
            var originalRole = role.Version;
            var originalGroup = group.Version;
            role = await TenantRoleLifecycleWriter.UpdateAsync(current, db, role.Id, new("Scheduler updated", null, role.Version));
            group = await TenantGroupLifecycleWriter.UpdateAsync(current, db, group.Id, new("Support updated", null, group.Version));
            Assert.NotEqual(originalRole, role.Version);
            Assert.NotEqual(originalGroup, group.Version);
            await Assert.ThrowsAsync<TenantRoleLifecycleConflictException>(() =>
                TenantRoleLifecycleWriter.UpdateAsync(current, db, role.Id, new("Stale", null, originalRole)));
            await Assert.ThrowsAsync<TenantGroupLifecycleConflictException>(() =>
                TenantGroupLifecycleWriter.UpdateAsync(current, db, group.Id, new("Stale", null, originalGroup)));
            var recorded = await db.Roles.AsNoTracking().SingleAsync(x => x.Id == role.Id);
            Assert.InRange(recorded.CreatedAt, started, DateTime.UtcNow.AddSeconds(1));
            Assert.NotNull(recorded.LastModifiedAt);
            Assert.InRange(recorded.LastModifiedAt!.Value, started, DateTime.UtcNow.AddSeconds(1));
            if (database.Provider == DatabaseProvider.PostgreSql)
                Assert.Equal(DateTimeKind.Utc, recorded.CreatedAt.Kind);

            var code = TenantWorkspacePermissionCatalog.MembersRead;
            var matrix = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.TenantRolePermissionMatrix>>(
                await TenantWorkspace.GetRolePermissions(current, db, new DefaultHttpContext(), role.Id, default)).Value!;
            Assert.True(matrix.CanEdit);
            Assert.Equal(role.Version, matrix.Version);
            Assert.All(matrix.Permissions, item => Assert.True(item.Registered));
            var ownerMatrix = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.TenantRolePermissionMatrix>>(
                await TenantWorkspace.GetRolePermissions(current, db, new DefaultHttpContext(), ownerRole.Id, default)).Value!;
            Assert.False(ownerMatrix.CanEdit);
            // An unrelated inactive UI definition must block full replacement, not just its checkbox.
            var registryUi = await setup.UiResources.SingleAsync(x => x.Key == "tenant.workspace.groups");
            registryUi.IsActive = false;
            await setup.SaveChangesAsync();
            var incomplete = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.TenantRolePermissionMatrix>>(
                await TenantWorkspace.GetRolePermissions(current, db, new DefaultHttpContext(), role.Id, default)).Value!;
            Assert.False(incomplete.CanEdit);
            await Assert.ThrowsAsync<TenantRoleGrantConflictException>(() =>
                TenantRolePermissionGrantWriter.ReplaceAsync(current, db, role.Id, new(role.Version, [code]), default, scope));
            registryUi.IsActive = true;
            await setup.SaveChangesAsync();
            var grantVersion = await TenantRolePermissionGrantWriter.ReplaceAsync(current, db, role.Id, new(role.Version, [code]), default, scope);
            Assert.NotEqual(role.Version, grantVersion);
            var updatedMatrix = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.TenantRolePermissionMatrix>>(
                await TenantWorkspace.GetRolePermissions(current, db, new DefaultHttpContext(), role.Id, default)).Value!;
            Assert.Equal(grantVersion, updatedMatrix.Version);
            Assert.Equal(code, Assert.Single(updatedMatrix.Permissions.Where(item => item.Granted)).Code);
            Assert.Equal(grantVersion, await TenantRolePermissionGrantWriter.ReplaceAsync(current, db, role.Id, new(grantVersion, [code]), default, scope));
            await Assert.ThrowsAsync<TenantRoleGrantConflictException>(() =>
                TenantRolePermissionGrantWriter.ReplaceAsync(current, db, role.Id, new(role.Version, []), default, scope));
            Assert.Single(await db.RolePermissions.AsNoTracking().Where(x => x.RoleId == role.Id).ToListAsync());

            var groupMembers = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantGroupMemberAssignmentWriter.MembersPage>>(
                await TenantWorkspace.GetGroupMembers(current, db, new DefaultHttpContext(), group.Id)).Value!;
            Assert.True(groupMembers.CanEdit);
            Assert.True(groupMembers.GroupIsActive);
            Assert.Equal(group.Version, groupMembers.Version);
            Assert.Equal(1, groupMembers.TotalCount);
            Assert.Equal(member.Id, Assert.Single(groupMembers.Items).Id);
            Assert.False(groupMembers.Items[0].Assigned);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetGroupMembers(current, db, new DefaultHttpContext(), hiddenGroup.Id)).StatusCode);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                TenantGroupMemberAssignmentWriter.ChangeAsync(current, db, group.Id, actor.Id, new(true, group.Version), scope));
            var membershipVersion = await TenantGroupMemberAssignmentWriter.ChangeAsync(current, db, group.Id, member.Id, new(true, group.Version), scope);
            Assert.NotEqual(group.Version, membershipVersion);
            var assignedGroupMembers = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantGroupMemberAssignmentWriter.MembersPage>>(
                await TenantWorkspace.GetGroupMembers(current, db, new DefaultHttpContext(), group.Id)).Value!;
            Assert.Equal(membershipVersion, assignedGroupMembers.Version);
            Assert.True(Assert.Single(assignedGroupMembers.Items).Assigned);
            await Assert.ThrowsAsync<TenantGroupMemberConflictException>(() =>
                TenantGroupMemberAssignmentWriter.ChangeAsync(current, db, group.Id, member.Id, new(false, group.Version), scope));
            await Assert.ThrowsAsync<TenantGroupRoleConflictException>(() =>
                TenantGroupRoleAssignmentWriter.ChangeAsync(current, db, group.Id, role.Id, new(true, group.Version), scope));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                TenantGroupRoleAssignmentWriter.ChangeAsync(current, db, group.Id, foreignRole.Id, new(true, membershipVersion), scope));
            var groupRoles = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantGroupRoleAssignmentWriter.RolesPage>>(
                await TenantWorkspace.GetGroupRoles(current, db, new DefaultHttpContext(), group.Id)).Value!;
            Assert.True(groupRoles.CanEdit);
            Assert.True(groupRoles.GroupIsActive);
            Assert.Equal(membershipVersion, groupRoles.Version);
            Assert.Equal(1, groupRoles.TotalCount);
            Assert.Equal(role.Id, Assert.Single(groupRoles.Items).Id);
            Assert.False(groupRoles.Items[0].Assigned);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetGroupRoles(current, db, new DefaultHttpContext(), hiddenGroup.Id)).StatusCode);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                TenantGroupRoleAssignmentWriter.ChangeAsync(current, db, group.Id, ownerRole.Id, new(true, membershipVersion), scope));
            var groupRoleVersion = await TenantGroupRoleAssignmentWriter.ChangeAsync(current, db, group.Id, role.Id, new(true, membershipVersion), scope);
            Assert.NotEqual(membershipVersion, groupRoleVersion);
            var assignedGroupRoles = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantGroupRoleAssignmentWriter.RolesPage>>(
                await TenantWorkspace.GetGroupRoles(current, db, new DefaultHttpContext(), group.Id)).Value!;
            Assert.Equal(groupRoleVersion, assignedGroupRoles.Version);
            Assert.True(Assert.Single(assignedGroupRoles.Items).Assigned);
            // The explanatory report must work on both real relational providers, using the same evaluator.
            var groupReport = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberEffectivePermissionReader.Report>>(
                await TenantWorkspace.GetMemberEffectivePermissions(current, db, new DefaultHttpContext(), member.Id)).Value!;
            Assert.Equal(TenantWorkspacePermissionCatalog.Definitions.Count, groupReport.Items.Count);
            var inherited = Assert.Single(groupReport.Items.Where(x => x.Code == code));
            Assert.True(inherited.Allowed);
            Assert.Equal("group_role", inherited.Decision);
            Assert.Equal(group.Id, Assert.Single(inherited.Sources).GroupId);
            Assert.Equal(role.Id, inherited.Sources[0].RoleId);
            var ownerReport = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberEffectivePermissionReader.Report>>(
                await TenantWorkspace.GetMemberEffectivePermissions(current, db, new DefaultHttpContext(), actor.Id)).Value!;
            Assert.True(ownerReport.IsOwner);
            Assert.Contains(ownerReport.Items.Single(x => x.Code == code).Sources, x => x.Kind == "owner_fallback");
            var nonOwner = new TenantContext();
            nonOwner.InitializeTenant(member.Id, own.Id, [own.Id], [own.Id], own.Id);
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetMemberEffectivePermissions(nonOwner, db, new DefaultHttpContext(), actor.Id)).StatusCode);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetMemberEffectivePermissions(current, db, new DefaultHttpContext(), Guid.NewGuid())).StatusCode);
            var memberVersion = Convert.ToBase64String(await db.Users.AsNoTracking().Where(x => x.Id == member.Id).Select(x => x.RowVersion).SingleAsync());
            var memberMatrix = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberRoleAssignmentWriter.AssignmentMatrix>>(
                await TenantWorkspace.GetMemberRoles(current, db, new DefaultHttpContext(), member.Id, default)).Value!;
            Assert.True(memberMatrix.CanEdit);
            Assert.Equal(memberVersion, memberMatrix.Version);
            Assert.Equal(role.Id, Assert.Single(memberMatrix.Roles).Id);
            Assert.False(Assert.Single(memberMatrix.Roles).Assigned);
            var selfMatrix = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberRoleAssignmentWriter.AssignmentMatrix>>(
                await TenantWorkspace.GetMemberRoles(current, db, new DefaultHttpContext(), actor.Id, default)).Value!;
            Assert.False(selfMatrix.CanEdit);
            await Assert.ThrowsAsync<TenantMemberRoleValidationException>(() =>
                TenantMemberRoleAssignmentWriter.ReplaceAsync(current, db, member.Id, new(memberVersion, [foreignRole.Id]), default, scope));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                TenantMemberRoleAssignmentWriter.ReplaceAsync(current, db, actor.Id, new(selfMatrix.Version, [role.Id]), default, scope));
            var assignedVersion = await TenantMemberRoleAssignmentWriter.ReplaceAsync(current, db, member.Id, new(memberVersion, [role.Id]), default, scope);
            Assert.NotEqual(memberVersion, assignedVersion);
            var assignedMatrix = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberRoleAssignmentWriter.AssignmentMatrix>>(
                await TenantWorkspace.GetMemberRoles(current, db, new DefaultHttpContext(), member.Id, default)).Value!;
            Assert.Equal(assignedVersion, assignedMatrix.Version);
            Assert.True(Assert.Single(assignedMatrix.Roles).Assigned);
            var combinedReport = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberEffectivePermissionReader.Report>>(
                await TenantWorkspace.GetMemberEffectivePermissions(current, db, new DefaultHttpContext(), member.Id)).Value!;
            var combined = combinedReport.Items.Single(x => x.Code == code);
            Assert.True(combined.Allowed);
            Assert.Equal("role", combined.Decision);
            Assert.Contains(combined.Sources, x => x.Kind == "role" && x.RoleId == role.Id);
            Assert.Contains(combined.Sources, x => x.Kind == "group_role" && x.GroupId == group.Id);
            // Synthetic setup-only override: direct deny must beat the two inherited paths.
            var reportPermissionId = await setup.Permissions.Where(x => x.Code == code).Select(x => x.Id).SingleAsync();
            var directDeny = new UserPermission(Guid.NewGuid()) { TenantId = own.Id, UserId = member.Id, PermissionId = reportPermissionId, IsGranted = false };
            setup.UserPermissions.Add(directDeny);
            await setup.SaveChangesAsync();
            var deniedReport = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberEffectivePermissionReader.Report>>(
                await TenantWorkspace.GetMemberEffectivePermissions(current, db, new DefaultHttpContext(), member.Id)).Value!;
            var deniedDecision = deniedReport.Items.Single(x => x.Code == code);
            Assert.False(deniedDecision.Allowed);
            Assert.Equal("direct_deny", deniedDecision.Decision);
            Assert.Contains(deniedDecision.Sources, x => x.Kind == "direct_deny");
            Assert.Contains(deniedDecision.Sources, x => x.Kind == "group_role");
            Assert.Contains(deniedDecision.Sources, x => x.Kind == "role");
            setup.UserPermissions.Remove(directDeny);
            await setup.SaveChangesAsync();
            await Assert.ThrowsAsync<TenantMemberRoleConflictException>(() =>
                TenantMemberRoleAssignmentWriter.ReplaceAsync(current, db, member.Id, new(memberVersion, []), default, scope));
            Assert.Single(await db.UserGroups.AsNoTracking().Where(x => x.GroupId == group.Id && x.UserId == member.Id).ToListAsync());
            Assert.Single(await db.GroupRoles.AsNoTracking().Where(x => x.GroupId == group.Id && x.RoleId == role.Id).ToListAsync());
            Assert.Single(await db.UserRoles.AsNoTracking().Where(x => x.UserId == member.Id && x.RoleId == role.Id).ToListAsync());

            var revokedMember = await TenantMemberRoleAssignmentWriter.ReplaceAsync(current, db, member.Id, new(assignedVersion, []), default, scope);
            Assert.NotEqual(assignedVersion, revokedMember);
            var revokedGroupRole = await TenantGroupRoleAssignmentWriter.ChangeAsync(current, db, group.Id, role.Id, new(false, groupRoleVersion), scope);
            var revokedGroupMember = await TenantGroupMemberAssignmentWriter.ChangeAsync(current, db, group.Id, member.Id, new(false, revokedGroupRole), scope);
            var revokedGrant = await TenantRolePermissionGrantWriter.ReplaceAsync(current, db, role.Id, new(grantVersion, []), default, scope);
            Assert.Empty(await db.RolePermissions.AsNoTracking().Where(x => x.RoleId == role.Id).ToListAsync());
            Assert.Empty(await db.UserRoles.AsNoTracking().Where(x => x.UserId == member.Id).ToListAsync());
            Assert.Empty(await db.GroupRoles.AsNoTracking().Where(x => x.GroupId == group.Id).ToListAsync());
            Assert.Empty(await db.UserGroups.AsNoTracking().Where(x => x.GroupId == group.Id).ToListAsync());
            var revokedReport = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberEffectivePermissionReader.Report>>(
                await TenantWorkspace.GetMemberEffectivePermissions(current, db, new DefaultHttpContext(), member.Id)).Value!;
            Assert.False(revokedReport.Items.Single(x => x.Code == code).Allowed);
            Assert.Empty(revokedReport.Items.Single(x => x.Code == code).Sources);
            Assert.False((await TenantRoleLifecycleWriter.ChangeStateAsync(current, db, role.Id, new(false, revokedGrant))).IsActive);
            var inactiveMatrix = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberRoleAssignmentWriter.AssignmentMatrix>>(
                await TenantWorkspace.GetMemberRoles(current, db, new DefaultHttpContext(), member.Id, default)).Value!;
            Assert.False(Assert.Single(inactiveMatrix.Roles).IsActive);
            Assert.False(Assert.Single(inactiveMatrix.Roles).Assigned);
            await Assert.ThrowsAsync<TenantMemberRoleConflictException>(() =>
                TenantMemberRoleAssignmentWriter.ReplaceAsync(current, db, member.Id, new(revokedMember, [role.Id]), default, scope));
            Assert.Empty(await db.UserRoles.AsNoTracking().Where(x => x.UserId == member.Id && x.RoleId == role.Id).ToListAsync());
            var inactiveGroupRoles = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantGroupRoleAssignmentWriter.RolesPage>>(
                await TenantWorkspace.GetGroupRoles(current, db, new DefaultHttpContext(), group.Id)).Value!;
            Assert.False(Assert.Single(inactiveGroupRoles.Items).IsActive);
            Assert.False(inactiveGroupRoles.Items[0].Assigned);
            await Assert.ThrowsAsync<TenantGroupRoleConflictException>(() =>
                TenantGroupRoleAssignmentWriter.ChangeAsync(current, db, group.Id, role.Id, new(true, revokedGroupMember), scope));
            Assert.False((await TenantGroupLifecycleWriter.ChangeStateAsync(current, db, group.Id, new(false, revokedGroupMember))).IsActive);
            var roleAuditHttp = new DefaultHttpContext();
            var roleAudit = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantRoleSecurityAuditReader.Page>>(
                await TenantWorkspace.GetRoleAudit(current, db, roleAuditHttp, role.Id)).Value!;
            Assert.Equal("no-store", roleAuditHttp.Response.Headers.CacheControl.ToString());
            Assert.Equal(role.Id, roleAudit.RoleId);
            Assert.Equal(9, roleAudit.Items.Count);
            Assert.False(roleAudit.HasNext);
            Assert.Equal(3, roleAudit.Items.Count(entry => entry.Category == "role"));
            Assert.Equal(2, roleAudit.Items.Count(entry => entry.Category == "role_permission" && entry.PermissionCode == code));
            Assert.Equal(2, roleAudit.Items.Count(entry => entry.Category == "member_role" && entry.TargetUserId == member.Id));
            Assert.Equal(2, roleAudit.Items.Count(entry => entry.Category == "group_role" && entry.GroupId == group.Id));
            Assert.All(roleAudit.Items, entry => Assert.Equal(actor.Id, entry.ActorUserId));
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetRoleAudit(current, db, new DefaultHttpContext(), foreignRole.Id)).StatusCode);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetRoleAudit(current, db, new DefaultHttpContext(), ownerRole.Id)).StatusCode);
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetRoleAudit(nonOwner, db, new DefaultHttpContext(), role.Id)).StatusCode);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetRoleAudit(current, db, new DefaultHttpContext(), role.Id, 1001)).StatusCode);
            var groupAuditHttp = new DefaultHttpContext();
            var groupAudit = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantGroupSecurityAuditReader.Page>>(
                await TenantWorkspace.GetGroupAudit(current, db, groupAuditHttp, group.Id)).Value!;
            Assert.Equal("no-store", groupAuditHttp.Response.Headers.CacheControl.ToString());
            Assert.Equal(group.Id, groupAudit.GroupId);
            Assert.Equal(7, groupAudit.Items.Count);
            Assert.False(groupAudit.HasNext);
            Assert.Equal(new TenantGroupSecurityAuditReader.Integrity(0, 0, 0, 0, 0, 0, 0), groupAudit.Integrity);
            Assert.All(groupAudit.Items, entry => Assert.Equal(actor.Id, entry.ActorUserId));
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetGroupAudit(current, db, new DefaultHttpContext(), hiddenGroup.Id)).StatusCode);
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetGroupAudit(nonOwner, db, new DefaultHttpContext(), group.Id)).StatusCode);
            var memberAuditHttp = new DefaultHttpContext();
            var memberAudit = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberAuditReader.Page>>(
                await TenantWorkspace.GetMemberAudit(current, db, memberAuditHttp, memberId: member.Id)).Value!;
            Assert.Equal("no-store", memberAuditHttp.Response.Headers.CacheControl.ToString());
            Assert.Equal(2, memberAudit.Items.Count);
            Assert.All(memberAudit.Items, entry => {
                Assert.Equal(member.Id, entry.TargetUserId);
                Assert.Equal("member_role", entry.Category);
            });
            Assert.False(memberAudit.HasNext);
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetMemberAudit(nonOwner, db, new DefaultHttpContext(), memberId: member.Id)).StatusCode);

            using var connection = database.CreateConnection();
            string Q(string value) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{value}\"" : $"[{value}]";
            foreach (var (table, count) in new (string, int)[]
            {
                ("TenantRoleChangeAuditEntries", 3), ("TenantGroupChangeAuditEntries", 3),
                ("TenantRoleGrantAuditEntries", 2), ("TenantGroupMembershipAuditEntries", 2),
                ("TenantGroupRoleAuditEntries", 2), ("TenantMemberRoleAuditEntries", 2)
            })
                Assert.Equal(count, await connection.QuerySingleAsync<int>(
                    $"SELECT CAST(COUNT(*) AS int) FROM {Q(table)} WHERE {Q("TenantId")} = @tenant AND {Q("ActorUserId")} = @actor",
                    new { tenant = own.Id, actor = actor.Id }));
        }
        finally
        {
            setup.ChangeTracker.Clear();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private sealed class SecurityFixtureUser(Guid userId, Guid tenantId) : Application.Shared.Abstractions.ICurrentUser
    {
        public string UserAgent => "provider-contract";
        public string? IpAddress => "127.0.0.1";
        public bool IsAuthenticated => true;
        public Guid UserId => userId;
        public Guid HomeTenantId => tenantId;
        public string? UserName => "fixture";
        public IEnumerable<System.Security.Claims.Claim> GetClaims() => [];
    }


    [Fact]
    public async Task Identity_real_pending_member_and_invitation_writers_are_atomic_and_single_use()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var own = new Tenant(Guid.NewGuid(), null, "Invitation workspace", "invitation-own", "own.test") { IsActive = true };
        var other = new Tenant(Guid.NewGuid(), null, "Other workspace", "invitation-other", "other.test") { IsActive = true };
        var owner = new User(Guid.NewGuid(), own.Id, "owner", "owner@example.test", "Test", "Owner", UserType.Tenant)
        { IsActive = true, NormalizedUserName = "OWNER", NormalizedEmail = "OWNER@EXAMPLE.TEST", PasswordHash = "fixture" };
        var foreign = new User(Guid.NewGuid(), other.Id, "foreign", "foreign@example.test", "Test", "Foreign", UserType.Tenant, false)
        { NormalizedUserName = "FOREIGN", NormalizedEmail = "FOREIGN@EXAMPLE.TEST", PasswordHash = "fixture" };
        var ownerRole = new Role(own.Id, "Owner", null) { Scope = RoleScope.Tenant };
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(owner.Id, own.Id)));
        await using var setup = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.AddRange(own, other);
            setup.BusinessProfiles.AddRange(
                new BusinessProfile { TenantId = own.Id, DisplayName = "Original", ActivityType = "solo",
                    City = "Original city", Address = "Original address", RequestedPlanKey = "solo",
                    RequestedBillingCycle = "monthly", AcceptedAtUtc = DateTime.UtcNow },
                new BusinessProfile { TenantId = other.Id, DisplayName = "Foreign", ActivityType = "other",
                    City = "Foreign city", Address = "Foreign address", RequestedPlanKey = "other",
                    RequestedBillingCycle = "monthly", AcceptedAtUtc = DateTime.UtcNow });
            setup.Users.AddRange(owner, foreign);
            setup.Roles.Add(ownerRole);
            setup.UserRoles.Add(new UserRole(own.Id, owner.Id, ownerRole.Id));
            await setup.SaveChangesAsync();
            var catalog = new TenantPermissionCatalogSync(setup);
            var preview = await catalog.PreviewAsync();
            Assert.True(preview.CanApply);
            await catalog.ApplyAsync(preview.Fingerprint);
            var current = new TenantContext();
            current.InitializeTenant(owner.Id, own.Id, [own.Id], [own.Id], own.Id);
            var scope = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var scopedOptions = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(current, scope));
            await using var db = new IdentityDbContext(scopedOptions.Options, current);
            var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<User>();

            var businessHttp = new DefaultHttpContext();
            var business = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantBusinessProfileWriter.Profile>>(
                await TenantWorkspace.GetBusinessProfile(current, db, businessHttp, default)).Value!;
            Assert.Equal(own.Id, business.TenantId);
            Assert.Equal("Original", business.DisplayName);
            var businessRequest = new TenantBusinessProfileWriter.UpdateRequest(" New name ", "New city", "New address", "123", business.Version);
            var editedBusiness = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantBusinessProfileWriter.Profile>>(
                await TenantWorkspace.UpdateBusinessProfile(current, db, businessHttp, businessRequest, default)).Value!;
            Assert.Equal("New name", editedBusiness.DisplayName);
            Assert.NotEqual(business.Version, editedBusiness.Version);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.UpdateBusinessProfile(current, db, businessHttp, businessRequest, default)).StatusCode);
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.UpdateBusinessProfile(current, db, businessHttp,
                    businessRequest with { DisplayName = "", ExpectedVersion = editedBusiness.Version }, default)).StatusCode);
            var storedBusiness = await db.BusinessProfiles.AsNoTracking().SingleAsync(p => p.TenantId == own.Id);
            Assert.Equal("New name", storedBusiness.DisplayName);
            Assert.Equal("123", storedBusiness.Phone);
            Assert.Equal("solo", storedBusiness.RequestedPlanKey);
            Assert.Equal("solo", storedBusiness.ActivityType);
            Assert.Equal("monthly", storedBusiness.RequestedBillingCycle);
            // The uninitialized setup context cannot see tenant-scoped rows. The
            // test alone uses the named filter bypass to verify foreign data stayed intact.
            Assert.False(await db.BusinessProfiles.AsNoTracking().AnyAsync(p => p.TenantId == other.Id));
            Assert.Equal("Foreign", (await setup.BusinessProfiles.IgnoreQueryFilters(["tenant"])
                .AsNoTracking().SingleAsync(p => p.TenantId == other.Id)).DisplayName);
            Assert.Equal("Invitation workspace", (await setup.Tenants.AsNoTracking().SingleAsync(t => t.Id == own.Id)).Name);
            var businessPermission = await setup.Permissions.SingleAsync(p => p.Code == TenantWorkspacePermissionCatalog.BusinessUpdate);
            var businessDeny = new UserPermission { TenantId = own.Id, UserId = owner.Id, PermissionId = businessPermission.Id, IsGranted = false };
            setup.UserPermissions.Add(businessDeny);
            await setup.SaveChangesAsync();
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.UpdateBusinessProfile(current, db, businessHttp,
                    businessRequest with { ExpectedVersion = editedBusiness.Version }, default)).StatusCode);
            setup.UserPermissions.Remove(businessDeny);
            await setup.SaveChangesAsync();

            // Website authoring is separate from the private profile, with a live
            // registered owner grant, optimistic version and explicit publication.
            var siteHttp = new DefaultHttpContext();
            var initialSite = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWebsiteManagement.Editor>>(
                await TenantWebsiteManagement.Read(current, db, siteHttp, default)).Value!;
            Assert.Null(initialSite.Draft);
            Assert.Null(initialSite.Published);
            var siteContent = new WebsiteContent("Public title", "Public description");
            var draftedSite = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWebsiteManagement.Editor>>(
                await TenantWebsiteManagement.Update(current, db, siteHttp,
                    new("save", initialSite.Version, siteContent), default)).Value!;
            Assert.Equal(siteContent, draftedSite.Draft);
            Assert.Null(draftedSite.Published);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWebsiteManagement.Update(current, db, siteHttp,
                    new("publish", initialSite.Version, null), default)).StatusCode);
            var publishedSite = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWebsiteManagement.Editor>>(
                await TenantWebsiteManagement.Update(current, db, siteHttp,
                    new("publish", draftedSite.Version, null), default)).Value!;
            Assert.Equal(siteContent, publishedSite.Published);
            var nextDraft = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWebsiteManagement.Editor>>(
                await TenantWebsiteManagement.Update(current, db, siteHttp,
                    new("save", publishedSite.Version, new("Next title", "")), default)).Value!;
            Assert.Equal(siteContent, nextDraft.Published);
            var composition = new WebsiteContent("Next title", "", "Private about", "02112345678", null, ["contact"]);
            nextDraft = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWebsiteManagement.Editor>>(
                await TenantWebsiteManagement.Update(current, db, siteHttp,
                    new("save", nextDraft.Version, composition), default)).Value!;
            Assert.Equal(new[] { "contact" }, nextDraft.Draft!.Sections);
            // An older editor omits the section selection; never restore visibility silently.
            nextDraft = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWebsiteManagement.Editor>>(
                await TenantWebsiteManagement.Update(current, db, siteHttp,
                    new("save", nextDraft.Version, composition with { Sections = null }), default)).Value!;
            Assert.Equal(new[] { "contact" }, nextDraft.Draft!.Sections);
            Assert.Equal(siteContent, nextDraft.Published);
            var sitePermission = await setup.Permissions.SingleAsync(p => p.Code == TenantWorkspacePermissionCatalog.WebsiteManage);
            var siteDeny = new UserPermission { TenantId = own.Id, UserId = owner.Id, PermissionId = sitePermission.Id, IsGranted = false };
            setup.UserPermissions.Add(siteDeny);
            await setup.SaveChangesAsync();
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWebsiteManagement.Update(current, db, siteHttp,
                    new("unpublish", nextDraft.Version, null), default)).StatusCode);
            setup.UserPermissions.Remove(siteDeny);
            await setup.SaveChangesAsync();
            var removedSite = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWebsiteManagement.Editor>>(
                await TenantWebsiteManagement.Update(current, db, siteHttp,
                    new("unpublish", nextDraft.Version, null), default)).Value!;
            Assert.Null(removedSite.Published);
            Assert.Equal("Next title", removedSite.Draft!.Title);
            Assert.Null((await setup.Tenants.AsNoTracking().SingleAsync(t => t.Id == other.Id)).PublicWebsiteDraft);

            setup.Branches.Add(new Branch { TenantId = other.Id, Name = "Foreign main", City = "City", Address = "Address", IsMain = true });
            await setup.SaveChangesAsync();
            var input = new TenantPendingMemberWriter.CreateRequest("invite.staff", "staff@example.test", "Invite", "Staff");
            var member = await TenantPendingMemberWriter.CreateAsync(current, db, hasher, input);
            Assert.False(member.IsActive);
            Assert.Null(member.AutoAssignedBranchId);
            Assert.False(await db.BranchMemberships.AnyAsync(x => x.UserId == member.Id));
            var sole = new Branch { TenantId = own.Id, Name = "Main", City = "City", Address = "Address", IsMain = true };
            setup.Branches.Add(sole);
            await setup.SaveChangesAsync();
            var beforeVersion = (await db.Branches.AsNoTracking().SingleAsync(b => b.Id == sole.Id)).RowVersion!;
            await Assert.ThrowsAsync<TenantMemberCreateConflictException>(() =>
                TenantPendingMemberWriter.CreateAsync(current, db, hasher, input with { UserName = "INVITE.STAFF" }));
            var noEmail = await TenantPendingMemberWriter.CreateAsync(current, db, hasher,
                new("no.email", null, "No", "Email"));
            Assert.Equal(sole.Id, noEmail.AutoAssignedBranchId);
            var allocation = await db.BranchMemberships.AsNoTracking().SingleAsync(x => x.UserId == noEmail.Id);
            Assert.Equal(own.Id, allocation.TenantId);
            Assert.Equal(sole.Id, allocation.BranchId);
            Assert.Equal(owner.Id, allocation.CreatedBy);
            Assert.True(allocation.IsAssigned);
            var afterVersion = (await db.Branches.AsNoTracking().SingleAsync(b => b.Id == sole.Id)).RowVersion!;
            Assert.False(beforeVersion.SequenceEqual(afterVersion));
            Assert.False(await db.BranchMemberships.AnyAsync(x => x.UserId == owner.Id || x.UserId == foreign.Id));

            var branchPermission = await setup.Permissions.SingleAsync(p => p.Code == TenantWorkspacePermissionCatalog.BranchesAssignMembers);
            var branchDeny = new UserPermission { TenantId = own.Id, UserId = owner.Id, PermissionId = branchPermission.Id, IsGranted = false };
            setup.UserPermissions.Add(branchDeny);
            await setup.SaveChangesAsync();
            var deniedAllocation = await TenantPendingMemberWriter.CreateAsync(current, db, hasher,
                new("branch.denied", null, "Branch", "Denied"));
            Assert.Null(deniedAllocation.AutoAssignedBranchId);
            Assert.False(await db.BranchMemberships.AnyAsync(x => x.UserId == deniedAllocation.Id));
            setup.UserPermissions.Remove(branchDeny);
            await setup.SaveChangesAsync();

            var profileHttp = new DefaultHttpContext();
            var profile = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberProfileWriter.Profile>>(
                await TenantWorkspace.GetMemberProfile(current, db, profileHttp, noEmail.Id, default)).Value!;
            Assert.Equal("no-store", profileHttp.Response.Headers.CacheControl.ToString());
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetMemberProfile(current, db, profileHttp, foreign.Id, default)).StatusCode);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.GetMemberProfile(current, db, profileHttp, owner.Id, default)).StatusCode);
            var prior = await db.Users.AsNoTracking().SingleAsync(u => u.Id == noEmail.Id);
            var rename = new TenantMemberProfileWriter.UpdateRequest("Edited", "Names", profile.Version);
            var updated = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberProfileWriter.Profile>>(
                await TenantWorkspace.UpdateMemberProfile(current, db, profileHttp, noEmail.Id, rename, default)).Value!;
            Assert.Equal("Edited", updated.FirstName);
            Assert.NotEqual(profile.Version, updated.Version);
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.UpdateMemberProfile(current, db, profileHttp, noEmail.Id, rename, default)).StatusCode);
            var after = await db.Users.AsNoTracking().SingleAsync(u => u.Id == noEmail.Id);
            Assert.Equal(prior.PasswordHash, after.PasswordHash);
            Assert.Equal(prior.SecurityStamp, after.SecurityStamp);
            Assert.Equal(prior.UserName, after.UserName);
            Assert.Equal(prior.Email, after.Email);
            Assert.False(after.IsActive);
            var deniedUpdate = await setup.Permissions.SingleAsync(x => x.Code == TenantWorkspacePermissionCatalog.MembersUpdate);
            var deniedOverride = new UserPermission { TenantId = own.Id, UserId = owner.Id, PermissionId = deniedUpdate.Id, IsGranted = false };
            setup.UserPermissions.Add(deniedOverride);
            await setup.SaveChangesAsync();
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.UpdateMemberProfile(current, db, profileHttp, noEmail.Id,
                    rename with { ExpectedVersion = updated.Version }, default)).StatusCode);
            setup.UserPermissions.Remove(deniedOverride);
            await setup.SaveChangesAsync();
            var profileAudit = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberAuditReader.Page>>(
                await TenantWorkspace.GetMemberAudit(current, db, profileHttp, memberId: noEmail.Id)).Value!;
            Assert.Single(profileAudit.Items, x => x.Action == "update");

            var unknown = new User(Guid.NewGuid(), own.Id, "legacy.inactive", "legacy@example.test", "Legacy", "Inactive", UserType.Tenant, false)
            { NormalizedUserName = "LEGACY.INACTIVE", NormalizedEmail = "LEGACY@EXAMPLE.TEST", PasswordHash = "fixture" };
            setup.Users.Add(unknown);
            await setup.SaveChangesAsync();
            var statusPage = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceMemberDto>>>(
                await TenantWorkspace.GetMembers(current, db, new DefaultHttpContext())).Value!;
            Assert.Equal("pending_activation", Assert.Single(statusPage.Items, x => x.Id == noEmail.Id).LifecycleStatus);
            Assert.Equal("active", Assert.Single(statusPage.Items, x => x.Id == owner.Id).LifecycleStatus);
            Assert.Equal("inactive_unknown", Assert.Single(statusPage.Items, x => x.Id == unknown.Id).LifecycleStatus);
            var sender = new InvitationFixtureSender();
            await Assert.ThrowsAsync<TenantInvitationTargetException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, sender, unknown.Id));
            await Assert.ThrowsAsync<FirstLoginTargetException>(() =>
                TenantFirstLoginWriter.IssueAsync(current, db, hasher, unknown.Id));
            await Assert.ThrowsAsync<TenantInvitationTargetException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, sender, noEmail.Id));
            await Assert.ThrowsAsync<TenantInvitationTargetException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, sender, foreign.Id));
            await Assert.ThrowsAsync<TenantInvitationTargetException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, sender, owner.Id));
            Assert.Null(sender.Token);

            var permission = await setup.Permissions.SingleAsync(x => x.Code == TenantWorkspacePermissionCatalog.MembersInvite);
            var deny = new UserPermission { TenantId = own.Id, UserId = owner.Id, PermissionId = permission.Id, IsGranted = false };
            setup.UserPermissions.Add(deny);
            await setup.SaveChangesAsync();
            Assert.False(await TenantMemberInvitationWriter.CanInviteAsync(current, db, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, sender, member.Id));
            setup.UserPermissions.Remove(deny);
            await setup.SaveChangesAsync();

            // No external email is used. Even the test transport's token cannot
            // activate the member before the submission transaction commits.
            var unconfigured = new InvitationFixtureSender { IsConfigured = false };
            await Assert.ThrowsAsync<TenantInvitationDeliveryException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, unconfigured, member.Id));
            Assert.Null(unconfigured.Token);
            var failed = new InvitationFixtureSender { Fail = true };
            await Assert.ThrowsAsync<TenantInvitationDeliveryException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, failed, member.Id));
            Assert.NotNull(failed.Token);
            var password = "Fixture-" + Guid.NewGuid().ToString("N") + "!aA1";
            TenantMemberInvitationWriter.ActivateRequest Request(string? token) => new(own.Slug, token, password);
            async Task Reject(TenantMemberInvitationWriter.ActivateRequest request)
            {
                await using var anonymous = new IdentityDbContext(options.Options, new TenantContext());
                await Assert.ThrowsAsync<TenantInvitationValidationException>(() =>
                    TenantMemberInvitationWriter.ActivateAsync(anonymous, hasher, request));
            }
            await Reject(Request(failed.Token));
            sender.BeforeSubmit = token => Reject(Request(token));
            var receipt = await TenantMemberInvitationWriter.InviteAsync(current, db, sender, member.Id);
            Assert.Equal("submitted", receipt.Status);
            Assert.Equal("staff@example.test", sender.Recipient);
            Assert.Equal(own.Slug, sender.Slug);
            Assert.Equal(64, sender.Token!.Length);
            var oldToken = sender.Token;

            using var connection = database.CreateConnection();
            string Q(string value) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{value}\"" : $"[{value}]";
            var invitations = Q("TenantMemberInvitations");
            var ledger = Q("TenantMemberLifecycleAuditEntries");
            var targetWhere = $"{Q("TargetUserId")} = @target AND {Q("TenantId")} = @tenant";
            var parameters = new { target = member.Id, tenant = own.Id };
            var hashes = await connection.QueryAsync<byte[]>(
                $"SELECT {Q("TokenHash")} FROM {invitations} WHERE {targetWhere} AND {Q("RevokedAtUtc")} IS NULL", parameters);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(oldToken)), Assert.Single(hashes));
            Assert.Equal(1, await connection.QuerySingleAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM {invitations} WHERE {targetWhere} AND {Q("RevokedAtUtc")} IS NOT NULL AND {Q("SubmittedAtUtc")} IS NULL", parameters));

            var resend = new InvitationFixtureSender();
            await TenantMemberInvitationWriter.InviteAsync(current, db, resend, member.Id);
            Assert.NotEqual(oldToken, resend.Token);
            await Reject(Request(oldToken));
            await Reject(Request(resend.Token) with { TenantSlug = other.Slug });

            // Separate contexts and simultaneous calls; one may observe a stale
            // token, or a provider may abort its serializable transaction.
            async Task<bool> Redeem()
            {
                await using var anonymous = new IdentityDbContext(options.Options, new TenantContext());
                try { await TenantMemberInvitationWriter.ActivateAsync(anonymous, hasher, Request(resend.Token)); return true; }
                catch (TenantInvitationValidationException) { return false; }
                catch (DbUpdateConcurrencyException) { return false; }
                catch (PostgresException e) when (e.SqlState is "40001" or "40P01") { return false; }
                catch (SqlException e) when (e.Number is 1205 or 3960) { return false; }
            }
            var outcomes = await Task.WhenAll(Redeem(), Redeem());
            Assert.Single(outcomes.Where(x => x));
            await Reject(Request(resend.Token));
            var activated = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == member.Id);
            Assert.True(activated.IsActive);
            Assert.True(activated.EmailConfirmed);
            Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Success,
                hasher.VerifyHashedPassword(activated, activated.PasswordHash, password));
            Assert.False(await setup.UserRoles.IgnoreQueryFilters(["tenant"]).AnyAsync(x => x.UserId == member.Id));
            Assert.False(await setup.UserPermissions.IgnoreQueryFilters(["tenant"]).AnyAsync(x => x.UserId == member.Id));
            Assert.Equal(1, await connection.QuerySingleAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM {invitations} WHERE {targetWhere} AND {Q("UsedAtUtc")} IS NOT NULL", parameters));
            var actions = (await connection.QueryAsync<string>($"SELECT {Q("Action")} FROM {ledger} WHERE {targetWhere}", parameters)).ToArray();
            Assert.Equal(1, actions.Count(x => x == "create_inactive"));
            Assert.Equal(3, actions.Count(x => x == "invite_issued"));
            Assert.Equal(1, actions.Count(x => x == "invite_failed"));
            Assert.Equal(2, actions.Count(x => x == "invite_submitted"));
            Assert.Equal(1, actions.Count(x => x == "invite_activated"));
            var auditResult = await TenantWorkspace.GetMemberAudit(current, db, new DefaultHttpContext(), memberId: member.Id);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(auditResult).StatusCode);

            // The state action is independent of onboarding and name edits.
            var stateHttp = new DefaultHttpContext();
            var activePage = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceMemberDto>>>(
                await TenantWorkspace.GetMembers(current, db, stateHttp)).Value!;
            var activeRow = Assert.Single(activePage.Items, x => x.Id == member.Id);
            Assert.True(activeRow.CanChangeState);
            var expectedVersion = Convert.ToBase64String(activeRow.StateVersion!);
            Assert.False(Assert.Single(activePage.Items, x => x.Id == owner.Id).CanChangeState);
            Assert.False(Assert.Single(activePage.Items, x => x.Id == noEmail.Id).CanChangeState);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeMemberState(current, db, stateHttp, foreign.Id, new(true, expectedVersion), default)).StatusCode);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeMemberState(current, db, stateHttp, owner.Id, new(false, expectedVersion), default)).StatusCode);
            var pendingVersion = Convert.ToBase64String(after.RowVersion!);
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeMemberState(current, db, stateHttp, noEmail.Id, new(true, pendingVersion), default)).StatusCode);
            var statePermission = await setup.Permissions.SingleAsync(x => x.Code == TenantWorkspacePermissionCatalog.MembersChangeState);
            var stateDeny = new UserPermission { TenantId = own.Id, UserId = owner.Id, PermissionId = statePermission.Id, IsGranted = false };
            setup.UserPermissions.Add(stateDeny);
            await setup.SaveChangesAsync();
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeMemberState(current, db, stateHttp, member.Id, new(false, expectedVersion), default)).StatusCode);
            setup.UserPermissions.Remove(stateDeny);
            await setup.SaveChangesAsync();
            var suspended = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberStateWriter.StateResult>>(
                await TenantWorkspace.ChangeMemberState(current, db, stateHttp, member.Id, new(false, expectedVersion), default)).Value!;
            Assert.False(suspended.IsActive);
            var inactiveAccount = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == member.Id);
            Assert.NotEqual(activated.SecurityStamp, inactiveAccount.SecurityStamp);
            Assert.Equal(activated.PasswordHash, inactiveAccount.PasswordHash);
            await Assert.ThrowsAsync<TenantInvitationTargetException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, new InvitationFixtureSender(), member.Id));
            Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.ChangeMemberState(current, db, stateHttp, member.Id, new(true, expectedVersion), default)).StatusCode);
            var resumed = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantMemberStateWriter.StateResult>>(
                await TenantWorkspace.ChangeMemberState(current, db, stateHttp, member.Id, new(true, suspended.Version), default)).Value!;
            Assert.True(resumed.IsActive);
            var resumedAccount = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == member.Id);
            Assert.NotEqual(inactiveAccount.SecurityStamp, resumedAccount.SecurityStamp);
            Assert.Equal(activated.PasswordHash, resumedAccount.PasswordHash);
            var stateActions = (await connection.QueryAsync<string>($"SELECT {Q("Action")} FROM {ledger} WHERE {targetWhere}", parameters)).ToArray();
            Assert.Single(stateActions, x => x == "suspended");
            Assert.Single(stateActions, x => x == "reactivated");

            // A second branch never grants either branch to newly created staff.
            setup.Branches.Add(new Branch { TenantId = own.Id, Name = "Secondary", City = "City", Address = "Address", IsMain = false });
            await setup.SaveChangesAsync();
            // A changed registered recipient invalidates a submitted invitation.
            var changedMember = await TenantPendingMemberWriter.CreateAsync(current, db, hasher,
                new("changed.staff", "before@example.test", "Changed", "Staff"));
            Assert.Null(changedMember.AutoAssignedBranchId);
            Assert.False(await db.BranchMemberships.AnyAsync(x => x.UserId == changedMember.Id));
            Assert.True((await db.BranchMemberships.AsNoTracking().SingleAsync(x => x.Id == allocation.Id)).IsAssigned);
            var changedSender = new InvitationFixtureSender();
            await TenantMemberInvitationWriter.InviteAsync(current, db, changedSender, changedMember.Id);
            var changed = await setup.Users.SingleAsync(x => x.Id == changedMember.Id);
            changed.Email = "after@example.test";
            changed.NormalizedEmail = "AFTER@EXAMPLE.TEST";
            await setup.SaveChangesAsync();
            await Reject(Request(changedSender.Token));

            var expired = await TenantPendingMemberWriter.CreateAsync(current, db, hasher,
                new("expired.staff", "expired@example.test", "Expired", "Staff"));
            var expiredSender = new InvitationFixtureSender();
            await TenantMemberInvitationWriter.InviteAsync(current, db, expiredSender, expired.Id);
            var created = Q("CreatedAtUtc");
            var expires = Q("ExpiresAtUtc");
            var shift = database.Provider == DatabaseProvider.PostgreSql
                ? $"{created} = {created} - interval '2 hours', {expires} = {expires} - interval '2 hours'"
                : $"{created} = DATEADD(HOUR,-2,{created}), {expires} = DATEADD(HOUR,-2,{expires})";
            Assert.Equal(1, await connection.ExecuteAsync($"UPDATE {invitations} SET {shift} WHERE {Q("TargetUserId")} = @target", new { target = expired.Id }));
            await Reject(Request(expiredSender.Token));

            // Force a real audit-insert failure on the disposable database;
            // both activation and token use must roll back together.
            var rollback = await TenantPendingMemberWriter.CreateAsync(current, db, hasher,
                new("rollback.staff", "rollback@example.test", "Rollback", "Staff"));
            var rollbackSender = new InvitationFixtureSender();
            await TenantMemberInvitationWriter.InviteAsync(current, db, rollbackSender, rollback.Id);
            await connection.ExecuteAsync(database.Provider == DatabaseProvider.PostgreSql
                ? $"ALTER TABLE {ledger} ADD CONSTRAINT ck_test_member_invitation CHECK ({Q("Action")} NOT IN ('invite_activated','invite_issued')) NOT VALID"
                : $"ALTER TABLE {ledger} WITH NOCHECK ADD CONSTRAINT ck_test_member_invitation CHECK ({Q("Action")} NOT IN ('invite_activated','invite_issued'))");
            await using var failedActivation = new IdentityDbContext(options.Options, new TenantContext());
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
                TenantMemberInvitationWriter.ActivateAsync(failedActivation, hasher, Request(rollbackSender.Token)));
            Assert.False((await setup.Users.AsNoTracking().SingleAsync(x => x.Id == rollback.Id)).IsActive);
            Assert.Equal(0, await connection.QuerySingleAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM {invitations} WHERE {Q("TargetUserId")} = @target AND {Q("UsedAtUtc")} IS NOT NULL",
                new { target = rollback.Id }));
            var unsent = new InvitationFixtureSender();
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
                TenantMemberInvitationWriter.InviteAsync(current, db, unsent, rollback.Id));
            Assert.Null(unsent.Token);
            Assert.Equal(1, await connection.QuerySingleAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM {invitations} WHERE {Q("TargetUserId")} = @target AND {Q("RevokedAtUtc")} IS NULL",
                new { target = rollback.Id }));
        }
        finally
        {
            setup.ChangeTracker.Clear();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Identity_real_tenant_first_login_is_atomic_bounded_and_single_use()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var own = new Tenant(Guid.NewGuid(), null, "First login workspace", "first-login-own", "own.test") { IsActive = true };
        var other = new Tenant(Guid.NewGuid(), null, "Other workspace", "first-login-other", "other.test") { IsActive = true };
        var owner = new User(Guid.NewGuid(), own.Id, "owner", "owner@example.test", "Test", "Owner", UserType.Tenant)
        { IsActive = true, NormalizedUserName = "OWNER", NormalizedEmail = "OWNER@EXAMPLE.TEST", PasswordHash = "fixture" };
        var foreign = new User(Guid.NewGuid(), other.Id, "foreign", "foreign@example.test", "Test", "Foreign", UserType.Tenant, false)
        { NormalizedUserName = "FOREIGN", NormalizedEmail = "FOREIGN@EXAMPLE.TEST", PasswordHash = "fixture" };
        var role = new Role(own.Id, "Owner", null) { Scope = RoleScope.Tenant };
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(owner.Id, own.Id)));
        await using var setup = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.AddRange(own, other);
            setup.Users.AddRange(owner, foreign);
            setup.Roles.Add(role);
            setup.UserRoles.Add(new UserRole(own.Id, owner.Id, role.Id));
            await setup.SaveChangesAsync();
            var catalog = new TenantPermissionCatalogSync(setup);
            var preview = await catalog.PreviewAsync();
            Assert.True(preview.CanApply);
            await catalog.ApplyAsync(preview.Fingerprint);
            var current = new TenantContext();
            current.InitializeTenant(owner.Id, own.Id, [own.Id], [own.Id], own.Id);
            var scope = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var scopedOptions = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(current, scope));
            await using var db = new IdentityDbContext(scopedOptions.Options, current);
            var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<User>();
            var disabledConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Identity:TenantFirstLogin:Enabled"] = "false" }).Build();
            var enabledConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Identity:TenantFirstLogin:Enabled"] = "true" }).Build();
            var secureHttp = new DefaultHttpContext();
            secureHttp.Request.Scheme = "https";
            var blockedInput = new TenantPendingMemberWriter.CreateRequest("blocked.temp", null, "Blocked", "Staff");
            Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.CreateMemberWithInitialPassword(current, db, secureHttp,
                    disabledConfig, hasher, blockedInput, default)).StatusCode);
            var insecureHttp = new DefaultHttpContext();
            insecureHttp.Request.Scheme = "http";
            Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.CreateMemberWithInitialPassword(current, db, insecureHttp,
                    enabledConfig, hasher, blockedInput, default)).StatusCode);
            Assert.False(await db.Users.AnyAsync(x => x.NormalizedUserName == "BLOCKED.TEMP"));
            var sole = new Branch { TenantId = own.Id, Name = "Main", City = "City", Address = "Address", IsMain = true };
            setup.Branches.Add(sole);
            await setup.SaveChangesAsync();
            var member = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantPendingMemberWriter.CreateWithInitialPasswordResult>>(
                await TenantWorkspace.CreateMemberWithInitialPassword(current, db, secureHttp,
                    enabledConfig, hasher, new("temp.staff", null, "Temp", "Staff"), default)).Value!;
            Assert.Equal("no-store", secureHttp.Response.Headers.CacheControl.ToString());
            Assert.Equal("no-cache", secureHttp.Response.Headers.Pragma.ToString());
            Assert.False(member.Member.IsActive);
            Assert.Null(member.Member.Email);
            Assert.Equal(sole.Id, member.Member.AutoAssignedBranchId);
            Assert.True(await db.BranchMemberships.AnyAsync(x => x.UserId == member.Member.Id && x.BranchId == sole.Id && x.IsAssigned));
            Assert.True(TenantFirstLoginWriter.LooksLikeIssuedPassword(member.TemporaryPassword));
            Assert.True(member.ExpiresAtUtc > DateTime.UtcNow);
            await Assert.ThrowsAsync<FirstLoginTargetException>(() =>
                TenantFirstLoginWriter.IssueAsync(current, db, hasher, foreign.Id));
            await Assert.ThrowsAsync<FirstLoginTargetException>(() =>
                TenantFirstLoginWriter.IssueAsync(current, db, hasher, owner.Id));
            var permission = await setup.Permissions.SingleAsync(x => x.Code == TenantWorkspacePermissionCatalog.MembersIssueTempPassword);
            var deny = new UserPermission { TenantId = own.Id, UserId = owner.Id, PermissionId = permission.Id, IsGranted = false };
            setup.UserPermissions.Add(deny);
            await setup.SaveChangesAsync();
            Assert.False(await TenantFirstLoginWriter.CanIssueAsync(current, db, default));
            Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                await TenantWorkspace.CreateMemberWithInitialPassword(current, db, secureHttp,
                    enabledConfig, hasher, blockedInput, default)).StatusCode);
            Assert.False(await db.Users.AnyAsync(x => x.NormalizedUserName == "BLOCKED.TEMP"));
            await Assert.ThrowsAsync<FirstLoginDeniedException>(() =>
                TenantFirstLoginWriter.IssueAsync(current, db, hasher, member.Member.Id));
            setup.UserPermissions.Remove(deny);
            await setup.SaveChangesAsync();

            using var connection = database.CreateConnection();
            string Q(string value) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{value}\"" : $"[{value}]";
            var credentials = Q("TenantMemberTemporaryCredentials");
            var challenges = Q("TenantMemberFirstLoginChallenges");
            var ledger = Q("TenantMemberLifecycleAuditEntries");
            var where = $"{Q("TargetUserId")}=@target AND {Q("TenantId")}=@tenant";
            var args = new { target = member.Member.Id, tenant = own.Id };
            var storedHash = await connection.QuerySingleAsync<string>(
                $"SELECT {Q("PasswordHash")} FROM {credentials} WHERE {where}", args);
            Assert.NotEqual(member.TemporaryPassword, storedHash);
            var inactive = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == member.Member.Id);
            Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Success,
                hasher.VerifyHashedPassword(inactive, storedHash, member.TemporaryPassword));
            Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Failed,
                hasher.VerifyHashedPassword(inactive, inactive.PasswordHash, member.TemporaryPassword));

            async Task<TenantFirstLoginWriter.LoginDecision> Resolve(string slug, string password)
            {
                await using var anonymous = new IdentityDbContext(options.Options, new TenantContext());
                return await TenantFirstLoginWriter.ResolveForLoginAsync(anonymous, hasher,
                    new(slug, member.Member.UserName, password));
            }
            var invalid = (member.TemporaryPassword[0] == 'A' ? "B" : "A") + member.TemporaryPassword[1..];
            Assert.Equal("continue_login", (await Resolve(other.Slug, member.TemporaryPassword)).Status);
            for (var attempt = 0; attempt < 5; attempt++)
                Assert.Equal("continue_login", (await Resolve(own.Slug, invalid)).Status);
            Assert.Equal(5, await connection.QuerySingleAsync<int>(
                $"SELECT {Q("FailedAttempts")} FROM {credentials} WHERE {where}", args));
            Assert.Equal("continue_login", (await Resolve(own.Slug, member.TemporaryPassword)).Status);

            var renewed = await TenantFirstLoginWriter.IssueAsync(current, db, hasher, member.Member.Id);
            var firstProof = await Resolve(own.Slug, renewed.TemporaryPassword);
            Assert.Equal("password_change_required", firstProof.Status);
            Assert.NotNull(firstProof.Challenge);
            var reissued = await TenantFirstLoginWriter.IssueAsync(current, db, hasher, member.Member.Id);
            var proof = await Resolve(own.Slug, reissued.TemporaryPassword);
            Assert.Equal("password_change_required", proof.Status);
            Assert.NotNull(proof.Challenge);
            Assert.NotEqual(firstProof.Challenge, proof.Challenge);
            Assert.Equal("continue_login", (await Resolve(own.Slug, renewed.TemporaryPassword)).Status);
            var digest = await connection.QuerySingleAsync<byte[]>(
                $"SELECT {Q("TokenHash")} FROM {challenges} WHERE {where} AND {Q("RevokedAtUtc")} IS NULL", args);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(proof.Challenge!)), digest);

            var password = "Fixture-" + Guid.NewGuid().ToString("N") + "!aA1";
            async Task Complete(TenantFirstLoginWriter.CompleteRequest req)
            {
                await using var anonymous = new IdentityDbContext(options.Options, new TenantContext());
                await TenantFirstLoginWriter.CompleteAsync(anonymous, hasher, req);
            }
            var request = new TenantFirstLoginWriter.CompleteRequest(own.Slug, proof.Challenge, password);
            await Assert.ThrowsAsync<FirstLoginValidationException>(() => Complete(request with { Challenge = firstProof.Challenge }));
            await Assert.ThrowsAsync<FirstLoginValidationException>(() => Complete(request with { TenantSlug = other.Slug }));
            await Assert.ThrowsAsync<FirstLoginValidationException>(() => Complete(request with { NewPassword = reissued.TemporaryPassword }));
            // Two independent contexts; exactly one completion can consume both proof and credential.
            async Task<bool> Redeem()
            {
                try { await Complete(request); return true; }
                catch (FirstLoginValidationException) { return false; }
                catch (DbUpdateConcurrencyException) { return false; }
            }
            Assert.Single((await Task.WhenAll(Redeem(), Redeem())).Where(x => x));
            await Assert.ThrowsAsync<FirstLoginValidationException>(() => Complete(request));
            var activated = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == member.Member.Id);
            Assert.True(activated.IsActive);
            Assert.False(activated.EmailConfirmed);
            Assert.NotEqual(inactive.SecurityStamp, activated.SecurityStamp);
            Assert.NotEqual(inactive.ConcurrencyStamp, activated.ConcurrencyStamp);
            Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Success,
                hasher.VerifyHashedPassword(activated, activated.PasswordHash, password));
            Assert.False(await setup.UserRoles.IgnoreQueryFilters(["tenant"]).AnyAsync(x => x.UserId == activated.Id));
            Assert.False(await setup.UserPermissions.IgnoreQueryFilters(["tenant"]).AnyAsync(x => x.UserId == activated.Id));
            foreach (var table in new[] { credentials, challenges })
                Assert.Equal(1, await connection.QuerySingleAsync<int>(
                    $"SELECT CAST(COUNT(*) AS int) FROM {table} WHERE {where} AND {Q("UsedAtUtc")} IS NOT NULL", args));
            var actions = (await connection.QueryAsync<string>($"SELECT {Q("Action")} FROM {ledger} WHERE {where}", args)).ToArray();
            Assert.Equal(1, actions.Count(x => x == "create_inactive"));
            Assert.Equal(3, actions.Count(x => x == "temp_issued"));
            Assert.Equal(2, actions.Count(x => x == "temp_verified"));
            Assert.Equal(1, actions.Count(x => x == "temp_activated"));
            // Simulate separately disabled previously activated identity; it must
            // not re-enter either initial-onboarding route (even without confirmed email).
            var disabled = await setup.Users.SingleAsync(u => u.Id == activated.Id);
            disabled.IsActive = false;
            await setup.SaveChangesAsync();
            var directory = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<TenantWorkspace.DirectoryPage<TenantWorkspace.WorkspaceMemberDto>>>(
                await TenantWorkspace.GetMembers(current, db, new DefaultHttpContext())).Value!;
            Assert.Equal("inactive_previously_activated", Assert.Single(directory.Items, x => x.Id == activated.Id).LifecycleStatus);
            await Assert.ThrowsAsync<FirstLoginTargetException>(() =>
                TenantFirstLoginWriter.IssueAsync(current, db, hasher, activated.Id));


            var expired = await TenantPendingMemberWriter.CreateWithInitialPasswordAsync(current, db, hasher,
                new("expired.temp", null, "Expired", "Staff"));
            var createdAt = Q("CreatedAtUtc");
            var expiresAt = Q("ExpiresAtUtc");
            var shift = database.Provider == DatabaseProvider.PostgreSql
                ? $"{createdAt} = {createdAt} - interval '2 hours', {expiresAt} = {expiresAt} - interval '2 hours'"
                : $"{createdAt} = DATEADD(HOUR,-2,{createdAt}), {expiresAt} = DATEADD(HOUR,-2,{expiresAt})";
            Assert.Equal(1, await connection.ExecuteAsync(
                $"UPDATE {credentials} SET {shift} WHERE {Q("TargetUserId")}=@target", new { target = expired.Member.Id }));
            await using (var anonymous = new IdentityDbContext(options.Options, new TenantContext()))
                await Assert.ThrowsAsync<FirstLoginValidationException>(() => TenantFirstLoginWriter.StartAsync(
                    anonymous, hasher, new(own.Slug, expired.Member.UserName, expired.TemporaryPassword)));

            var invited = await TenantPendingMemberWriter.CreateAsync(current, db, hasher,
                new("invited.temp", "invited@example.test", "Invited", "Staff"));
            var mail = new InvitationFixtureSender();
            await TenantMemberInvitationWriter.InviteAsync(current, db, mail, invited.Id);
            await TenantFirstLoginWriter.IssueAsync(current, db, hasher, invited.Id);
            await using (var anonymous = new IdentityDbContext(options.Options, new TenantContext()))
                await Assert.ThrowsAsync<TenantInvitationValidationException>(() =>
                    TenantMemberInvitationWriter.ActivateAsync(anonymous, hasher, new(own.Slug, mail.Token, password)));

            var expiredProofMember = await TenantPendingMemberWriter.CreateWithInitialPasswordAsync(current, db, hasher,
                new("expired.proof", null, "Expired", "Proof"));
            TenantFirstLoginWriter.StartResult expiredProof;
            await using (var anonymous = new IdentityDbContext(options.Options, new TenantContext()))
                expiredProof = await TenantFirstLoginWriter.StartAsync(anonymous, hasher,
                    new(own.Slug, expiredProofMember.Member.UserName, expiredProofMember.TemporaryPassword));
            Assert.Equal(1, await connection.ExecuteAsync(
                $"UPDATE {challenges} SET {shift} WHERE {Q("TargetUserId")}=@target", new { target = expiredProofMember.Member.Id }));
            await Assert.ThrowsAsync<FirstLoginValidationException>(() => Complete(new(own.Slug, expiredProof.Challenge, password)));

            var rollback = await TenantPendingMemberWriter.CreateWithInitialPasswordAsync(current, db, hasher,
                new("rollback.temp", null, "Rollback", "Staff"));
            TenantFirstLoginWriter.StartResult rollbackProof;
            await using (var anonymous = new IdentityDbContext(options.Options, new TenantContext()))
                rollbackProof = await TenantFirstLoginWriter.StartAsync(anonymous, hasher,
                    new(own.Slug, rollback.Member.UserName, rollback.TemporaryPassword));
            await connection.ExecuteAsync(database.Provider == DatabaseProvider.PostgreSql
                ? $"ALTER TABLE {ledger} ADD CONSTRAINT ck_test_member_activation CHECK ({Q("Action")} NOT IN ('temp_activated','create_inactive')) NOT VALID"
                : $"ALTER TABLE {ledger} WITH NOCHECK ADD CONSTRAINT ck_test_member_activation CHECK ({Q("Action")} NOT IN ('temp_activated','create_inactive'))");
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => Complete(
                new(own.Slug, rollbackProof.Challenge, password)));
            Assert.False((await setup.Users.AsNoTracking().SingleAsync(x => x.Id == rollback.Member.Id)).IsActive);
            foreach (var table in new[] { credentials, challenges })
                Assert.Equal(0, await connection.QuerySingleAsync<int>(
                    $"SELECT CAST(COUNT(*) AS int) FROM {table} WHERE {Q("TargetUserId")}=@target AND {Q("UsedAtUtc")} IS NOT NULL",
                    new { target = rollback.Member.Id }));
            var allocationCount = await db.BranchMemberships.CountAsync();
            await using var failedCreation = new IdentityDbContext(scopedOptions.Options, current);
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
                TenantPendingMemberWriter.CreateWithInitialPasswordAsync(current, failedCreation, hasher,
                    new("failed.temp", null, "Failed", "Staff")));
            Assert.False(await setup.Users.AsNoTracking().AnyAsync(u => u.NormalizedUserName == "FAILED.TEMP"));
            Assert.Equal(allocationCount, await db.BranchMemberships.CountAsync());
        }
        finally
        {
            setup.ChangeTracker.Clear();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Identity_real_system_first_login_preserves_master_authority_and_single_use()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var master = DefaultSeedData.CreateMasterTenant();
        var other = new Tenant(Guid.NewGuid(), null, "Other", "first-login-other", "other.test") { IsActive = true };
        var admin = new User(Guid.NewGuid(), null, "fixture.admin", "admin@example.test", "Test", "Admin", UserType.System)
        { IsActive = true, NormalizedUserName = "FIXTURE.ADMIN", NormalizedEmail = "ADMIN@EXAMPLE.TEST", PasswordHash = "fixture" };
        var foreign = new User(Guid.NewGuid(), other.Id, "foreign", "foreign@example.test", "Test", "Staff", UserType.Tenant, false)
        { NormalizedUserName = "FOREIGN", NormalizedEmail = "FOREIGN@EXAMPLE.TEST", PasswordHash = "fixture" };
        var role = new Role(master.Id, "superadmin", null) { Scope = RoleScope.System, IsActive = true };
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(admin.Id, master.Id)));
        await using var setup = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.AddRange(master, other);
            setup.Users.AddRange(admin, foreign);
            setup.Roles.Add(role);
            setup.UserRoles.Add(new UserRole(master.Id, admin.Id, role.Id));
            await setup.SaveChangesAsync();
            var actor = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(OpenIddictConstants.Claims.Subject, admin.Id.ToString()),
                new Claim("account_type", "system"),
                new Claim(OpenIddictConstants.Claims.Role, "superadmin")
            }, "fixture"));
            var subject = new TenantContext();
            subject.InitializeSystem(admin.Id, true);
            var scope = new TrustedTenantWriteScope(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrustedTenantWriteScope>.Instance);
            var scopedOptions = new DbContextOptionsBuilder<IdentityDbContext>(options.Options)
                .AddInterceptors(new TenantSaveChangesInterceptor(subject, scope));
            await using var db = new IdentityDbContext(scopedOptions.Options, subject);
            var gateway = new AuthorizedPlatformMasterWrite(db, subject, scope,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthorizedPlatformMasterWrite>.Instance);
            var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<User>();
            var input = new SystemPendingAccountWriter.CreateRequest("pending.system", "pending@example.test", "Pending", "System");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SystemPendingAccountWriter.CreateAsync(db, gateway, hasher, actor, input, false));
            var account = await SystemPendingAccountWriter.CreateAsync(db, gateway, hasher, actor, input, true);
            Assert.False(account.IsActive);
            await Assert.ThrowsAsync<SystemAccountCreateConflictException>(() =>
                SystemPendingAccountWriter.CreateAsync(db, gateway, hasher, actor, input, true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, admin.Id, true));
            await Assert.ThrowsAsync<SystemFirstLoginTargetException>(() =>
                SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, foreign.Id, true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, new ClaimsPrincipal(), account.Id, true));
            // A pending target with ANY grant is never eligible.
            var grant = new UserRole(master.Id, account.Id, role.Id);
            setup.UserRoles.Add(grant);
            await setup.SaveChangesAsync();
            await Assert.ThrowsAsync<SystemFirstLoginTargetException>(() =>
                SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, account.Id, true));
            setup.UserRoles.Remove(grant);
            await setup.SaveChangesAsync();

            var issued = await SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, account.Id, true);
            Assert.True(SystemFirstLoginWriter.LooksLikeIssuedPassword(issued.TemporaryPassword));
            using var connection = database.CreateConnection();
            string Q(string value) => database.Provider == DatabaseProvider.PostgreSql ? $"\"{value}\"" : $"[{value}]";
            var credentials = Q("SystemAccountTemporaryCredentials");
            var challenges = Q("SystemAccountFirstLoginChallenges");
            var ledger = Q("SystemAccountLifecycleAuditEntries");
            var where = $"{Q("TargetUserId")}=@target";
            var args = new { target = account.Id };
            var storedHash = await connection.QuerySingleAsync<string>(
                $"SELECT {Q("PasswordHash")} FROM {credentials} WHERE {where}", args);
            var inactive = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == account.Id);
            Assert.Null(inactive.TenantId);
            Assert.NotEqual(issued.TemporaryPassword, storedHash);
            Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Success,
                hasher.VerifyHashedPassword(inactive, storedHash, issued.TemporaryPassword));
            Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Failed,
                hasher.VerifyHashedPassword(inactive, inactive.PasswordHash, issued.TemporaryPassword));

            async Task<SystemFirstLoginWriter.LoginDecision> Resolve(string password)
            {
                await using var anonymous = new IdentityDbContext(options.Options, new TenantContext());
                return await SystemFirstLoginWriter.ResolveForLoginAsync(anonymous, hasher, new(account.UserName, password));
            }
            var invalid = (issued.TemporaryPassword[0] == 'A' ? "B" : "A") + issued.TemporaryPassword[1..];
            for (var attempt = 0; attempt < 5; attempt++)
                Assert.Equal("continue_login", (await Resolve(invalid)).Status);
            Assert.Equal(5, await connection.QuerySingleAsync<int>($"SELECT {Q("FailedAttempts")} FROM {credentials} WHERE {where}", args));
            Assert.Equal("continue_login", (await Resolve(issued.TemporaryPassword)).Status);
            var renewed = await SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, account.Id, true);
            var oldProof = await Resolve(renewed.TemporaryPassword);
            Assert.Equal("password_change_required", oldProof.Status);
            var reissued = await SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, account.Id, true);
            var proof = await Resolve(reissued.TemporaryPassword);
            Assert.Equal("password_change_required", proof.Status);
            Assert.NotNull(proof.Challenge);
            var digest = await connection.QuerySingleAsync<byte[]>(
                $"SELECT {Q("TokenHash")} FROM {challenges} WHERE {where} AND {Q("RevokedAtUtc")} IS NULL", args);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(proof.Challenge!)), digest);

            var password = "Fixture-" + Guid.NewGuid().ToString("N") + "!aA1";
            async Task Complete(SystemFirstLoginWriter.CompleteRequest req)
            {
                await using var anonymous = new IdentityDbContext(options.Options, new TenantContext());
                await SystemFirstLoginWriter.CompleteAsync(anonymous, hasher, req);
            }
            var request = new SystemFirstLoginWriter.CompleteRequest(proof.Challenge, password);
            await Assert.ThrowsAsync<SystemFirstLoginValidationException>(() => Complete(request with { Challenge = oldProof.Challenge }));
            await Assert.ThrowsAsync<SystemFirstLoginValidationException>(() => Complete(request with { NewPassword = reissued.TemporaryPassword }));
            // A grant added after verification also invalidates the proof.
            var laterGrant = new UserRole(master.Id, account.Id, role.Id);
            setup.UserRoles.Add(laterGrant);
            await setup.SaveChangesAsync();
            await Assert.ThrowsAsync<SystemFirstLoginValidationException>(() => Complete(request));
            setup.UserRoles.Remove(laterGrant);
            await setup.SaveChangesAsync();
            async Task<bool> Redeem()
            {
                try { await Complete(request); return true; }
                catch (SystemFirstLoginValidationException) { return false; }
                catch (DbUpdateConcurrencyException) { return false; }
            }
            Assert.Single((await Task.WhenAll(Redeem(), Redeem())).Where(x => x));
            await Assert.ThrowsAsync<SystemFirstLoginValidationException>(() => Complete(request));
            var activated = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == account.Id);
            Assert.True(activated.IsActive);
            Assert.Null(activated.TenantId);
            Assert.False(activated.EmailConfirmed);
            Assert.NotEqual(inactive.SecurityStamp, activated.SecurityStamp);
            Assert.NotEqual(inactive.ConcurrencyStamp, activated.ConcurrencyStamp);
            Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Success,
                hasher.VerifyHashedPassword(activated, activated.PasswordHash, password));
            Assert.False(await setup.UserRoles.IgnoreQueryFilters(["tenant"]).AnyAsync(x => x.UserId == account.Id));
            Assert.False(await setup.UserGroups.IgnoreQueryFilters(["tenant"]).AnyAsync(x => x.UserId == account.Id));
            Assert.False(await setup.UserPermissions.IgnoreQueryFilters(["tenant"]).AnyAsync(x => x.UserId == account.Id));
            foreach (var table in new[] { credentials, challenges })
                Assert.Equal(1, await connection.QuerySingleAsync<int>($"SELECT CAST(COUNT(*) AS int) FROM {table} WHERE {where} AND {Q("UsedAtUtc")} IS NOT NULL", args));
            var actions = (await connection.QueryAsync<string>($"SELECT {Q("Action")} FROM {ledger} WHERE {where}", args)).ToArray();
            Assert.Equal(1, actions.Count(x => x == "create_inactive"));
            Assert.Equal(3, actions.Count(x => x == "temp_issued"));
            Assert.Equal(2, actions.Count(x => x == "temp_verified"));
            Assert.Equal(1, actions.Count(x => x == "temp_activated"));

            // Exercise the existing versioned System lifecycle on both engines.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SystemAccountLifecycleWriter.ReadAsync(db, gateway, actor, account.Id, false));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SystemAccountLifecycleWriter.ReadAsync(db, gateway, actor, admin.Id, true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SystemAccountLifecycleWriter.ReadAsync(db, gateway, actor, foreign.Id, true));
            var lifecycle = await SystemAccountLifecycleWriter.ReadAsync(db, gateway, actor, account.Id, true);
            Assert.Equal(activated.ConcurrencyStamp, lifecycle.Version);
            var modified = await SystemAccountLifecycleWriter.ProfileAsync(db, gateway, actor, account.Id,
                new("Changed", "System", "changed@example.test", lifecycle.Version), true);
            Assert.NotEqual(lifecycle.Version, modified.Version);
            Assert.Equal("changed@example.test", modified.Email);
            Assert.Equal(account.UserName, modified.UserName);
            await Assert.ThrowsAsync<SystemAccountMutationConflictException>(() =>
                SystemAccountLifecycleWriter.ProfileAsync(db, gateway, actor, account.Id,
                    new("Again", "System", "again@example.test", lifecycle.Version), true));
            var duplicate = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
                SystemAccountLifecycleWriter.ProfileAsync(db, gateway, actor, account.Id,
                    new("Changed", "System", admin.Email, modified.Version), true));
            Assert.NotNull(duplicate);
            var changedUser = await setup.Users.AsNoTracking().SingleAsync(x => x.Id == account.Id);
            Assert.Equal(modified.Version, changedUser.ConcurrencyStamp);
            Assert.Equal("CHANGED@EXAMPLE.TEST", changedUser.NormalizedEmail);
            Assert.NotEqual(activated.SecurityStamp, changedUser.SecurityStamp);
            Assert.Equal(activated.PasswordHash, changedUser.PasswordHash);
            Assert.False(changedUser.EmailConfirmed);
            var unchanged = await SystemAccountLifecycleWriter.ProfileAsync(db, gateway, actor, account.Id,
                new("Changed", "System", "changed@example.test", modified.Version), true);
            Assert.Equal(modified.Version, unchanged.Version);
            var locked = await SystemAccountLifecycleWriter.LockAsync(db, gateway, actor, account.Id,
                new(true, unchanged.Version), true);
            Assert.True(locked.IsLockedOut);
            Assert.NotEqual(unchanged.Version, locked.Version);
            Assert.True((await setup.Users.AsNoTracking().SingleAsync(x => x.Id == account.Id)).LockoutEndUtc > DateTime.UtcNow.AddYears(10));
            var unlocked = await SystemAccountLifecycleWriter.LockAsync(db, gateway, actor, account.Id,
                new(false, locked.Version), true);
            Assert.False(unlocked.IsLockedOut);
            Assert.Null((await setup.Users.AsNoTracking().SingleAsync(x => x.Id == account.Id)).LockoutEndUtc);
            var suspended = await SystemAccountLifecycleWriter.StateAsync(db, gateway, actor, account.Id,
                new(false, unlocked.Version), true);
            Assert.False(suspended.IsActive);
            await Assert.ThrowsAsync<SystemAccountMutationConflictException>(() =>
                SystemAccountLifecycleWriter.StateAsync(db, gateway, actor, account.Id,
                    new(true, unlocked.Version), true));
            // Once activated, suspension is not a new pending account or reset.
            await Assert.ThrowsAsync<SystemFirstLoginTargetException>(() =>
                SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, account.Id, true));
            Assert.Equal(3, await connection.QuerySingleAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM {ledger} WHERE {where} AND {Q("Action")}='temp_issued'", args));
            var resumed = await SystemAccountLifecycleWriter.StateAsync(db, gateway, actor, account.Id,
                new(true, suspended.Version), true);
            Assert.True(resumed.IsActive);
            Assert.NotEqual(suspended.Version, resumed.Version);
            foreach (var action in new[] { "profile_updated", "locked", "unlocked", "suspended", "reactivated" })
                Assert.Equal(1, await connection.QuerySingleAsync<int>(
                    $"SELECT CAST(COUNT(*) AS int) FROM {ledger} WHERE {where} AND {Q("Action")}=@action",
                    new { target = account.Id, action }));
            var profileAudit = await connection.QuerySingleAsync<string>(
                $"SELECT {Q("ChangedFields")} FROM {ledger} WHERE {where} AND {Q("Action")}='profile_updated'", args);
            Assert.Equal("firstName,email", profileAudit);
            // Reject the final audit insert, after CAS; the profile and stamps must roll back.
            await connection.ExecuteAsync(database.Provider == DatabaseProvider.PostgreSql
                ? $"ALTER TABLE {ledger} ADD CONSTRAINT ck_test_no_profile CHECK ({Q("Action")} <> 'profile_updated') NOT VALID"
                : $"ALTER TABLE {ledger} WITH NOCHECK ADD CONSTRAINT ck_test_no_profile CHECK ({Q("Action")} <> 'profile_updated')");
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
                SystemAccountLifecycleWriter.ProfileAsync(db, gateway, actor, account.Id,
                    new("Rollback", "System", "rollback-profile@example.test", resumed.Version), true));
            var afterRollback = await SystemAccountLifecycleWriter.ReadAsync(db, gateway, actor, account.Id, true);
            Assert.Equal(resumed.Version, afterRollback.Version);
            Assert.Equal(resumed.Email, afterRollback.Email);
            await connection.ExecuteAsync($"ALTER TABLE {ledger} DROP CONSTRAINT ck_test_no_profile");

            // Direct role membership and tri-state user overrides use the
            // actual existing transaction/audit writers on both providers.
            var operatorRole = new Role(master.Id, "Fixture operator", null) { Scope = RoleScope.System };
            var tenantRole = new Role(master.Id, "Fixture tenant role", null) { Scope = RoleScope.Tenant };
            var directPermission = new Permission { Code = "FIXTURE.DIRECT", Name = "Fixture permission", IsActive = true };
            var reservedPermission = new Permission { Code = "ROLES.FIXTURE", Name = "Reserved", IsActive = true };
            setup.AddRange(operatorRole, tenantRole, directPermission, reservedPermission);
            await setup.SaveChangesAsync();
            var roleWriter = new PlatformUserRoleWriteService(db, gateway, scope,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlatformUserRoleWriteService>.Instance);
            var permissionWriter = new PlatformUserPermissionWriteService(db, gateway, scope,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlatformUserPermissionWriteService>.Instance);
            async Task<PlatformUserGrantReader.RoleRow> ReadRole() =>
                Assert.Single((await PlatformUserGrantReader.RolesAsync(db, gateway, actor, account.Id, 1, 10, "fixture operator")).Data);
            async Task<PlatformUserGrantReader.PermissionRow> ReadPermission() =>
                Assert.Single((await PlatformUserGrantReader.PermissionsAsync(db, gateway, actor, account.Id, 1, 10, "fixture.direct")).Data);
            Assert.False((await ReadRole()).IsAssigned);
            Assert.True((await ReadRole()).CanAssign);
            Assert.Empty((await PlatformUserGrantReader.RolesAsync(db, gateway, actor, account.Id, 1, 10, "superadmin")).Data);
            Assert.Empty((await PlatformUserGrantReader.RolesAsync(db, gateway, actor, account.Id, 1, 10, "fixture tenant role")).Data);
            Assert.Empty((await PlatformUserGrantReader.PermissionsAsync(db, gateway, actor, account.Id, 1, 10, "roles.fixture")).Data);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                PlatformUserGrantReader.RolesAsync(db, gateway, actor, account.Id, 1, 101, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PlatformUserGrantReader.RolesAsync(db, gateway, actor, admin.Id, 1, 10, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PlatformUserGrantReader.PermissionsAsync(db, gateway, actor, foreign.Id, 1, 10, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                roleWriter.ChangeAsync(actor, account.Id, tenantRole.Id, true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                permissionWriter.ChangeAsync(actor, account.Id, reservedPermission.Id, true));
            Assert.True(await roleWriter.ChangeAsync(actor, account.Id, operatorRole.Id, true));
            Assert.False(await roleWriter.ChangeAsync(actor, account.Id, operatorRole.Id, true));
            Assert.True((await ReadRole()).IsAssigned);
            Assert.True(await roleWriter.ChangeAsync(actor, account.Id, operatorRole.Id, false));
            Assert.False((await ReadRole()).IsAssigned);
            Assert.Null((await ReadPermission()).IsGranted);
            Assert.True(await permissionWriter.ChangeAsync(actor, account.Id, directPermission.Id, true));
            Assert.Equal(true, (await ReadPermission()).IsGranted);
            Assert.True(await permissionWriter.ChangeAsync(actor, account.Id, directPermission.Id, false));
            Assert.Equal(false, (await ReadPermission()).IsGranted);
            Assert.False(await permissionWriter.ChangeAsync(actor, account.Id, directPermission.Id, false));
            Assert.True(await permissionWriter.ChangeAsync(actor, account.Id, directPermission.Id, null));
            Assert.Null((await ReadPermission()).IsGranted);
            var grantLedger = Q("PlatformGrantAuditEntries");
            Assert.Equal(5, await connection.QuerySingleAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM {grantLedger} WHERE {Q("TargetId")}=@target", args));

            // Exercise the existing audited group write path and the new bounded
            // membership catalog against the same real provider.
            var group = new Group { TenantId = master.Id, Name = "Fixture members", NormalizedName = "FIXTURE MEMBERS" };
            var foreignGroup = new Group { TenantId = other.Id, Name = "Foreign", NormalizedName = "FOREIGN" };
            var inactiveGroup = new Group { TenantId = master.Id, Name = "Inactive", NormalizedName = "INACTIVE", IsActive = false };
            var reservedGroup = new Group { TenantId = master.Id, Name = "Reserved", NormalizedName = "RESERVED" };
            setup.AddRange(group, foreignGroup, inactiveGroup, reservedGroup);
            setup.GroupRoles.Add(new GroupRole { TenantId = master.Id, GroupId = reservedGroup.Id, RoleId = role.Id });
            await setup.SaveChangesAsync();
            var memberWriter = new PlatformGroupMembershipWriteExecutor(gateway, db, scope,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlatformGroupMembershipWriteExecutor>.Instance);
            var memberRemoval = new PlatformGroupMembershipRemovalService(db, gateway, scope,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlatformGroupMembershipRemovalService>.Instance);
            async Task<PlatformGroupMemberCatalog.Row> ReadMember(Guid groupId) =>
                Assert.Single((await PlatformGroupMemberCatalog.ReadAsync(db, gateway, actor, groupId, 1, 10, account.UserName)).Data);
            Task AddMember(Guid userId) => memberWriter.ExecuteAsync(actor, group.Id, new[] { userId },
                () => new Modules.System.Identity.Application.Features.Groups.Commands.AddGroupMembersCommandHandler(db)
                    .Handle(new() { GroupId = group.Id, StorageTenantId = master.Id, UserIds = [userId] }, default));
            Assert.False((await ReadMember(group.Id)).IsMember);
            Assert.True((await ReadMember(group.Id)).CanAssign);
            Assert.False((await ReadMember(inactiveGroup.Id)).CanAssign);
            Assert.False((await ReadMember(reservedGroup.Id)).CanAssign);
            Assert.False((await ReadMember(reservedGroup.Id)).CanRemove);
            Assert.Empty((await PlatformGroupMemberCatalog.ReadAsync(db, gateway, actor, group.Id, 1, 10, foreign.UserName)).Data);
            Assert.False(Assert.Single((await PlatformGroupMemberCatalog.ReadAsync(db, gateway, actor, group.Id, 1, 10, admin.UserName)).Data).CanAssign);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PlatformGroupMemberCatalog.ReadAsync(db, gateway, actor, foreignGroup.Id, 1, 10, null));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                PlatformGroupMemberCatalog.ReadAsync(db, gateway, actor, group.Id, 1, 101, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => AddMember(foreign.Id));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => AddMember(admin.Id));
            await AddMember(account.Id);
            await AddMember(account.Id);
            Assert.True((await ReadMember(group.Id)).IsMember);
            Assert.True(await memberRemoval.RevokeAsync(actor, group.Id, account.Id));
            Assert.False(await memberRemoval.RevokeAsync(actor, group.Id, account.Id));
            Assert.False((await ReadMember(group.Id)).IsMember);
            Assert.Equal(2, await connection.QuerySingleAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM {grantLedger} WHERE {Q("TargetId")}=@groupId AND {Q("RelatedId")}=@target", new { groupId = group.Id, target = account.Id }));

            // The same provider contract exercises actual group-role writes and reads.
            var selfGroup = new Group { TenantId = master.Id, Name = "Actor group", NormalizedName = "ACTOR GROUP" };
            var invalidMemberGroup = new Group { TenantId = master.Id, Name = "Invalid members", NormalizedName = "INVALID MEMBERS" };
            setup.AddRange(selfGroup, invalidMemberGroup);
            setup.UserGroups.AddRange(
                new UserGroup { TenantId = master.Id, GroupId = selfGroup.Id, UserId = admin.Id },
                new UserGroup { TenantId = master.Id, GroupId = invalidMemberGroup.Id, UserId = foreign.Id });
            await setup.SaveChangesAsync();
            var groupRoleWriter = new PlatformGroupRoleWriteService(db, gateway, scope,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlatformGroupRoleWriteService>.Instance);
            async Task<PlatformGroupRoleCatalog.Row> ReadGroupRole(Guid groupId) =>
                Assert.Single((await PlatformGroupRoleCatalog.ReadAsync(db, gateway, actor, groupId, 1, 10, "fixture operator")).Data);
            Assert.False((await ReadGroupRole(group.Id)).IsAssigned);
            Assert.True((await ReadGroupRole(group.Id)).CanAssign);
            Assert.False((await ReadGroupRole(inactiveGroup.Id)).CanAssign);
            Assert.False((await ReadGroupRole(reservedGroup.Id)).CanRemove);
            Assert.False((await ReadGroupRole(selfGroup.Id)).CanRemove);
            Assert.False((await ReadGroupRole(invalidMemberGroup.Id)).CanAssign);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                groupRoleWriter.ChangeAsync(actor, selfGroup.Id, operatorRole.Id, true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                groupRoleWriter.ChangeAsync(actor, invalidMemberGroup.Id, operatorRole.Id, true));
            Assert.Empty((await PlatformGroupRoleCatalog.ReadAsync(db, gateway, actor, group.Id, 1, 10, "fixture tenant role")).Data);
            Assert.Empty((await PlatformGroupRoleCatalog.ReadAsync(db, gateway, actor, group.Id, 1, 10, "superadmin")).Data);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PlatformGroupRoleCatalog.ReadAsync(db, gateway, actor, foreignGroup.Id, 1, 10, null));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                PlatformGroupRoleCatalog.ReadAsync(db, gateway, actor, group.Id, 1, 101, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                groupRoleWriter.ChangeAsync(actor, group.Id, tenantRole.Id, true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                groupRoleWriter.ChangeAsync(actor, reservedGroup.Id, operatorRole.Id, true));
            Assert.True(await groupRoleWriter.ChangeAsync(actor, group.Id, operatorRole.Id, true));
            Assert.False(await groupRoleWriter.ChangeAsync(actor, group.Id, operatorRole.Id, true));
            Assert.True((await ReadGroupRole(group.Id)).IsAssigned);
            Assert.True(await groupRoleWriter.ChangeAsync(actor, group.Id, operatorRole.Id, false));
            Assert.False(await groupRoleWriter.ChangeAsync(actor, group.Id, operatorRole.Id, false));
            Assert.False((await ReadGroupRole(group.Id)).IsAssigned);
            Assert.Equal(2, await connection.QuerySingleAsync<int>(
                $"SELECT CAST(COUNT(*) AS int) FROM {grantLedger} WHERE {Q("TargetId")}=@groupId AND {Q("RelatedId")}=@roleId AND {Q("Kind")}='GroupRole'", new { groupId = group.Id, roleId = operatorRole.Id }));

            // Read only persisted Master grant audit events, not current assignments.
            // A deliberately foreign ledger row is a negative scope fixture.
            var foreignAuditId = Guid.NewGuid();
            await connection.ExecuteAsync(
                $"INSERT INTO {grantLedger} ({Q("Id")}, {Q("TenantId")}, {Q("ActorUserId")}, {Q("Kind")}, {Q("TargetId")}, {Q("RelatedId")}, {Q("Action")}) VALUES (@id,@tenant,@actor,'UserPermission',@target,@related,'allow')",
                new { id = foreignAuditId, tenant = other.Id, actor = admin.Id, target = account.Id, related = directPermission.Id });
            var firstAudit = await PlatformGrantAuditReader.ReadAsync(db, gateway, actor, 1, 2, null);
            var secondAudit = await PlatformGrantAuditReader.ReadAsync(db, gateway, actor, 2, 2, null);
            Assert.Equal(9, firstAudit.TotalCount);
            Assert.Equal(5, firstAudit.TotalPages);
            Assert.Equal(2, firstAudit.Data.Count);
            Assert.Empty(firstAudit.Data.Select(x => x.Id).Intersect(secondAudit.Data.Select(x => x.Id)));
            var permissionAudit = await PlatformGrantAuditReader.ReadAsync(db, gateway, actor, 1, 10, "USERPERMISSION");
            Assert.Equal(3, permissionAudit.TotalCount);
            Assert.All(permissionAudit.Data, x => Assert.Equal(admin.Id, x.ActorUserId));
            Assert.Contains(permissionAudit.Data, x => x.Action == "allow" && x.CurrentGrant == true);
            Assert.Contains(permissionAudit.Data, x => x.Action == "deny" && x.CurrentGrant == false);
            Assert.Contains(permissionAudit.Data, x => x.Action == "clear" && x.CurrentGrant == null);
            Assert.All(permissionAudit.Data, x => Assert.Equal(DateTimeKind.Utc, x.OccurredAtUtc.Kind));
            Assert.Empty((await PlatformGrantAuditReader.ReadAsync(db, gateway, actor, 1, 10, foreignAuditId.ToString())).Data);
            Assert.Equal(2, (await PlatformGrantAuditReader.ReadAsync(db, gateway, actor, 1, 10, operatorRole.Id.ToString())).Data.Count(x => x.Kind == "GroupRole"));
            Assert.Empty((await PlatformGrantAuditReader.ReadAsync(db, gateway, actor, 20, 10, null)).Data);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                PlatformGrantAuditReader.ReadAsync(db, gateway, actor, 1, 101, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PlatformGrantAuditReader.ReadAsync(db, gateway, new ClaimsPrincipal(), 1, 10, null));

            // Read the actual committed lifecycle rows, preserving null state and UTC.
            var lifecyclePage = await PlatformGrantAuditReader.ReadLifecycleAsync(db, gateway, actor, 1, 100, account.Id.ToString());
            Assert.NotEmpty(lifecyclePage.Data);
            Assert.All(lifecyclePage.Data, x => Assert.Equal(account.Id, x.TargetUserId));
            Assert.Contains(lifecyclePage.Data, x => x.Action == "temp_activated");
            Assert.Contains(lifecyclePage.Data, x => x.Action == "suspended" && x.PreviousIsActive == true && x.CurrentIsActive == false);
            Assert.Single((await PlatformGrantAuditReader.ReadLifecycleAsync(db, gateway, actor, 1, 10, "profile_updated")).Data);
            Assert.Empty((await PlatformGrantAuditReader.ReadLifecycleAsync(db, gateway, actor, 1, 10, foreign.Id.ToString())).Data);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PlatformGrantAuditReader.ReadLifecycleAsync(db, gateway, new ClaimsPrincipal(), 1, 10, null));

            // Record two denials through the real independent writer.
            const string denialRoute = "/api/System/Admins/{id}";
            DefaultHttpContext DeniedRequest(bool authenticated)
            {
                var http = new DefaultHttpContext();
                http.Request.Method = "GET";
                http.Request.Path = "/api/System/Admins/private-value";
                http.Request.QueryString = new QueryString("?private=not-stored");
                http.SetEndpoint(new Microsoft.AspNetCore.Routing.RouteEndpoint(
                    _ => Task.CompletedTask,
                    Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse(denialRoute), 0,
                    EndpointMetadataCollection.Empty, "Fixture"));
                if (authenticated) http.User = actor;
                return http;
            }
            using var denialFactory = database.CreateConnection();
            var denialWriter = new PlatformAccessDenialAudit(denialFactory);
            await denialWriter.RecordAsync(DeniedRequest(false), true, default);
            await denialWriter.RecordAsync(DeniedRequest(true), false, default);
            var denialLedger = Q("PlatformAccessDenialAuditEntries");
            await connection.ExecuteAsync(
                $"INSERT INTO {denialLedger} ({Q("Id")}, {Q("TenantId")}, {Q("HttpMethod")}, {Q("RouteTemplate")}, {Q("Outcome")}) VALUES (@id,@tenant,'GET',@route,'forbidden')",
                new { id = Guid.NewGuid(), tenant = other.Id, route = denialRoute });
            var denialPage = await PlatformGrantAuditReader.ReadDenialsAsync(db, gateway, actor, 1, 10, "admins");
            Assert.Equal(2, denialPage.TotalCount);
            Assert.All(denialPage.Data, x => Assert.Equal(denialRoute, x.RouteTemplate));
            Assert.Contains(denialPage.Data, x => x.Outcome == "challenge" && x.ActorUserId == null);
            Assert.Contains(denialPage.Data, x => x.Outcome == "forbidden" && x.ActorUserId == admin.Id);
            Assert.Single((await PlatformGrantAuditReader.ReadDenialsAsync(db, gateway, actor, 1, 10, admin.Id.ToString())).Data);
            Assert.Empty((await PlatformGrantAuditReader.ReadDenialsAsync(db, gateway, actor, 1, 10, "private-value")).Data);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                PlatformGrantAuditReader.ReadDenialsAsync(db, gateway, actor, 1, 101, null));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                PlatformGrantAuditReader.ReadDenialsAsync(db, gateway, new ClaimsPrincipal(), 1, 10, null));

            // The same role tree and audited replacement work on both real engines.
            var rolePermissionTree = new RolePermissionTreeQueryHandler(db);
            async Task<RolePermissionTreeResponseDto> ReadRoleTree(Guid roleId)
            {
                using var authorized = await gateway.BeginAsync(actor, roleId);
                return await rolePermissionTree.Handle(new RolePermissionsTreeQuery { RoleId = roleId }, default);
            }
            var tree = await ReadRoleTree(operatorRole.Id);
            Assert.Contains(tree.UncategorizedPermissions, x => x.Id == directPermission.Id);
            Assert.Empty(tree.SelectedPermissionIds);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ReadRoleTree(tenantRole.Id));
            var rolePermissionWriter = new PlatformRoleWriteExecutor(gateway, db, scope,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PlatformRoleWriteExecutor>.Instance);
            async Task ReplaceRolePermissions(Guid[] desired, Guid[] baseline)
            {
                var command = new UpdateRolePermissionsCommand
                {
                    StorageTenantId = master.Id, RoleId = operatorRole.Id, PermissionIds = desired.ToList()
                };
                await rolePermissionWriter.ExecuteAsync(actor, "roles.permissions.replace",
                    () => new UpdateRolePermissionsCommandHandler(db).Handle(command, default), operatorRole.Id,
                    expectedPermissionIds: desired, expectedCurrentPermissionIds: baseline);
            }
            await ReplaceRolePermissions([directPermission.Id], []);
            Assert.Equal(directPermission.Id, Assert.Single((await ReadRoleTree(operatorRole.Id)).SelectedPermissionIds));
            await Assert.ThrowsAsync<PlatformRoleGrantConflictException>(() => ReplaceRolePermissions([], []));
            await ReplaceRolePermissions([directPermission.Id], [directPermission.Id]);
            await ReplaceRolePermissions([], [directPermission.Id]);
            Assert.Empty((await ReadRoleTree(operatorRole.Id)).SelectedPermissionIds);
            Assert.Equal(2, (await PlatformGrantAuditReader.ReadAsync(db, gateway, actor, 1, 100,
                operatorRole.Id.ToString())).Data.Count(x => x.Kind == "RolePermission"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rolePermissionWriter.ExecuteAsync(
                actor, "roles.permissions.replace", () => Task.CompletedTask, tenantRole.Id));

            var rollback = await SystemPendingAccountWriter.CreateAsync(db, gateway, hasher, actor,
                new("rollback.system", "rollback@example.test", "Rollback", "System"), true);
            Assert.False(Assert.Single((await PlatformGroupMemberCatalog.ReadAsync(db, gateway, actor, group.Id, 1, 10, rollback.UserName)).Data).CanAssign);
            var pendingRole = Assert.Single((await PlatformUserGrantReader.RolesAsync(db, gateway, actor, rollback.Id, 1, 10, "fixture operator")).Data);
            Assert.False(pendingRole.CanAssign);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => roleWriter.ChangeAsync(actor, rollback.Id, operatorRole.Id, true));
            var pendingView = await SystemAccountLifecycleWriter.ReadAsync(db, gateway, actor, rollback.Id, true);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SystemAccountLifecycleWriter.StateAsync(db, gateway, actor, rollback.Id, new(true, pendingView.Version), true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SystemAccountLifecycleWriter.LockAsync(db, gateway, actor, rollback.Id, new(true, pendingView.Version), true));
            var beforeChange = await SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, rollback.Id, true);
            SystemFirstLoginWriter.StartResult beforeChangeProof;
            await using (var anonymous = new IdentityDbContext(options.Options, new TenantContext()))
                beforeChangeProof = await SystemFirstLoginWriter.StartAsync(anonymous, hasher, new(rollback.UserName, beforeChange.TemporaryPassword));
            var editedPending = await SystemAccountLifecycleWriter.ProfileAsync(db, gateway, actor, rollback.Id,
                new("Edited", "System", "rollback-updated@example.test", pendingView.Version), true);
            Assert.False(editedPending.IsActive);
            await Assert.ThrowsAsync<SystemFirstLoginValidationException>(() => Complete(new(beforeChangeProof.Challenge, password)));
            var rollbackIssued = await SystemFirstLoginWriter.IssueAsync(db, gateway, hasher, actor, rollback.Id, true);
            SystemFirstLoginWriter.StartResult rollbackProof;
            await using (var anonymous = new IdentityDbContext(options.Options, new TenantContext()))
                rollbackProof = await SystemFirstLoginWriter.StartAsync(anonymous, hasher, new(rollback.UserName, rollbackIssued.TemporaryPassword));
            // Keep the ledger readable for eligibility checks, but reject the
            // final append to exercise rollback after the User/proof writes.
            await connection.ExecuteAsync(database.Provider == DatabaseProvider.PostgreSql
                ? $"ALTER TABLE {ledger} ADD CONSTRAINT ck_test_no_activation CHECK ({Q("Action")} <> 'temp_activated') NOT VALID"
                : $"ALTER TABLE {ledger} WITH NOCHECK ADD CONSTRAINT ck_test_no_activation CHECK ({Q("Action")} <> 'temp_activated')");
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => Complete(new(rollbackProof.Challenge, password)));
            Assert.False((await setup.Users.AsNoTracking().SingleAsync(x => x.Id == rollback.Id)).IsActive);
            foreach (var table in new[] { credentials, challenges })
                Assert.Equal(0, await connection.QuerySingleAsync<int>(
                    $"SELECT CAST(COUNT(*) AS int) FROM {table} WHERE {where} AND {Q("UsedAtUtc")} IS NOT NULL", new { target = rollback.Id }));
        }
        finally
        {
            setup.ChangeTracker.Clear();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Menu_hierarchy_reorder_and_leaf_delete_are_provider_neutral()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var master = DefaultSeedData.CreateMasterTenant();
        var actor = new User(Guid.NewGuid(), null, "menu.actor", "menu@example.test", "Test", "Menu", UserType.System)
        {
            IsActive = true, NormalizedUserName = "MENU.ACTOR", NormalizedEmail = "MENU@EXAMPLE.TEST",
            PasswordHash = "fixture"
        };
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(actor.Id, master.Id)));
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await db.Database.MigrateAsync();
            db.Tenants.Add(master);
            db.Users.Add(actor);
            await db.SaveChangesAsync();

            var category = new MenuCategory(Guid.NewGuid()) { Title = "Fixture", Order = 1, IsActive = true };
            var other = new MenuCategory(Guid.NewGuid()) { Title = "Other", Order = 2, IsActive = true };
            db.MenuCategories.AddRange(category, other);
            var parent = new Menu(Guid.NewGuid()) { CategoryId = category.Id, Title = "Parent", Icon = "menu", Order = 1, IsActive = true };
            var child = new Menu(Guid.NewGuid()) { CategoryId = category.Id, ParentId = parent.Id, Title = "Child", Icon = "menu", Order = 1, IsActive = true };
            var sibling = new Menu(Guid.NewGuid()) { CategoryId = category.Id, ParentId = parent.Id, Title = "Sibling", Icon = "menu", Order = 2, IsActive = true };
            var foreign = new Menu(Guid.NewGuid()) { CategoryId = other.Id, Title = "Foreign", Icon = "menu", Order = 1, IsActive = true };
            db.Menus.AddRange(parent, child, sibling, foreign);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var originalVersion = Convert.ToBase64String((await db.Menus.AsNoTracking().SingleAsync(x => x.Id == child.Id)).RowVersion);
            var categoryVersion = Convert.ToBase64String((await db.MenuCategories.AsNoTracking().SingleAsync(x => x.Id == category.Id)).RowVersion);
            var reorder = new Modules.System.Identity.Application.Features.Menus.Commands.MenuReorderCommandHandler(db);
            async Task Reject(Guid second, Guid? secondParent)
            {
                await Assert.ThrowsAsync<FluentValidation.ValidationException>(() => reorder.Handle(new()
                {
                    CategoryId = category.Id,
                    Items = [
                        new() { Id = child.Id, ParentId = parent.Id, Order = 9 },
                        new() { Id = second, ParentId = secondParent, Order = 3 }
                    ]
                }, default));
                Assert.Equal((short)1, (await db.Menus.AsNoTracking().SingleAsync(x => x.Id == child.Id)).Order);
            }
            await Reject(foreign.Id, null);
            await Reject(sibling.Id, child.Id);
            await Reject(child.Id, parent.Id);

            await reorder.Handle(new()
            {
                CategoryId = category.Id,
                Items = [new() { Id = child.Id, ParentId = parent.Id, Order = 2, ExpectedVersion = originalVersion },
                    new() { Id = sibling.Id, ParentId = parent.Id, Order = 1 }]
            }, default);
            Assert.Equal((short)2, (await db.Menus.AsNoTracking().SingleAsync(x => x.Id == child.Id)).Order);

            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<Modules.System.Identity.Application.Features.Menus.MenuWriteConflictException>(() => reorder.Handle(new()
            {
                CategoryId = category.Id,
                Items = [new() { Id = sibling.Id, ParentId = parent.Id, Order = 8 },
                    new() { Id = child.Id, ParentId = parent.Id, Order = 9, ExpectedVersion = originalVersion }]
            }, default));
            Assert.Equal((short)1, (await db.Menus.AsNoTracking().SingleAsync(x => x.Id == sibling.Id)).Order);
            var update = new Modules.System.Identity.Application.Features.Menus.Commands.MenuUpdateCommandHandler(db);
            await Assert.ThrowsAsync<Modules.System.Identity.Application.Features.Menus.MenuWriteConflictException>(() => update.Handle(new()
            {
                Id = child.Id, CategoryId = category.Id, ParentId = parent.Id, Title = "Stale", ExpectedVersion = originalVersion
            }, default));
            await Assert.ThrowsAsync<FluentValidation.ValidationException>(() => update.Handle(new()
            {
                Id = parent.Id, CategoryId = category.Id, ParentId = child.Id, Title = "Cycle", Icon = "menu"
            }, default));
            await Assert.ThrowsAsync<FluentValidation.ValidationException>(() => update.Handle(new()
            {
                Id = child.Id, CategoryId = category.Id, ParentId = foreign.Id, Title = "Cross scope", Icon = "menu"
            }, default));

            var delete = new Modules.System.Identity.Application.Features.Menus.Commands.MenuDeleteCommandHandler(db);
            await Assert.ThrowsAsync<Modules.System.Identity.Application.Features.Menus.Commands.MenuHasChildrenException>(() => delete.Handle(new(parent.Id), default));
            Assert.True(await db.Menus.AnyAsync(x => x.Id == parent.Id));
            await Assert.ThrowsAsync<Modules.System.Identity.Application.Features.Menus.MenuWriteConflictException>(() => delete.Handle(new(child.Id, originalVersion), default));
            var currentVersion = Convert.ToBase64String((await db.Menus.AsNoTracking().SingleAsync(x => x.Id == child.Id)).RowVersion);
            await delete.Handle(new(child.Id, currentVersion), default);
            Assert.False(await db.Menus.AnyAsync(x => x.Id == child.Id));

            var categoryDelete = new Modules.System.Identity.Application.Features.MenuCategories.Commands.MenuCategoryDeleteCommandHandler(db);
            await Assert.ThrowsAsync<Modules.System.Identity.Application.Features.MenuCategories.Commands.MenuCategoryHasMenusException>(() =>
                categoryDelete.Handle(new(category.Id, categoryVersion), default));
            await Assert.ThrowsAsync<FluentValidation.ValidationException>(() =>
                categoryDelete.Handle(new(other.Id, "bad"), default));
            await delete.Handle(new(foreign.Id), default);
            var otherVersion = Convert.ToBase64String((await db.MenuCategories.AsNoTracking().SingleAsync(x => x.Id == other.Id)).RowVersion);
            await categoryDelete.Handle(new(other.Id, otherVersion), default);
            Assert.False(await db.MenuCategories.AnyAsync(x => x.Id == other.Id));
            Assert.True(await db.MenuCategories.AnyAsync(x => x.Id == category.Id));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task System_registry_reviewed_apply_and_crud_ui_projection_are_provider_neutral()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext), typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var master = DefaultSeedData.CreateMasterTenant();
        var actor = new User(Guid.NewGuid(), null, "registry.actor", "registry@example.test", "Test", "Registry", UserType.System)
        {
            IsActive = true, NormalizedUserName = "REGISTRY.ACTOR", NormalizedEmail = "REGISTRY@EXAMPLE.TEST",
            PasswordHash = "fixture"
        };
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(actor.Id, master.Id)));
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await db.Database.MigrateAsync();
            db.Tenants.Add(master);
            db.Users.Add(actor);
            await db.SaveChangesAsync();

            var accountMapper = new AutoMapper.MapperConfiguration(cfg =>
                cfg.CreateMap<User, Modules.System.Identity.Application.Features.Users.Queries.UserGetByIdDto>()
                    .ForMember(x => x.Avatar, opt => opt.MapFrom(x => x.ImageId))).CreateMapper();
            var accountDetails = new Modules.System.Identity.Application.Features.Users.Queries.UserGetByIdQueryHandler(accountMapper, db);
            Assert.Equal(actor.Id, (await accountDetails.Handle(new(actor.Id, UserType.System), default)).Id);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => accountDetails.Handle(new(actor.Id, UserType.Tenant), default));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => accountDetails.Handle(new(Guid.NewGuid(), UserType.System), default));

            // The installation tenant is not mutable through generic tenant administration.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new Modules.System.Identity.Application.Features.Tenants.Commands.TenantChangeStateCommandHandler(db)
                    .Handle(new(master.Id), default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new Modules.System.Identity.Application.Features.Tenants.Commands.TenantDeleteCommandHandler(db)
                    .Handle(new(master.Id), default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new Modules.System.Identity.Application.Features.Tenants.Commands.TenantUpdateCommandHandler(db, null!)
                    .Handle(new() { Id = master.Id, Name = "Changed", Slug = "changed", IsActive = false }, default));
            Assert.True((await db.Tenants.AsNoTracking().SingleAsync(x => x.Id == master.Id)).IsActive);

            var registry = new FeatureRegistrySyncService(db, new Microsoft.AspNetCore.Routing.DefaultEndpointDataSource([]));
            var preview = await registry.PreviewAsync();
            Assert.True(preview.CanApply);
            Assert.True(preview.HasPending);
            var rejected = await registry.ApplyReviewedAsync(new string('0', 64));
            Assert.NotEqual(new string('0', 64), rejected.Fingerprint);
            Assert.Empty(await db.UiResources.AsNoTracking().ToListAsync());
            var applied = await registry.ApplyReviewedAsync(preview.Fingerprint);
            Assert.Equal(preview.Fingerprint, applied.Fingerprint);
            db.ChangeTracker.Clear();
            var after = await registry.PreviewAsync();
            Assert.False(after.HasPending);
            Assert.NotEqual(preview.Fingerprint, after.Fingerprint);
            Assert.Equal(after.Fingerprint, (await registry.ApplyReviewedAsync(preview.Fingerprint)).Fingerprint);
            Assert.Equal(after.Fingerprint, (await registry.ApplyReviewedAsync(after.Fingerprint)).Fingerprint);

            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(OpenIddictConstants.Claims.Subject, actor.Id.ToString()),
                new Claim("account_type", "system")
            }, "fixture"));
            var access = new CurrentSystemUiAccessService(db);
            async Task<bool> Allowed(string key) => await access.IsAllowedAsync(principal, key);
            Assert.False(await Allowed("system.roles"));
            Assert.False(await Allowed("system.roles.create"));
            var read = await db.Permissions.SingleAsync(x => x.Code == "ROLES.READ");
            var create = await db.Permissions.SingleAsync(x => x.Code == "ROLES.CREATE");
            var state = await db.Permissions.SingleAsync(x => x.Code == "ROLES.CHANGE-STATE");
            var edit = await db.Permissions.SingleAsync(x => x.Code == "PERMISSIONS.UPDATE");
            var permissionRead = await db.Permissions.SingleAsync(x => x.Code == "PERMISSIONS.READ");
            var grants = new[] { create, state, edit, permissionRead }.Select(p => new UserPermission(Guid.NewGuid())
            {
                TenantId = master.Id, UserId = actor.Id, PermissionId = p.Id, IsGranted = true
            });
            db.UserPermissions.AddRange(grants);
            await db.SaveChangesAsync();
            Assert.False(await Allowed("system.roles.create")); // parent READ missing
            Assert.True(await Allowed("system.permissions.edit"));
            Assert.True(await Allowed("system.permissions.resource-edit"));
            db.UserPermissions.Add(new UserPermission(Guid.NewGuid())
            {
                TenantId = master.Id, UserId = actor.Id, PermissionId = read.Id, IsGranted = true
            });
            await db.SaveChangesAsync();
            Assert.True(await Allowed("system.roles.create"));
            Assert.True(await Allowed("system.roles.action.change-state"));
            Assert.False(await Allowed("system.roles.edit"));
            var stateGrant = await db.UserPermissions.IgnoreQueryFilters(["tenant"])
                .SingleAsync(x => x.UserId == actor.Id && x.PermissionId == state.Id);
            stateGrant.IsGranted = false;
            await db.SaveChangesAsync();
            Assert.False(await Allowed("system.roles.action.change-state"));
            Assert.True(await Allowed("system.roles.create"));
            var ui = await db.UiResources.SingleAsync(x => x.Key == "system.roles.create");
            ui.IsActive = false;
            await db.SaveChangesAsync();
            Assert.False(await Allowed("system.roles.create"));

            // The new Control Tower action is independently revocable and defaults inactive.
            var traceUi = await db.UiResources.SingleAsync(x => x.Key == "system.control-tower.action.read-trace");
            Assert.False(traceUi.IsActive);
            var towerRead = await db.Permissions.SingleAsync(x => x.Code == "CONTROL-TOWER.READ");
            var traceRead = await db.Permissions.SingleAsync(x => x.Code == "CONTROL-TOWER.TRACES.READ");
            db.UserPermissions.AddRange(new[] { towerRead, traceRead }.Select(p => new UserPermission(Guid.NewGuid())
            {
                TenantId = master.Id, UserId = actor.Id, PermissionId = p.Id, IsGranted = true
            }));
            await db.SaveChangesAsync();
            Assert.True(await Allowed("system.control-tower"));
            Assert.False(await Allowed("system.control-tower.action.read-trace"));
            traceUi.IsActive = true;
            await db.SaveChangesAsync();
            Assert.True(await Allowed("system.control-tower.action.read-trace"));
            var traceGrant = await db.UserPermissions.IgnoreQueryFilters(["tenant"])
                .SingleAsync(x => x.UserId == actor.Id && x.PermissionId == traceRead.Id);
            traceGrant.IsGranted = false;
            await db.SaveChangesAsync();
            Assert.False(await Allowed("system.control-tower.action.read-trace"));

            // Legacy sync must not create aliases for Registry-owned endpoints.
            var resource = await db.Resources.SingleAsync(x => x.Code == "roles");
            Microsoft.AspNetCore.Routing.RouteEndpoint Endpoint(string route, bool registered)
            {
                var builder = new Microsoft.AspNetCore.Routing.RouteEndpointBuilder(_ => Task.CompletedTask,
                    Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse(route), 0);
                builder.Metadata.Add(new Microsoft.AspNetCore.Http.TagsAttribute("roles"));
                builder.Metadata.Add(new Microsoft.AspNetCore.Routing.HttpMethodMetadata(["GET"]));
                if (registered) builder.Metadata.Add(new FeatureEndpointMetadata(
                    "SYSTEM.ROLES.DETAIL", "roles", "ROLES.READ", "Detail"));
                return (Microsoft.AspNetCore.Routing.RouteEndpoint)builder.Build();
            }
            var legacySync = new global::Modules.System.Identity.Application.Features.ApiResources.Services.ApiResourceSyncService(
                new Microsoft.AspNetCore.Routing.DefaultEndpointDataSource([
                    Endpoint("/api/system/roles/{id}", true), Endpoint("/api/custom/roles", false)
                ]), db);
            await legacySync.SyncMinimalApiResourcesAsync(resource.Id);
            var custom = Assert.Single(await db.ApiResources.Where(x => x.ResourceId == resource.Id).ToListAsync());
            Assert.Equal("CUSTOM.ROLES.GET", custom.Key);
            custom.IsActive = false;
            custom.IsDeprecated = true;
            await db.SaveChangesAsync();
            await legacySync.SyncMinimalApiResourcesAsync(resource.Id);
            var persisted = Assert.Single(await db.ApiResources.AsNoTracking().Where(x => x.ResourceId == resource.Id).ToListAsync());
            Assert.False(persisted.IsActive);
            Assert.True(persisted.IsDeprecated);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => legacySync.SyncMinimalApiResourcesAsync(Guid.NewGuid()));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class InvitationFixtureSender : ITenantInvitationSender
    {
        public bool IsConfigured { get; init; } = true;
        public bool Fail { get; init; }
        public string? Token { get; private set; }
        public string? Recipient { get; private set; }
        public string? Slug { get; private set; }
        public Func<string, Task>? BeforeSubmit { get; set; }
        public async Task SendAsync(string recipientEmail, string tenantSlug, string token, CancellationToken cancellationToken)
        {
            Token = token;
            Recipient = recipientEmail;
            Slug = tenantSlug;
            if (BeforeSubmit is not null) await BeforeSubmit(token);
            if (Fail) throw new InvalidOperationException("Synthetic mail failure.");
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

    // Exercise actual EF SQL predicates, including forged detached originals,
    // on a separate synthetic product database. No template migration changes.
    private static async Task VerifyOperationalBranchPersistenceAsync(
        TenantOperationalBranchScope selected, TenantOperationalBranchScope readOnly,
        TenantOperationalBranchScope siblingScope, Guid otherTenant)
    {
        var otherBranch = siblingScope.BranchId;
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<OperationalProbeContext>();
        database.ConfigureContext(options, "OperationalProbe", typeof(OperationalProbeContext),
            typeof(OperationalProbeContext).Assembly.FullName);
        await using var setup = new OperationalProbeContext(options.Options);
        var scopedOptions = new DbContextOptionsBuilder<ScopedOperationalProbeContext>();
        database.ConfigureContext(scopedOptions, "OperationalProbe", typeof(ScopedOperationalProbeContext),
            typeof(ScopedOperationalProbeContext).Assembly.FullName);
        ScopedOperationalProbeContext Open(TenantOperationalBranchScope? active) =>
            new(scopedOptions.Options, active);

        var sibling = new OperationalBranchProbe { Id = Guid.NewGuid(), TenantId = selected.TenantId,
            BranchId = otherBranch, Name = "sibling" };
        // Same branch ID in another tenant intentionally tests the second predicate independently.
        var foreign = new OperationalBranchProbe { Id = Guid.NewGuid(), TenantId = otherTenant,
            BranchId = selected.BranchId, Name = "foreign" };
        var localId = Guid.NewGuid();
        try
        {
            Assert.True(await setup.Database.EnsureCreatedAsync());
            var hidden = new OperationalBranchProbe { Id = Guid.NewGuid(), TenantId = selected.TenantId,
                BranchId = selected.BranchId, Name = "hidden" };
            setup.AddRange(sibling, foreign, hidden); // isolated test fixture only, not a runtime bypass
            await setup.SaveChangesAsync();
            setup.ChangeTracker.Clear();

            // First build the cached operational model without any selection.
            // Subsequent instances must not inherit either null or the first selected branch.
            await using (var db = Open(null))
                Assert.Empty(await db.Rows.AsNoTracking().ToListAsync());
            await using (var db = Open(siblingScope))
                Assert.Equal(sibling.Id, (await db.Rows.AsNoTracking().SingleAsync()).Id);
            await using (var db = Open(selected))
            {
                Assert.Empty(await db.Rows.AsNoTracking().ToListAsync()); // hidden by the independent filter
                Assert.Equal(hidden.Id, (await db.Rows.IgnoreQueryFilters(["probe-visible"])
                    .AsNoTracking().SingleAsync()).Id);
                Assert.False(await db.Rows.AnyAsync(x => x.Id == sibling.Id || x.Id == foreign.Id));
            }

            await using (var db = Open(selected))
            {
                var local = new OperationalBranchProbe { Id = localId, Name = "local" };
                db.Add(local);
                await db.SaveChangesAsync();
                Assert.Equal(selected.TenantId, local.TenantId);
                Assert.Equal(selected.BranchId, local.BranchId);
                db.ChangeTracker.Clear();
                var loaded = await db.Rows.SingleAsync(); // implicit named scope filter
                Assert.Equal(localId, loaded.Id);
                Assert.Equal(1, await db.Rows.CountAsync());
                loaded.Name = "updated";
                Assert.Equal(1, db.SaveChanges()); // synchronous overload
                loaded.BranchId = otherBranch;
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync());
            }

            foreach (var denied in new TenantOperationalBranchScope?[] { null, readOnly })
            {
                await using var db = Open(denied);
                db.Add(new OperationalBranchProbe { Id = Guid.NewGuid(), Name = "denied" });
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync());
            }
            await using (var db = Open(selected))
            {
                db.Add(new OperationalBranchProbe { Id = Guid.NewGuid(), BranchId = otherBranch, Name = "denied" });
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.SaveChangesAsync());
            }

            // Detached payload lies about original ownership; SQL itself must
            // reject the actual row in either the other branch or other tenant.
            foreach (var target in new[] { sibling, foreign })
            {
                await using (var db = Open(selected))
                {
                    db.Update(new OperationalBranchProbe { Id = target.Id, TenantId = selected.TenantId,
                        BranchId = selected.BranchId, Name = "forged" });
                    await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
                }
                await using (var db = Open(selected))
                {
                    db.Remove(new OperationalBranchProbe { Id = target.Id, TenantId = selected.TenantId,
                        BranchId = selected.BranchId });
                    await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
                }
            }

            await using (var db = Open(selected))
            {
                var local = await selected.Restrict(db.Rows).SingleAsync();
                Assert.Equal("updated", local.Name);
                db.Remove(local);
                await db.SaveChangesAsync();
            }
            Assert.Equal(3, await setup.Rows.CountAsync());
            Assert.Equal("sibling", await setup.Rows.Where(x => x.Id == sibling.Id).Select(x => x.Name).SingleAsync());
            Assert.Equal("foreign", await setup.Rows.Where(x => x.Id == foreign.Id).Select(x => x.Name).SingleAsync());
        }
        finally
        {
            setup.ChangeTracker.Clear();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private sealed class OperationalProbeContext(DbContextOptions<OperationalProbeContext> options) : DbContext(options)
    {
        public DbSet<OperationalBranchProbe> Rows => Set<OperationalBranchProbe>();
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<OperationalBranchProbe>().HasKey(x => x.Id);
            builder.Entity<OperationalBranchProbe>().Property(x => x.Id).ValueGeneratedNever();
            OperationalBranchSaveChangesInterceptor.ConfigureModel(builder);
        }
    }

    private sealed class ScopedOperationalProbeContext(
        DbContextOptions<ScopedOperationalProbeContext> options, TenantOperationalBranchScope? active)
        : OperationalBranchDbContext(options, active)
    {
        public DbSet<OperationalBranchProbe> Rows => Set<OperationalBranchProbe>();
        protected override void ConfigureOperationalModel(ModelBuilder builder)
        {
            builder.Entity<OperationalBranchProbe>().HasKey(x => x.Id);
            builder.Entity<OperationalBranchProbe>().Property(x => x.Id).ValueGeneratedNever();
            builder.Entity<OperationalBranchProbe>().HasQueryFilter("probe-visible", x => x.Name != "hidden");
        }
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
