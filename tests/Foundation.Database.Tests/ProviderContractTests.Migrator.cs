using System.Data.Common;
using Infrastructure.Shared.Persistence;
using Hangfire;
using Hangfire.States;
using Modules.System.FileStorage.Infrastructure.Jobs;
using EraMesh.Deployment;
using Microsoft.AspNetCore.Identity;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;
using OpenIddict.EntityFrameworkCore.Models;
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
    public async Task Deployment_migrator_locks_migrates_and_bootstraps_only_explicit_core_data()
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

            values["Identity:Bff:Enabled"] = "true";
            await Assert.ThrowsAsync<InvalidOperationException>(() => DeploymentMigrationRunner.RunAsync(Config(true)));
            values[database.Provider == DatabaseProvider.PostgreSql
                ? "Identity:Bff:PostgreSql:Enabled" : "Identity:Bff:SqlServer:Enabled"] = "true";
            await Assert.ThrowsAsync<InvalidOperationException>(() => DeploymentMigrationRunner.RunAsync(Config(true)));
            Assert.Empty(await identity.Database.GetAppliedMigrationsAsync());
            values["ConnectionStrings:BffSessions"] = configurationConnection.ConnectionString;
            var first = await DeploymentMigrationRunner.RunAsync(Config(true));
            Assert.True(first.IdentityApplied > 0);
            Assert.True(first.MediaApplied > 0);
            Assert.Empty(await identity.Database.GetPendingMigrationsAsync());
            Assert.Empty(await media.Database.GetPendingMigrationsAsync());
            Assert.Empty(await identity.Users.AsNoTracking().ToListAsync());
            Assert.Empty(await identity.Tenants.AsNoTracking().ToListAsync());
            Assert.Empty(await media.Media.AsNoTracking().ToListAsync());

            // An independently configured runtime opens the installed schema
            // without any schema preparation, and sees no worker or job.
            await using var sessionConnection = (DbConnection)database.CreateConnection();
            await sessionConnection.OpenAsync();
            await BffStorageSchema.VerifyAsync(sessionConnection, database.Provider, default);
            await MediaJobStorage.VerifySchemaAsync(sessionConnection, database.Provider, default);
            await sessionConnection.CloseAsync();
            var jobs = MediaJobStorage.Create(database, prepareSchema: false);
            var statistics = jobs.GetMonitoringApi().GetStatistics();
            Assert.Equal(0, statistics.Servers);
            Assert.Equal(0, statistics.Enqueued);
            var job = new BackgroundJobClient(jobs).Create(
                Hangfire.Common.Job.FromExpression(() => ExecuteStorageProbe()), new EnqueuedState());
            Assert.False(string.IsNullOrWhiteSpace(job));

            var repeated = await DeploymentMigrationRunner.RunAsync(Config(false));
            Assert.Equal(first, repeated);
            using (var read = jobs.GetConnection())
                Assert.Equal("Enqueued", read.GetStateData(job).Name);

            // The schema-only mode above did not seed anything. Bootstrap
            // validates explicit initial credentials before touching core rows.
            values["Product:Key"] = "fixture-product";
            values["Product:DisplayName"] = "Fixture Product";
            values["Tenant:WorkspaceBaseDomain"] = "fixture.example.test";
            values["Identity:E2E:Enabled"] = "true"; // must never activate sample users in the job
            values["Identity:Bff:Enabled"] = "true";
            values["Identity:Bff:ClientId"] = "fixture-browser";
            values["Identity:Bff:ClientSecret"] = "synthetic-only-bff-client-secret-0123456789";
            values["Identity:Bff:RedirectUris:0"] = "https://fixture.example.test/signin-oidc";

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => DeploymentMigrationRunner.BootstrapAsync(Config(false)));
            Assert.Empty(await identity.Tenants.AsNoTracking().ToListAsync());
            values["Identity:Bootstrap:InitialSystemAdmin:Enabled"] = "true";
            values["Identity:Bootstrap:InitialSystemAdmin:UserName"] = "fixture-owner";
            values["Identity:Bootstrap:InitialSystemAdmin:Email"] = "owner@fixture.example.test";
            values["Identity:Bootstrap:InitialSystemAdmin:Password"] = "weak";
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => DeploymentMigrationRunner.BootstrapAsync(Config(false)));
            Assert.Empty(await identity.Tenants.AsNoTracking().ToListAsync());

            const string password = "SyntheticTest!Credential93";
            values["Identity:Bootstrap:InitialSystemAdmin:Password"] = password;
            Assert.Equal(first, await DeploymentMigrationRunner.BootstrapAsync(Config(false)));
            var master = await identity.Tenants.AsNoTracking().SingleAsync();
            Assert.Equal(DefaultSeedData.MasterTenantId, master.Id);
            Assert.Equal("fixture-product", master.Slug);
            Assert.Equal("fixture.example.test", master.Domain);
            var admin = await identity.Users.SingleAsync();
            Assert.Equal(UserType.System, admin.UserType);
            Assert.Equal("FIXTURE-OWNER", admin.NormalizedUserName);
            Assert.Equal(PasswordVerificationResult.Success,
                new PasswordHasher<User>().VerifyHashedPassword(admin, admin.PasswordHash!, password));
            Assert.Single(await identity.UserRoles.IgnoreQueryFilters(["tenant"]).AsNoTracking().ToListAsync());
            var client = await identity.Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking()
                .SingleAsync(x => x.ClientId == "fixture-browser");
            Assert.NotNull(client.ClientSecret);
            Assert.NotEqual(values["Identity:Bff:ClientSecret"], client.ClientSecret);

            // Removing install-only credentials must allow a rerun; an
            // explicitly disabled account is never revived or reset.
            var hash = admin.PasswordHash;
            admin.IsActive = false;
            await identity.SaveChangesAsync();
            identity.ChangeTracker.Clear();
            values["Identity:Bootstrap:InitialSystemAdmin:Enabled"] = "false";
            values.Remove("Identity:Bootstrap:InitialSystemAdmin:Password");
            Assert.Equal(first, await DeploymentMigrationRunner.BootstrapAsync(Config(false)));
            var after = await identity.Users.AsNoTracking().SingleAsync();
            Assert.Equal(admin.Id, after.Id);
            Assert.False(after.IsActive);
            Assert.Equal(hash, after.PasswordHash);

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
