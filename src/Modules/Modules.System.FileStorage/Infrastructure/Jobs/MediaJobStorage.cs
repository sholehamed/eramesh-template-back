using System.Data.Common;
using Hangfire;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Hangfire.SqlServer;
using Infrastructure.Shared.Persistence;

namespace Modules.System.FileStorage.Infrastructure.Jobs;

/// <summary>Single provider/options selection for the worker and explicit deployment.</summary>
public static class MediaJobStorage
{
    public static JobStorage Create(DatabaseConfiguration database, bool prepareSchema)
    {
        if (database.Provider == DatabaseProvider.PostgreSql)
        {
            var options = new PostgreSqlStorageOptions { PrepareSchemaIfNecessary = prepareSchema };
            return new PostgreSqlStorage(new NpgsqlConnectionFactory(
                database.GetPostgreSqlConnectionString(), options), options);
        }

        return new SqlServerStorage(database.GetSqlServerConnectionString(),
            new SqlServerStorageOptions { PrepareSchemaIfNecessary = prepareSchema });
    }
    /// <summary>Verify the pinned provider's actual schema ledger, not just successful construction.</summary>
    public static async Task VerifySchemaAsync(DbConnection connection, DatabaseProvider provider, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = provider == DatabaseProvider.PostgreSql
            ? "SELECT version FROM hangfire.schema;"
            : "SELECT [Version] FROM [HangFire].[Schema];";
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("Hangfire schema version is missing.");
        var version = reader.GetInt32(0);
        // Hangfire.PostgreSql 1.21.1 ships through v23; Hangfire.SqlServer
        // 1.8.25 ships v9 and explicitly supports stopping at v5/v7 when
        // heavy upgrades of existing job storage are disabled (the default).
        if ((provider == DatabaseProvider.PostgreSql ? version != 23 : version is not (5 or 7 or 9))
            || await reader.ReadAsync(ct))
            throw new InvalidOperationException("Hangfire schema version does not match the deployed provider.");
    }
}
