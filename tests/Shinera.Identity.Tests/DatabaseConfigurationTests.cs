using Infrastructure.Shared;
using Infrastructure.Shared.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;
using Npgsql;

namespace Shinera.Identity.Tests;

public sealed class DatabaseConfigurationTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder().AddInMemoryCollection(entries.ToDictionary(x => x.Key, x => x.Value)).Build();

    [Theory]
    [InlineData(null, DatabaseProvider.SqlServer)]
    [InlineData("sqlserver", DatabaseProvider.SqlServer)]
    [InlineData("PostgreSql", DatabaseProvider.PostgreSql)]
    public void Provider_is_resolved_once_from_installation_settings(string? value, DatabaseProvider expected)
    {
        var settings = value is null ? Config() : Config(("Database:Provider", value));
        Assert.Equal(expected, DatabaseConfiguration.ResolveProvider(settings));
    }

    [Theory]
    [InlineData("")]
    [InlineData("SQLite")]
    [InlineData("MSSQLX")]
    public void Unknown_provider_is_rejected(string value) =>
        Assert.Throws<InvalidOperationException>(() => DatabaseConfiguration.Read(Config(("Database:Provider", value))));

    [Fact]
    public void PostgreSql_cannot_silently_use_legacy_SQL_Server()
    {
        var config = Config(("Database:Provider", "PostgreSql"),
            ("ConnectionStrings:Application", "Host=postgres;Database=sample;Username=test;Password=fixture"));
        var database = DatabaseConfiguration.Read(config);
        Assert.Equal(DatabaseProvider.PostgreSql, database.Provider);
        Assert.Throws<InvalidOperationException>(() => database.GetSqlServerConnectionString());
        Assert.Equal("sample", new NpgsqlConnectionStringBuilder(database.GetPostgreSqlConnectionString()).Database);
        using var connection = Assert.IsType<NpgsqlConnection>(database.CreateConnection());
        var parsed = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal("postgres", parsed.Host);
        Assert.Equal("sample", parsed.Database);
        var options = new DbContextOptionsBuilder<ProbeContext>();
        Assert.Throws<InvalidOperationException>(() => database.ConfigureContext(options, "Probe", typeof(ProbeContext)));
        database.ConfigureContext(options, "Probe", typeof(ProbeContext), typeof(ProbeContext).Assembly.FullName);
        using var db = new ProbeContext(options.Options);
        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", db.Database.ProviderName);
    }

    [Fact]
    public void PostgreSql_module_without_its_migrations_assembly_still_fails_before_registration()
    {
        var config = Config(("Database:Provider", "PostgreSql"),
            ("ConnectionStrings:Application", "Host=postgres;Database=sample;Username=test;Password=fixture"));
        var services = new ServiceCollection();
        var error = Assert.Throws<NotSupportedException>(() =>
            services.AddBaseInfrastructureServices<ProbeContext>(config, "Probe"));
        Assert.Contains("migrations assembly", error.Message);
        Assert.Empty(services);
    }

    [Fact]
    public void PostgreSql_requires_named_connection_and_rejects_SQL_Server_only_syntax()
    {
        Assert.Throws<InvalidOperationException>(() => DatabaseConfiguration.Read(Config(("Database:Provider", "PostgreSql"))));
        var error = Assert.Throws<InvalidOperationException>(() => DatabaseConfiguration.Read(Config(
            ("Database:Provider", "PostgreSql"),
            ("ConnectionStrings:Application", "Server=sample;Database=sample;MultipleActiveResultSets=true;Password=fixture-secret"))));
        Assert.DoesNotContain("fixture-secret", error.ToString());
    }

    [Fact]
    public void Explicit_SQL_Server_requires_named_connection_and_rejects_mismatched_syntax_without_leaking_secret()
    {
        Assert.Throws<InvalidOperationException>(() => DatabaseConfiguration.Read(Config(("Database:Provider", "SqlServer"))));
        var error = Assert.Throws<InvalidOperationException>(() => DatabaseConfiguration.Read(Config(
            ("Database:Provider", "SqlServer"), ("ConnectionStrings:Application", "Host=postgres;Password=fixture-secret"))));
        Assert.DoesNotContain("fixture-secret", error.ToString());
        Assert.Throws<InvalidOperationException>(() => DatabaseConfiguration.Read(Config(
            ("ConnectionStrings:Application", "Server=sample"))));
    }

    [Fact]
    public void Named_connection_is_used_by_EF_and_raw_connection_without_changing_transport_settings()
    {
        var settings = DatabaseConfiguration.Read(Config(("Database:Provider", "SqlServer"),
            ("ConnectionStrings:Application", "Server=sample;Database=product;User ID=fixture;Password=fixture;Encrypt=True;TrustServerCertificate=False"),
            ("DataBaseServer", "ignored-legacy")));
        Assert.Throws<InvalidOperationException>(() => settings.GetPostgreSqlConnectionString());
        using var connection = Assert.IsType<SqlConnection>(settings.CreateConnection());
        var options = new DbContextOptionsBuilder<ProbeContext>();
        settings.ConfigureContext(options, "Probe", typeof(ProbeContext));
        using var db = new ProbeContext(options.Options);
        Assert.Equal("Microsoft.EntityFrameworkCore.SqlServer", db.Database.ProviderName);
        var parsed = new SqlConnectionStringBuilder(connection.ConnectionString);
        var ef = new SqlConnectionStringBuilder(db.Database.GetConnectionString());
        // EF Core adds its own Application Name for diagnostics. Compare every
        // other parsed setting, including credentials and transport security,
        // rather than requiring identical raw connection strings.
        parsed.Remove("Application Name");
        ef.Remove("Application Name");
        Assert.True(parsed.EquivalentTo(ef), "EF and raw SQL connection settings differ.");
        Assert.Equal("sample", parsed.DataSource);
        Assert.Equal("product", parsed.InitialCatalog);
        Assert.False(parsed.TrustServerCertificate);
        Assert.DoesNotContain("fixture", settings.ToString());
    }

    [Fact]
    public void Legacy_values_are_escaped_and_preserve_existing_transport_flags()
    {
        var settings = DatabaseConfiguration.Read(Config(
            ("DataBaseServer", "localhost"), ("DBNAME", "product"),
            ("DataBaseUsername", "fixture"), ("DataBasePassword", "fixture;TrustServerCertificate=False")));
        var parsed = new SqlConnectionStringBuilder(settings.GetSqlServerConnectionString());
        Assert.Equal("product", parsed.InitialCatalog);
        Assert.Equal("fixture;TrustServerCertificate=False", parsed.Password);
        Assert.True(parsed.TrustServerCertificate);
        Assert.True(parsed.MultipleActiveResultSets);
    }

    private sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options) { }
}
