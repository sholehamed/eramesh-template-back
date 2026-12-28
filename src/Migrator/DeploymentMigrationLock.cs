using System.Data.Common;
using Infrastructure.Shared.Persistence;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EraMesh.Deployment;

/// <summary>
/// A database-local session lock. Use the same nonpooled physical connection
/// for all schema operations so loss of the lock also loses the working session.
/// The target database must already exist; the migrator never creates a database.
/// </summary>
public static class DeploymentMigrationLock
{
    public static async Task<DbConnection> AcquireAsync(
        DatabaseConfiguration database, CancellationToken cancellationToken = default)
    {
        DbConnection connection = database.Provider switch
        {
            DatabaseProvider.SqlServer => new SqlConnection(new SqlConnectionStringBuilder(
                database.GetSqlServerConnectionString()) { Pooling = false, ConnectRetryCount = 0 }.ConnectionString),
            DatabaseProvider.PostgreSql => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(
                database.GetPostgreSqlConnectionString()) { Pooling = false }.ConnectionString),
            _ => throw new NotSupportedException("Unsupported migration provider.")
        };
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 15;
            command.CommandText = database.Provider == DatabaseProvider.PostgreSql
                ? "SELECT pg_try_advisory_lock(691725013306892149::bigint);"
                : """
                  DECLARE @result int;
                  EXEC @result = sys.sp_getapplock
                      @Resource = N'Foundation.DeploymentMigration.v1',
                      @LockMode = N'Exclusive', @LockOwner = N'Session',
                      @LockTimeout = 0, @DbPrincipal = N'public';
                  SELECT @result;
                  """;
            var result = await command.ExecuteScalarAsync(cancellationToken);
            var acquired = database.Provider == DatabaseProvider.PostgreSql
                ? result is true : result is int status && status >= 0;
            if (!acquired)
                throw new InvalidOperationException("Another deployment migration holds the database lock.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
