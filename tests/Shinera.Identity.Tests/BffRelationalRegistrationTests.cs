using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Modules.System.Bff;
using Server.Bff;
using Xunit;

namespace Shinera.Identity.Tests;

public sealed class BffRelationalRegistrationTests
{
    private static IConfiguration Config(string databaseProvider, bool sql, bool postgres,
        string? sessions, bool enabled = true) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Database:Provider"] = databaseProvider,
            ["Identity:Bff:Enabled"] = enabled.ToString(),
            ["Identity:Bff:SqlServer:Enabled"] = sql.ToString(),
            ["Identity:Bff:PostgreSql:Enabled"] = postgres.ToString(),
            ["ConnectionStrings:BffSessions"] = sessions,
            ["Identity:Bff:Authority"] = "https://identity.example.com",
            ["Identity:Bff:ClientId"] = "foundation-browser-bff",
            ["Identity:Bff:ClientSecret"] = "test-only-secret-longer-than-thirty-two-characters",
            ["Tenant:WorkspaceBaseDomain"] = "shinera.localhost",
            ["Identity:Bff:RedirectUris:0"] = "https://shinera.localhost/signin-oidc"
        }).Build();

    [Theory]
    [InlineData("SqlServer", true, false, "Server=sample;Database=sessions;User ID=fixture;Password=fixture")]
    [InlineData("PostgreSql", false, true, "Host=sample;Database=sessions;Username=fixture;Password=fixture")]
    public void Explicit_provider_is_the_same_singleton_for_cookie_and_account_revocation(
        string databaseProvider, bool sql, bool postgres, string sessions)
    {
        var config = Config(databaseProvider, sql, postgres, sessions);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddConfiguredBffAtomicTicketStore(config);
        services.AddBffAuthentication(config, new ProductionEnvironment());
        using var provider = services.BuildServiceProvider();
        var atomic = provider.GetRequiredService<IBffAtomicTicketStore>();
        if (postgres)
        {
            Assert.IsType<PostgreSqlBffAtomicTicketStore>(atomic);
            Assert.Single(provider.GetServices<IHostedService>().OfType<PostgreSqlBffSchemaStartupGuard>());
            Assert.Empty(provider.GetServices<IHostedService>().OfType<SqlServerBffSchemaStartupGuard>());
        }
        else
        {
            Assert.IsType<SqlServerBffAtomicTicketStore>(atomic);
            Assert.Single(provider.GetServices<IHostedService>().OfType<SqlServerBffSchemaStartupGuard>());
            Assert.Empty(provider.GetServices<IHostedService>().OfType<PostgreSqlBffSchemaStartupGuard>());
        }
        Assert.Same(atomic, provider.GetRequiredService<ITicketStore>());
        Assert.Same(atomic, provider.GetRequiredService<IBffAccountSessionRevoker>());
        Assert.Same(atomic, provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(BffDefaults.CookieScheme).SessionStore);
    }

    [Theory]
    [InlineData("PostgreSql", true, false)]
    [InlineData("SqlServer", false, true)]
    [InlineData("PostgreSql", true, true)]
    public void Wrong_or_multiple_providers_fail_before_storage_is_registered(
        string databaseProvider, bool sql, bool postgres)
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddConfiguredBffAtomicTicketStore(
            Config(databaseProvider, sql, postgres, null)));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IBffAtomicTicketStore));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Host=sample;Username=fixture;Password=fixture-secret")]
    [InlineData("Server=sample;Database=sessions;MultipleActiveResultSets=true;Password=fixture-secret")]
    public void PostgreSql_requires_explicit_valid_sessions_connection_without_leaking_secret(string? sessions)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection()
            .AddConfiguredBffAtomicTicketStore(Config("PostgreSql", false, true, sessions)));
        Assert.DoesNotContain("fixture-secret", error.ToString());
    }

    [Theory]
    [InlineData("Identity:Bff:Enabled")]
    [InlineData("Identity:Bff:SqlServer:Enabled")]
    [InlineData("Identity:Bff:PostgreSql:Enabled")]
    public void Malformed_explicit_flag_fails_closed_without_echoing_its_value(string key)
    {
        var config = Config("PostgreSql", false, true,
            "Host=sample;Database=sessions;Username=fixture;Password=fixture");
        config[key] = "invalid-fixture-value";
        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddConfiguredBffAtomicTicketStore(config));
        Assert.Contains(key, error.Message);
        Assert.DoesNotContain("invalid-fixture-value", error.ToString());
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IBffAtomicTicketStore));
    }

    [Fact]
    public void Disabled_bff_leaves_store_unregistered_even_when_provider_flags_remain()
    {
        var services = new ServiceCollection();
        services.AddConfiguredBffAtomicTicketStore(Config("PostgreSql", true, true, null, enabled: false));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IBffAtomicTicketStore));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IHostedService));
    }

    [Fact]
    public void No_provider_selection_does_not_create_production_fallback()
    {
        var config = Config("PostgreSql", false, false, null);
        var services = new ServiceCollection();
        services.AddConfiguredBffAtomicTicketStore(config);
        Assert.Throws<InvalidOperationException>(() =>
            services.AddBffAuthentication(config, new ProductionEnvironment()));
    }

    private sealed class ProductionEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Foundation.Tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
