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
    public static Task<DbConnection> AcquireAsync(
        DatabaseConfiguration database, CancellationToken cancellationToken = default)
        => AcquireCoreAsync(database.Provider, database.Provider == DatabaseProvider.PostgreSql
            ? database.GetPostgreSqlConnectionString() : database.GetSqlServerConnectionString(),
            bff: false, cancellationToken);

    internal static Task<DbConnection> AcquireBffAsync(DatabaseProvider provider, string connectionString,
        CancellationToken cancellationToken)
        => AcquireCoreAsync(provider, connectionString, bff: true, cancellationToken);

    private static async Task<DbConnection> AcquireCoreAsync(DatabaseProvider provider, string connectionString,
        bool bff, CancellationToken cancellationToken)
    {
        DbConnection connection = provider switch
        {
            DatabaseProvider.SqlServer => new SqlConnection(new SqlConnectionStringBuilder(
                connectionString) { Pooling = false, ConnectRetryCount = 0 }.ConnectionString),
            DatabaseProvider.PostgreSql => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(
                connectionString) { Pooling = false }.ConnectionString),
            _ => throw new NotSupportedException("Unsupported migration provider.")
        };
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 15;
            command.CommandText = provider == DatabaseProvider.PostgreSql
                ? (bff ? "SELECT pg_try_advisory_lock(691725013306892150::bigint);"
                       : "SELECT pg_try_advisory_lock(691725013306892149::bigint);")
                : """
                  DECLARE @result int;
                  EXEC @result = sys.sp_getapplock
                      @Resource = @resource,
                      @LockMode = N'Exclusive', @LockOwner = N'Session',
                      @LockTimeout = 0, @DbPrincipal = N'public';
                  SELECT @result;
                  """;
            if (provider == DatabaseProvider.SqlServer)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@resource";
                parameter.Value = bff ? "Foundation.BffSchema.v1" : "Foundation.DeploymentMigration.v1";
                command.Parameters.Add(parameter);
            }
            var result = await command.ExecuteScalarAsync(cancellationToken);
            var acquired = provider == DatabaseProvider.PostgreSql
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
