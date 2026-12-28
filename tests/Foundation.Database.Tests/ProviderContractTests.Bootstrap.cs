using Infrastructure.Shared.Persistence.Interceptors;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;
using OpenIddict.Abstractions;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Production_bootstrap_uses_provider_migrations_and_creates_only_one_system_admin()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext),
            typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        var master = DefaultSeedData.MasterTenant;
        options.AddInterceptors(new AuditableEntityInterceptor(new SecurityFixtureUser(Guid.Empty, master.Id)));
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        try
        {
            await DbSeeder.MigrateForStartupAsync(db, isProduction: true, allowCodeUniquenessMigration: false);
            var expected = db.Database.IsSqlServer()
                ? "20261024200000_permissioncodeuniqueness"
                : "20261226212506_IdentityAuditLedgers";
            Assert.DoesNotContain(expected, await db.Database.GetAppliedMigrationsAsync());
            // Do not query the latest EF model against the deliberately older
            // schema checkpoint; the ledger itself is the rollout evidence.

            await DbSeeder.MigrateForStartupAsync(db, isProduction: true, allowCodeUniquenessMigration: true);
            Assert.Contains(expected, await db.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            db.ChangeTracker.Clear();
            db.Tenants.Add(master);
            await db.SaveChangesAsync();
            Assert.True(await InitialAccessBootstrap.SeedFreshInstallAsync(db));
            Assert.False(await InitialAccessBootstrap.SeedFreshInstallAsync(db));

            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Bootstrap:InitialSystemAdmin:Enabled"] = "true",
                ["Identity:Bootstrap:InitialSystemAdmin:UserName"] = "fixture-owner",
                ["Identity:Bootstrap:InitialSystemAdmin:Email"] = "fixture@example.test",
                ["Identity:Bootstrap:InitialSystemAdmin:Password"] = "SyntheticTest!Credential93"
            }).Build();
            var hasher = new PasswordHasher<User>();
            Assert.True(await InitialSystemAdministratorBootstrap.CreateOnceAsync(db, hasher, settings));
            db.ChangeTracker.Clear();
            var admin = await db.Users.AsNoTracking().SingleAsync();
            Assert.Equal(UserType.System, admin.UserType);
            Assert.Equal("FIXTURE-OWNER", admin.NormalizedUserName);
            Assert.True(admin.IsActive);
            Assert.Equal(PasswordVerificationResult.Success,
                hasher.VerifyHashedPassword(admin, admin.PasswordHash!, "SyntheticTest!Credential93"));
            Assert.Single(await db.UserRoles.IgnoreQueryFilters(["tenant"]).AsNoTracking()
                .Where(x => x.UserId == admin.Id && x.TenantId == master.Id).ToListAsync());

            // Restarts with bootstrap enabled never revive or create another account.
            Assert.False(await InitialSystemAdministratorBootstrap.CreateOnceAsync(db, hasher, settings));
            await DbSeeder.MigrateForStartupAsync(db, isProduction: true, allowCodeUniquenessMigration: false);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Single(await db.Users.ToListAsync());
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
