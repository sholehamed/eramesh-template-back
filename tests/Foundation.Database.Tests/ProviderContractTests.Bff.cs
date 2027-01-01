using System.Net;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Options;
using System.Data.Common;
using System.Security.Claims;
using Dapper;
using Infrastructure.Shared.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Modules.System.Bff;
using Server.Bff;
using Xunit;

namespace Foundation.Database.Tests;

public sealed partial class ProviderContractTests
{
    private static async Task VerifyExplicitCookieSignInRotationAsync(
        IBffAtomicTicketStore store, IDataProtectionProvider protection)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenant:WorkspaceBaseDomain"] = "example.test",
            ["Identity:Bff:Enabled"] = "true",
            ["Identity:Bff:Authority"] = "https://identity.example.test",
            ["Identity:Bff:ClientId"] = "foundation-browser-bff",
            ["Identity:Bff:ClientSecret"] = "test-only-secret-more-than-thirty-two-characters",
            ["Identity:Bff:RedirectUris:0"] = "https://localhost/signin-oidc"
        });
        builder.Services.AddSingleton(protection);
        builder.Services.AddSingleton<IBffAtomicTicketStore>(store);
        builder.Services.AddBffAuthentication(builder.Configuration, builder.Environment);
        await using var app = builder.Build();
        app.UseAuthentication();
        var firstSubject = Guid.NewGuid();
        var secondSubject = Guid.NewGuid();
        app.MapGet("/__test/issue/{name}", async (HttpContext context, string name) =>
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", (name == "first" ? firstSubject : secondSubject).ToString("D"))],
                BffDefaults.CookieScheme));
            await context.SignInAsync(BffDefaults.CookieScheme, principal, new AuthenticationProperties());
            return Results.NoContent();
        });
        await app.StartAsync();
        using var client = new HttpClient(app.GetTestServer().CreateHandler());
        var format = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(BffDefaults.CookieScheme).TicketDataFormat;

        async Task<(string Cookie, string Key)> Issue(string name, string? oldCookie = null)
        {
            using var request = new HttpRequestMessage(System.Net.Http.HttpMethod.Get,
                "https://localhost/__test/issue/" + name);
            if (oldCookie is not null)
                request.Headers.TryAddWithoutValidation("Cookie", oldCookie);
            using var result = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
            var value = Assert.Single(result.Headers.GetValues("Set-Cookie"), x =>
                x.StartsWith(BffDefaults.CookieName + "=", StringComparison.Ordinal) &&
                !x.StartsWith(BffDefaults.CookieName + "=;", StringComparison.Ordinal))
                .Split(';')[0];
            var ticket = Assert.IsType<AuthenticationTicket>(format.Unprotect(value[(BffDefaults.CookieName.Length + 1)..]));
            var key = Assert.Single(ticket.Principal.Claims).Value;
            return (value, key);
        }

        var first = await Issue("first");
        var prior = Assert.IsType<AuthenticationTicket>(await store.RetrieveAsync(first.Key));
        var second = await Issue("second", first.Cookie);
        Assert.NotEqual(first.Key, second.Key);
        Assert.Null(await store.RetrieveAsync(first.Key));
        // A pre-rotation sliding renewal cannot resurrect the old session.
        await store.RenewAsync(first.Key, prior);
        Assert.Null(await store.RetrieveAsync(first.Key));
        var active = Assert.IsType<AuthenticationTicket>(await store.RetrieveAsync(second.Key));
        Assert.Equal(secondSubject.ToString("D"), active.Principal.FindFirst("sub")?.Value);
        Assert.NotEqual(prior.Properties.Items[BffDefaults.BranchPreferenceBindingProperty],
            active.Properties.Items[BffDefaults.BranchPreferenceBindingProperty]);
        Assert.Equal(active.Properties.IssuedUtc!.Value.AddHours(24),
            DateTimeOffset.Parse(active.Properties.Items[".bff.absolute_expires_utc"]!));
        await store.RemoveAsync(second.Key);
    }

    [Fact]
    public async Task Bff_atomic_storage_rejects_stale_renewal_and_revokes_subject_on_real_provider()
    {
        var database = CreateDisposableDatabase();
        var options = new DbContextOptionsBuilder<ProbeContext>();
        database.ConfigureContext(options, "ProviderProbe", typeof(ProbeContext), typeof(ProbeContext).Assembly.FullName);
        await using var db = new ProbeContext(options.Options);
        try
        {
            await db.Database.EnsureCreatedAsync();
            // Both reviewed provider implementations derive from DbConnection;
            // the shared factory exposes IDbConnection for Dapper callers.
            await using var connection = (DbConnection)database.CreateConnection();
            var connectionString = connection.ConnectionString;
            var postgres = database.Provider == DatabaseProvider.PostgreSql;
            var protection = new EphemeralDataProtectionProvider();
            IBffAtomicTicketStore NewStore(IDataProtectionProvider keys) => postgres
                ? new PostgreSqlBffAtomicTicketStore(connectionString, keys)
                : new SqlServerBffAtomicTicketStore(connectionString, keys);
            var services = new ServiceCollection();
            services.AddSingleton<IDataProtectionProvider>(protection);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = database.Provider.ToString(),
                ["Identity:Bff:Enabled"] = "true",
                ["Identity:Bff:PostgreSql:Enabled"] = postgres.ToString(),
                ["Identity:Bff:SqlServer:Enabled"] = (!postgres).ToString(),
                ["ConnectionStrings:BffSessions"] = connectionString
            }).Build();
            services.AddConfiguredBffAtomicTicketStore(configuration);
            await using var container = services.BuildServiceProvider();
            var guard = Assert.Single(container.GetServices<IHostedService>());
            await Assert.ThrowsAsync<InvalidOperationException>(() => guard.StartAsync(default));

            using var resource = typeof(PostgreSqlBffAtomicTicketStore).Assembly
                .GetManifestResourceStream(postgres
                    ? "Foundation.Bff.PostgreSqlSchema.sql"
                    : "Foundation.Bff.SqlServerSchema.sql")
                ?? throw new InvalidOperationException("BFF schema resource missing.");
            using var stream = new StreamReader(resource);
            var ddl = await stream.ReadToEndAsync();
            await connection.ExecuteAsync(ddl);
            await connection.ExecuteAsync(ddl);
            await guard.StartAsync(default);

            var writer = container.GetRequiredService<IBffAtomicTicketStore>();
            Assert.Same(writer, container.GetRequiredService<IBffAccountSessionRevoker>());
            var reader = NewStore(protection);
            await VerifyExplicitCookieSignInRotationAsync(writer, protection);
            var subject = Guid.NewGuid();
            AuthenticationTicket Ticket(Guid id, string name, bool withIssue = true) => new(
                new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", id.ToString("D")), new Claim("name", name)], BffDefaults.CookieScheme)),
                new AuthenticationProperties
                {
                    IssuedUtc = withIssue ? DateTimeOffset.UtcNow : null,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8)
                }, BffDefaults.CookieScheme);

            var initial = Ticket(subject, "initial", !postgres);
            var key = await writer.StoreAsync(initial);
            var retrieved = Assert.IsType<AuthenticationTicket>(await reader.RetrieveAsync(key));
            Assert.Equal("initial", retrieved.Principal.FindFirst("name")?.Value);
            Assert.Null(await NewStore(new EphemeralDataProtectionProvider()).RetrieveAsync(key));

            // Preserve original protected properties when the framework renews a ticket.
            AuthenticationTicket Replacement(Guid id, string name)
                => new(Ticket(id, name).Principal,
                    new AuthenticationProperties(new Dictionary<string, string?>(retrieved.Properties.Items)),
                    BffDefaults.CookieScheme);
            var renewal = Replacement(subject, "renewed");
            renewal.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddDays(2);
            await reader.RenewAsync(key, renewal);
            var renewed = Assert.IsType<AuthenticationTicket>(await writer.RetrieveAsync(key));
            Assert.Equal("renewed", renewed.Principal.FindFirst("name")?.Value);
            Assert.Equal(initial.Properties.IssuedUtc!.Value.AddHours(24), renewed.Properties.ExpiresUtc!.Value);
            await writer.RenewAsync(key, Replacement(Guid.NewGuid(), "foreign"));
            Assert.Equal("renewed", (await reader.RetrieveAsync(key))?.Principal.FindFirst("name")?.Value);

            var other = await writer.StoreAsync(Ticket(subject, "other browser"));
            var foreign = await writer.StoreAsync(Ticket(Guid.NewGuid(), "different subject"));

            // Queue two competing row writes on independent physical connections.
            await connection.OpenAsync();
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var lockSql = postgres
                    ? "UPDATE public.foundation_bff_sessions SET revision = revision WHERE session_key = @key"
                    : "UPDATE dbo.FoundationBffSessions SET Revision = Revision WHERE SessionKey = @key";
                await connection.ExecuteAsync(lockSql, new { key }, transaction);
                var renewTask = reader.RenewAsync(key, renewal);
                var revokeTask = writer.RemoveAsync(key);
                await transaction.CommitAsync();
                await Task.WhenAll(renewTask, revokeTask);
            }
            await connection.CloseAsync();

            Assert.Null(await reader.RetrieveAsync(key));
            await reader.RenewAsync(key, renewal);
            Assert.Null(await writer.RetrieveAsync(key));
            Assert.Equal(1, await ((IBffAccountSessionRevoker)writer).RevokeAllAsync(subject));
            Assert.Null(await reader.RetrieveAsync(other));
            Assert.NotNull(await reader.RetrieveAsync(foreign));

            // Reject a physically expired row even if the protected ticket is still valid.
            var expireSql = postgres
                ? "UPDATE public.foundation_bff_sessions SET expires_utc = clock_timestamp() - interval '1 minute' WHERE session_key = @foreign"
                : "UPDATE dbo.FoundationBffSessions SET ExpiresUtc = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE SessionKey = @foreign";
            await connection.ExecuteAsync(expireSql, new { foreign });
            Assert.Null(await reader.RetrieveAsync(foreign));

            if (postgres)
            {
                await connection.ExecuteAsync(
                    "ALTER TABLE public.foundation_bff_sessions DROP CONSTRAINT ck_foundation_bff_subject");
                await Assert.ThrowsAsync<InvalidOperationException>(() => guard.StartAsync(default));
            }
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
