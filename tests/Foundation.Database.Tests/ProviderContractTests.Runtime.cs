using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EraMesh.Deployment;
using Hangfire;
using Infrastructure.Shared.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Modules.System.Identity.Infrastructure.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Migrations.PostgreSql;
using Server;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    [Fact]
    public async Task Production_Web_host_requires_prepared_storage_and_core_seed_without_automatic_writes()
    {
        var database = CreateDisposableDatabase();
        using var connection = database.CreateConnection();
        var values = new Dictionary<string, string?>
        {
            ["Database:Provider"] = database.Provider.ToString(),
            ["ConnectionStrings:Application"] = connection.ConnectionString,
            ["ConnectionStrings:BffSessions"] = connection.ConnectionString,
            ["Product:Key"] = "runtime-fixture",
            ["Product:DisplayName"] = "Runtime Fixture",
            ["Tenant:WorkspaceBaseDomain"] = "runtime.example.test",
            ["Identity:PlatformPermissions:AllowCodeUniquenessMigration"] = "true",
            ["Identity:Bff:Enabled"] = "true",
            ["Identity:Bff:PostgreSql:Enabled"] = (database.Provider == DatabaseProvider.PostgreSql).ToString(),
            ["Identity:Bff:SqlServer:Enabled"] = (database.Provider == DatabaseProvider.SqlServer).ToString(),
            ["Identity:Bff:Authority"] = "https://runtime.example.test",
            ["Identity:Bff:ClientId"] = "runtime-browser",
            ["Identity:Bff:ClientSecret"] = "synthetic-runtime-browser-secret-0123456789",
            ["Identity:Bff:RedirectUris:0"] = "https://runtime.example.test/signin-oidc"
        };
        IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        database.ConfigureContext(options, "Identity", typeof(IdentityDbContext),
            typeof(IdentityPostgreSqlContextFactory).Assembly.FullName);
        options.UseOpenIddict();
        await using var db = new IdentityDbContext(options.Options, new TenantContext());
        var root = Path.Combine(Path.GetTempPath(), "foundation-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previousActivator = JobActivator.Current;
        try
        {
            await db.Database.GetService<IRelationalDatabaseCreator>().CreateAsync();
            AddRuntimeCertificates(values, root);

            async Task<WebApplication> BuildHostAsync()
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    EnvironmentName = Environments.Production,
                    ApplicationName = typeof(DependencyInjections).Assembly.GetName().Name
                });
                builder.Configuration.AddInMemoryCollection(values);
                builder.WebHost.UseTestServer();
                // Hangfire globally retains the logger factory after a fixture is disposed.
                builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
                builder.RegisterServices();
                var app = builder.Build();
                try
                {
                    app.RegisterApps(builder.Configuration);
                    return app;
                }
                catch
                {
                    await app.DisposeAsync();
                    throw;
                }
            }

            // Even explicitly setting the historical migration and install flags
            // cannot make the serving host migrate or seed a fresh database.
            values["Identity:Bootstrap:InitialSystemAdmin:Enabled"] = "true";
            values["Identity:Bootstrap:InitialSystemAdmin:UserName"] = "runtime-owner";
            values["Identity:Bootstrap:InitialSystemAdmin:Email"] = "owner@runtime.example.test";
            values["Identity:Bootstrap:InitialSystemAdmin:Password"] = "SyntheticTest!Runtime2026";
            var missingSchema = await Assert.ThrowsAsync<InvalidOperationException>(BuildHostAsync);
            Assert.Contains("pending migrations", missingSchema.Message);
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync());

            await DeploymentMigrationRunner.RunAsync(Config());
            var missingSeed = await Assert.ThrowsAsync<InvalidOperationException>(BuildHostAsync);
            Assert.Contains("bootstrap", missingSeed.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await db.Users.AsNoTracking().ToListAsync());
            Assert.Empty(await db.Tenants.AsNoTracking().ToListAsync());

            await DeploymentMigrationRunner.BootstrapAsync(Config());
            var admin = await db.Users.SingleAsync();
            admin.IsActive = false;
            var originalHash = admin.PasswordHash;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var menus = await db.Menus.CountAsync();
            var roles = await db.UserRoles.IgnoreQueryFilters(["tenant"]).CountAsync();

            values["Identity:Bootstrap:InitialSystemAdmin:Enabled"] = "false";
            values.Remove("Identity:Bootstrap:InitialSystemAdmin:Password");
            var goodSecret = values["Identity:Bff:ClientSecret"];
            values["Identity:Bff:ClientSecret"] = "wrong-synthetic-browser-secret-0123456789";
            var wrongClient = await Assert.ThrowsAsync<InvalidOperationException>(BuildHostAsync);
            Assert.Contains("secret differs", wrongClient.Message);
            values["Identity:Bff:ClientSecret"] = goodSecret;
            values["Identity:PlatformPermissions:AllowCodeUniquenessMigration"] = "false";

            await using (var app = await BuildHostAsync())
            {
                await app.StartAsync();
                using var client = app.GetTestClient();
                using var response = await client.GetAsync("/api/public/product");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Contains("runtime-fixture", await response.Content.ReadAsStringAsync());
                Assert.Equal(database.Provider == DatabaseProvider.PostgreSql
                    ? "Hangfire.PostgreSql.PostgreSqlStorage" : "Hangfire.SqlServer.SqlServerStorage",
                    app.Services.GetRequiredService<JobStorage>().GetType().FullName);
                async Task AssertProbeAsync(string path, HttpStatusCode expected, string status)
                {
                    using var probe = await client.GetAsync(path);
                    Assert.Equal(expected, probe.StatusCode);
                    Assert.Equal(status, await probe.Content.ReadAsStringAsync());
                    Assert.True(probe.Headers.CacheControl?.NoStore == true);
                }

                await AssertProbeAsync("/health/live", HttpStatusCode.OK, "Healthy");
                await AssertProbeAsync("/health/ready", HttpStatusCode.OK, "Healthy");

                // Runtime drift: readiness must fail while liveness stays healthy.
                // Repeated probes must not recreate a removed table or expose details.
                await db.Database.ExecuteSqlRawAsync(database.Provider == DatabaseProvider.PostgreSql
                    ? "DROP TABLE public.foundation_bff_sessions;"
                    : "DROP TABLE dbo.FoundationBffSessions;");
                await AssertProbeAsync("/health/ready", HttpStatusCode.ServiceUnavailable, "Unhealthy");
                await AssertProbeAsync("/health/live", HttpStatusCode.OK, "Healthy");
                await AssertProbeAsync("/health/ready", HttpStatusCode.ServiceUnavailable, "Unhealthy");
                await app.StopAsync();
            }

            var unchanged = await db.Users.AsNoTracking().SingleAsync();
            Assert.Equal(admin.Id, unchanged.Id);
            Assert.False(unchanged.IsActive);
            Assert.Equal(originalHash, unchanged.PasswordHash);
            Assert.Equal(menus, await db.Menus.CountAsync());
            Assert.Equal(roles, await db.UserRoles.IgnoreQueryFilters(["tenant"]).CountAsync());

            // A missing session schema cannot be silently created by the Web host.
            var missingSessions = await Assert.ThrowsAsync<InvalidOperationException>(BuildHostAsync);
            Assert.Contains("session schema", missingSessions.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(BuildHostAsync);
            // The explicit deployment job, not the Web host, repairs clean absence.
            await DeploymentMigrationRunner.RunAsync(Config());

            var future = new HistoryRow("20990101000000_RuntimeFixture", "11.0.1");
            await db.Database.ExecuteSqlRawAsync(db.GetService<IHistoryRepository>().GetInsertScript(future));
            var unknown = await Assert.ThrowsAsync<InvalidOperationException>(BuildHostAsync);
            Assert.Contains("ledger", unknown.Message);
            Assert.Contains(future.MigrationId, await db.Database.GetAppliedMigrationsAsync());
        }
        finally
        {
            JobActivator.Current = previousActivator;
            await db.Database.EnsureDeletedAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AddRuntimeCertificates(Dictionary<string, string?> settings, string root)
    {
        const string password = "synthetic-runtime-pfx-secret";
        string CreatePfx(string name, X509KeyUsageFlags usage)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            var path = Path.Combine(root, name + ".pfx");
            File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
            return path;
        }

        settings["Identity:Certificates:SigningPath"] = CreatePfx("signing", X509KeyUsageFlags.DigitalSignature);
        settings["Identity:Certificates:SigningPassword"] = password;
        settings["Identity:Certificates:EncryptionPath"] = CreatePfx("encryption", X509KeyUsageFlags.KeyEncipherment);
        settings["Identity:Certificates:EncryptionPassword"] = password;
        settings["Identity:DataProtection:CertificatePath"] = CreatePfx("protection", X509KeyUsageFlags.KeyEncipherment);
        settings["Identity:DataProtection:CertificatePassword"] = password;
        settings["Identity:DataProtection:KeyRingPath"] = Directory.CreateDirectory(Path.Combine(root, "ring")).FullName;
        settings["Identity:DataProtection:ApplicationName"] = "foundation-runtime-fixture";
    }
}
