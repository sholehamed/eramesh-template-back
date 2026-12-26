using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Data;

namespace Infrastructure.Shared.Persistence;

public enum DatabaseProvider
{
    SqlServer,
    PostgreSql
}

/// <summary>Installation-level database configuration. Never expose in a public DTO or log connection values.</summary>
public sealed class DatabaseConfiguration
{
    private readonly string _connectionString;
    public DatabaseProvider Provider { get; }

    private DatabaseConfiguration(DatabaseProvider provider, string connectionString)
    {
        Provider = provider;
        _connectionString = connectionString;
    }

    public static DatabaseProvider ResolveProvider(IConfiguration configuration)
    {
        var value = configuration["Database:Provider"];
        return value?.Trim() switch
        {
            null => DatabaseProvider.SqlServer, // historical installation
            var name when string.Equals(name, "SqlServer", StringComparison.OrdinalIgnoreCase) => DatabaseProvider.SqlServer,
            var name when string.Equals(name, "PostgreSql", StringComparison.OrdinalIgnoreCase) => DatabaseProvider.PostgreSql,
            _ => throw new InvalidOperationException("Database:Provider must be SqlServer or PostgreSql.")
        };
    }

    public static DatabaseConfiguration Read(IConfiguration configuration)
    {
        var provider = ResolveProvider(configuration);
        // Until EF migrations, raw SQL, BFF and jobs support PostgreSQL together,
        // refuse the installation before any SQL Server service can initialize.
        if (provider == DatabaseProvider.PostgreSql)
            throw new NotSupportedException(
                "PostgreSql is not enabled yet; provider-specific migrations, session storage and job storage are required.");

        var named = configuration.GetConnectionString("Application");
        if (named is not null || configuration["Database:Provider"] is not null)
        {
            if (string.IsNullOrWhiteSpace(named))
                throw new InvalidOperationException("ConnectionStrings:Application is required when Database:Provider is set.");

            SqlConnectionStringBuilder parsed;
            try
            {
                parsed = new SqlConnectionStringBuilder(named);
            }
            catch (ArgumentException)
            {
                // Do not include parser exceptions or raw credentials in diagnostics.
                throw new InvalidOperationException("ConnectionStrings:Application is not a valid SQL Server connection string.");
            }
            if (string.IsNullOrWhiteSpace(parsed.DataSource) || string.IsNullOrWhiteSpace(parsed.InitialCatalog))
                throw new InvalidOperationException("ConnectionStrings:Application requires a server and database.");
            return new DatabaseConfiguration(provider, parsed.ConnectionString);
        }

        // Compatibility only: preserve the historical transport flags for existing
        // installations. Named strings allow operators to enforce certificate validation.
        string Legacy(string key)
        {
            var value = configuration[key] ?? Environment.GetEnvironmentVariable(key);
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"Legacy database setting {key} is required.");
            return value;
        }

        var legacy = new SqlConnectionStringBuilder
        {
            DataSource = Legacy("DataBaseServer"),
            InitialCatalog = Legacy("DBNAME"),
            UserID = Legacy("DataBaseUsername"),
            Password = Legacy("DataBasePassword"),
            MultipleActiveResultSets = true,
            TrustServerCertificate = true
        };
        return new DatabaseConfiguration(provider, legacy.ConnectionString);
    }

    public IDbConnection CreateConnection() => new SqlConnection(_connectionString);

    public string GetSqlServerConnectionString() => _connectionString;

    public void ConfigureContext(DbContextOptionsBuilder options, string appName, Type contextType)
    {
        options.UseSqlServer(_connectionString, sql => sql
            .MigrationsHistoryTable($"__EFMigrationsHistory_{appName}")
            .MigrationsAssembly(contextType.Assembly.FullName!));
    }
}
