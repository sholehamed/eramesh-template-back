using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Data;
using Npgsql;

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
        var named = configuration.GetConnectionString("Application");
        if (provider == DatabaseProvider.PostgreSql)
        {
            if (string.IsNullOrWhiteSpace(named))
                throw new InvalidOperationException("ConnectionStrings:Application is required for PostgreSql.");
            NpgsqlConnectionStringBuilder parsed;
            try
            {
                parsed = new NpgsqlConnectionStringBuilder(named);
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException("ConnectionStrings:Application is not a valid PostgreSQL connection string.");
            }
            if (string.IsNullOrWhiteSpace(parsed.Host) || string.IsNullOrWhiteSpace(parsed.Database))
                throw new InvalidOperationException("ConnectionStrings:Application requires a host and database.");
            return new DatabaseConfiguration(provider, parsed.ConnectionString);
        }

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

    // Infrastructure can be exercised on either provider independently.
    // The full application remains fail-closed until all mandatory adapters and
    // migrations are ready; never silently register SQL Server for PostgreSQL.
    public void EnsureApplicationSupported()
    {
        if (Provider == DatabaseProvider.PostgreSql)
            throw new NotSupportedException(
                "PostgreSql application startup is not enabled yet; provider-specific migrations, session storage and job storage are required.");
    }

    public IDbConnection CreateConnection() => Provider switch
    {
        DatabaseProvider.PostgreSql => new NpgsqlConnection(_connectionString),
        DatabaseProvider.SqlServer => new SqlConnection(_connectionString),
        _ => throw new InvalidOperationException("Unsupported database provider.")
    };

    public string GetSqlServerConnectionString() => Provider == DatabaseProvider.SqlServer
        ? _connectionString
        : throw new InvalidOperationException("SQL Server storage cannot use a PostgreSQL connection.");

    public string GetPostgreSqlConnectionString() => Provider == DatabaseProvider.PostgreSql
        ? _connectionString
        : throw new InvalidOperationException("PostgreSQL storage cannot use a SQL Server connection.");

    public void ConfigureContext(DbContextOptionsBuilder options, string appName, Type contextType,
        string? postgreSqlMigrationsAssembly = null)
    {
        if (Provider == DatabaseProvider.PostgreSql)
        {
            if (string.IsNullOrWhiteSpace(postgreSqlMigrationsAssembly))
                throw new InvalidOperationException("PostgreSql requires an explicit provider-specific migrations assembly.");
            options.UseNpgsql(_connectionString, pg => pg
                .MigrationsHistoryTable($"__EFMigrationsHistory_{appName}_PostgreSql")
                .MigrationsAssembly(postgreSqlMigrationsAssembly));
            return;
        }

        options.UseSqlServer(_connectionString, sql => sql
            .MigrationsHistoryTable($"__EFMigrationsHistory_{appName}")
            .MigrationsAssembly(contextType.Assembly.FullName!));
    }
}
