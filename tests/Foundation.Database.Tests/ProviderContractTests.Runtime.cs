using System.Net;
using HttpMethod = System.Net.Http.HttpMethod;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using EraMesh.Deployment;
using Hangfire;
using Infrastructure.Shared.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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
using Modules.System.Bff;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Application.Services;
using Modules.System.Identity.Domain.Entities;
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
            ["Identity:Bff:RedirectUris:0"] = "https://runtime.example.test/signin-oidc",
            ["ReverseProxy:KnownProxies:0"] = "10.10.0.7",
            // Production must never honor this local-only exception.
            ["Identity:AllowInsecureHttpForE2E"] = "true"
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
                    // TestServer has no real socket peer. Set a synthetic immediate
                    // peer before the real Web forwarding/authentication middleware.
                    // This header exists only in this test fixture and is stripped.
                    app.Use(next => async context =>
                    {
                        var trusted = context.Request.Headers["X-Fixture-Proxy-Peer"] == "trusted";
                        context.Request.Headers.Remove("X-Fixture-Proxy-Peer");
                        context.Connection.RemoteIpAddress = IPAddress.Parse(
                            trusted ? "10.10.0.7" : "10.10.0.8");
                        await next(context);
                    });
                    app.RegisterApps(builder.Configuration);
                    // Isolated fixture-only issuer for the actual Cookie handler
                    // and atomic store. The existing two-host tests exercise OIDC.
                    if (builder.Configuration.GetValue<bool>("Identity:Bff:TenantWorkspaceCookieBridge:AllowProductionPilot"))
                    {
                        app.MapGet("/__fixture/issue", async (HttpContext http, IdentityDbContext identity,
                            IIdentityPrincipalFactory factory, IBffSessionAccessValidator validator) =>
                        {
                            var user = await identity.Users.IgnoreQueryFilters(["tenant"])
                                .SingleAsync(x => x.UserName == "runtime-tenant-owner");
                            var tenant = await identity.Tenants.SingleAsync(x => x.Id == user.TenantId);
                            var principal = await factory.CreateAsync(user, IdentityLoginContext.Tenant, tenant, null);
                            var snapshot = await validator.CaptureAsync(principal)
                                ?? throw new InvalidOperationException("Fixture principal was not accepted.");
                            var props = new AuthenticationProperties();
                            props.Items[".bff.identity_stamp"] = snapshot.SecurityStamp;
                            props.Items[".bff.identity_grants"] = snapshot.GrantsFingerprint;
                            props.Items[".bff.login_context"] = "tenant";
                            props.Items[".bff.tenant"] = tenant.Slug;
                            props.Items[".bff.callback_uri"] = "https://" + tenant.Slug + ".runtime.example.test/signin-oidc";
                            await http.SignInAsync(BffDefaults.CookieScheme, principal, props);
                            return Results.NoContent();
                        }).AllowAnonymous();
                    }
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

                await AssertOidcDiscoveryBehindProxyAsync(client);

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

            // The production opt-in must not silently enable the bridge.
            const string enabled = "Identity:Bff:TenantWorkspaceCookieBridge:Enabled";
            const string approval = "Identity:Bff:TenantWorkspaceCookieBridge:AllowProductionPilot";
            values[enabled] = "true";
            var unapproved = await Assert.ThrowsAsync<InvalidOperationException>(BuildHostAsync);
            Assert.Contains("Production pilot approval", unapproved.Message);
            values[approval] = "true";

            var workspace = new Tenant(Guid.NewGuid(), null, "Runtime tenant", "runtime-tenant",
                "runtime-tenant.runtime.example.test") { IsActive = true, CreatedAt = DateTime.UtcNow };
            var owner = new User(Guid.NewGuid(), workspace.Id, "runtime-tenant-owner",
                "tenant-owner@runtime.example.test", "Fixture", "Owner", UserType.Tenant)
            {
                IsActive = true, NormalizedUserName = "RUNTIME-TENANT-OWNER",
                NormalizedEmail = "TENANT-OWNER@RUNTIME.EXAMPLE.TEST",
                SecurityStamp = "fixture-runtime-stamp", PasswordHash = "fixture-only",
                CreatedAt = DateTime.UtcNow
            };
            db.AddRange(workspace, owner);
            await db.SaveChangesAsync();

            await using (var app = await BuildHostAsync())
            {
                await app.StartAsync();
                using var client = app.GetTestClient();
                const string host = "runtime-tenant.runtime.example.test";
                HttpRequestMessage Request(HttpMethod method, string path, string? cookie = null,
                    string requestHost = host, bool trusted = true)
                {
                    var request = new HttpRequestMessage(method, "http://" + requestHost + path);
                    request.Headers.Add("X-Fixture-Proxy-Peer", trusted ? "trusted" : "untrusted");
                    request.Headers.Add("X-Forwarded-For", "203.0.113.10");
                    request.Headers.Add("X-Forwarded-Proto", "https");
                    if (cookie is not null) request.Headers.Add("Cookie", cookie);
                    return request;
                }

                using var issueRequest = Request(HttpMethod.Get, "/__fixture/issue");
                using var issued = await client.SendAsync(issueRequest);
                Assert.Equal(HttpStatusCode.NoContent, issued.StatusCode);
                var cookie = Assert.Single(issued.Headers.GetValues("Set-Cookie"),
                    x => x.StartsWith(BffDefaults.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];

                using var sessionRequest = Request(HttpMethod.Get, "/bff/session", cookie);
                using var session = await client.SendAsync(sessionRequest);
                Assert.Equal(HttpStatusCode.OK, session.StatusCode);

                using var anonymousRequest = Request(HttpMethod.Get, "/api/tenant/workspace");
                using var anonymous = await client.SendAsync(anonymousRequest);
                Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

                using var ownRequest = Request(HttpMethod.Get, "/api/tenant/workspace", cookie);
                using var own = await client.SendAsync(ownRequest);
                Assert.Equal(HttpStatusCode.OK, own.StatusCode);
                using var body = JsonDocument.Parse(await own.Content.ReadAsStringAsync());
                Assert.Equal(workspace.Id, body.RootElement.GetProperty("tenant").GetProperty("id").GetGuid());
                Assert.True(own.Headers.CacheControl?.NoStore == true);

                using var otherRequest = Request(HttpMethod.Get, "/api/tenant/workspace", cookie,
                    "another.runtime.example.test");
                using var other = await client.SendAsync(otherRequest);
                Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);

                using var spoofedScheme = Request(HttpMethod.Get, "/api/tenant/workspace", cookie, trusted: false);
                using var spoofed = await client.SendAsync(spoofedScheme);
                Assert.Equal(HttpStatusCode.Forbidden, spoofed.StatusCode);

                using var bearerRequest = Request(HttpMethod.Get, "/api/tenant/workspace", cookie);
                bearerRequest.Headers.Add("Authorization", "Bearer invalid-fixture-token");
                using var bearer = await client.SendAsync(bearerRequest);
                Assert.Equal(HttpStatusCode.Unauthorized, bearer.StatusCode);

                using var csrfRequest = Request(HttpMethod.Put, "/api/tenant/workspace/business/profile", cookie);
                csrfRequest.Headers.Add("Origin", "https://" + host);
                csrfRequest.Headers.Add("Sec-Fetch-Site", "same-origin");
                using var csrf = await client.SendAsync(csrfRequest);
                Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);

                owner.IsActive = false;
                await db.SaveChangesAsync();
                using var revokedRequest = Request(HttpMethod.Get, "/api/tenant/workspace", cookie);
                using var revoked = await client.SendAsync(revokedRequest);
                Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
                await app.StopAsync();
            }
            values[enabled] = "false";
            values[approval] = "false";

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

    private static async Task AssertOidcDiscoveryBehindProxyAsync(HttpClient client)
    {
        const string authority = "https://runtime.example.test";
        HttpRequestMessage Request(string path, bool trusted)
        {
            // HTTP inside the gateway network, HTTPS outside. The actual
            // Production pipeline must trust only the known proxy's scheme.
            var request = new HttpRequestMessage(HttpMethod.Get, "http://runtime.example.test" + path);
            request.Headers.Add("X-Fixture-Proxy-Peer", trusted ? "trusted" : "untrusted");
            request.Headers.Add("X-Forwarded-For", "203.0.113.10");
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-Host", "forged.example.test");
            return request;
        }

        using var discoveryRequest = Request("/.well-known/openid-configuration", trusted: true);
        using var discovery = await client.SendAsync(discoveryRequest);
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        Assert.Equal("application/json", discovery.Content.Headers.ContentType?.MediaType);
        using var metadata = JsonDocument.Parse(await discovery.Content.ReadAsStringAsync());
        var root = metadata.RootElement;
        Assert.Equal(authority + "/", root.GetProperty("issuer").GetString());
        var endpoints = new Dictionary<string, string>
        {
            ["authorization_endpoint"] = "/api/connect/authorize",
            ["token_endpoint"] = "/api/system/Auth/login",
            ["userinfo_endpoint"] = "/api/system/Auth/userinfo",
            ["end_session_endpoint"] = "/api/system/Auth/logout",
            ["revocation_endpoint"] = "/api/system/Auth/revoke",
            ["jwks_uri"] = "/.well-known/jwks"
        };
        foreach (var endpoint in endpoints)
            Assert.Equal(authority + endpoint.Value, root.GetProperty(endpoint.Key).GetString());

        using var keysRequest = Request("/.well-known/jwks", trusted: true);
        using var keys = await client.SendAsync(keysRequest);
        Assert.Equal(HttpStatusCode.OK, keys.StatusCode);
        using var jwks = JsonDocument.Parse(await keys.Content.ReadAsStringAsync());
        var publicKeys = jwks.RootElement.GetProperty("keys").EnumerateArray().ToArray();
        Assert.NotEmpty(publicKeys);
        Assert.Contains(publicKeys, key => key.GetProperty("kty").GetString() == "RSA" &&
            key.TryGetProperty("n", out _) && key.TryGetProperty("e", out _));
        foreach (var key in publicKeys)
            foreach (var secret in new[] { "d", "p", "q", "dp", "dq", "qi", "oth", "k" })
                Assert.False(key.TryGetProperty(secret, out _));

        foreach (var path in new[] { "/.well-known/openid-configuration", "/.well-known/jwks" })
        {
            using var spoofed = Request(path, trusted: false);
            using var rejected = await client.SendAsync(spoofed);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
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
