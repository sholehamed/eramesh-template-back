using EraMesh.Deployment;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Migrations.PostgreSql;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Deployment_migrator_locks_preflights_and_applies_both_module_ledgers_without_seeding()
    {
        var database = CreateDisposableDatabase();
        using var configurationConnection = database.CreateConnection();
        var values = new Dictionary<string, string?>
        {
            ["Database:Provider"] = database.Provider.ToString(),
            ["ConnectionStrings:Application"] = configurationConnection.ConnectionString
        };
        IConfiguration Config(bool approved) => new ConfigurationBuilder().AddInMemoryCollection(
            values.Append(new KeyValuePair<string, string?>(
                "Identity:PlatformPermissions:AllowCodeUniquenessMigration", approved.ToString()))).Build();

        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(identityOptions, "Identity", typeof(IdentityDbContext),
            typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        identityOptions.UseOpenIddict();
        var mediaOptions = new DbContextOptionsBuilder<AppDbContext>();
        database.ConfigureContext(mediaOptions, "mediastorage", typeof(AppDbContext),
            typeof(MediaPostgreSqlContextFactory).Assembly.FullName);
        await using var identity = new IdentityDbContext(identityOptions.Options, new TenantContext());
        await using var media = new AppDbContext(mediaOptions.Options);
        try
        {
            // Provision the disposable database itself, NOT the schema.
            await identity.Database.GetService<IRelationalDatabaseCreator>().CreateAsync();

            // A second independent job must fail immediately and do no writes.
            await using (var held = await DeploymentMigrationLock.AcquireAsync(database))
            {
                var contention = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => DeploymentMigrationRunner.RunAsync(Config(true)));
                Assert.Contains("database lock", contention.Message);
            }

            var unapproved = await Assert.ThrowsAsync<InvalidOperationException>(
                () => DeploymentMigrationRunner.RunAsync(Config(false)));
            Assert.Contains("AllowCodeUniquenessMigration", unapproved.Message);
            Assert.Empty(await identity.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await media.Database.GetAppliedMigrationsAsync());

            var first = await DeploymentMigrationRunner.RunAsync(Config(true));
            Assert.True(first.IdentityApplied > 0);
            Assert.True(first.MediaApplied > 0);
            Assert.Empty(await identity.Database.GetPendingMigrationsAsync());
            Assert.Empty(await media.Database.GetPendingMigrationsAsync());
            Assert.Empty(await identity.Users.AsNoTracking().ToListAsync());
            Assert.Empty(await identity.Tenants.AsNoTracking().ToListAsync());
            Assert.Empty(await media.Media.AsNoTracking().ToListAsync());

            var repeated = await DeploymentMigrationRunner.RunAsync(Config(false));
            Assert.Equal(first, repeated);

            // A deployment using an older artifact must not treat a newer
            // schema history as current, even with no known pending migrations.
            var future = new HistoryRow("20990101000000_FutureFixture", "11.0.1");
            var insert = media.GetService<IHistoryRepository>().GetInsertScript(future);
            await media.Database.ExecuteSqlRawAsync(insert);
            var unknown = await Assert.ThrowsAsync<InvalidOperationException>(
                () => DeploymentMigrationRunner.RunAsync(Config(true)));
            Assert.Contains("ledger", unknown.Message);
            Assert.Contains(future.MigrationId, await media.Database.GetAppliedMigrationsAsync());
        }
        finally
        {
            await identity.Database.EnsureDeletedAsync();
        }
    }
}
