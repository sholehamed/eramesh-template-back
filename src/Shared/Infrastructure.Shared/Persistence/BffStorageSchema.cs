using System.Data.Common;
using Infrastructure.Shared.Observability;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Infrastructure.Shared.Persistence;

/// <summary>Shared provider selection and schema contract for deployment and runtime.</summary>
public static class BffStorageSchema
{
    public static (DatabaseProvider Provider, string ConnectionString)? ReadConfiguration(
        IConfiguration configuration, bool requireRelational = false)
    {
        if (!ReadFlag(configuration, "Identity:Bff:Enabled"))
            return null;

        var sqlServer = ReadFlag(configuration, "Identity:Bff:SqlServer:Enabled");
        var postgres = ReadFlag(configuration, "Identity:Bff:PostgreSql:Enabled");
        if (sqlServer && postgres)
            throw new InvalidOperationException("Enable only one BFF relational session provider.");
        if (!sqlServer && !postgres)
        {
            if (requireRelational)
                throw new InvalidOperationException("Deployment requires an explicit BFF relational session provider.");
            return null;
        }

        var provider = DatabaseConfiguration.ResolveProvider(configuration);
        if ((sqlServer && provider != DatabaseProvider.SqlServer) ||
            (postgres && provider != DatabaseProvider.PostgreSql))
            throw new InvalidOperationException("The explicitly enabled BFF session provider must match Database:Provider.");

        var raw = configuration.GetConnectionString("BffSessions");
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("ConnectionStrings:BffSessions is required for relational BFF sessions.");
        try
        {
            if (postgres)
            {
                var parsed = new NpgsqlConnectionStringBuilder(raw);
                if (string.IsNullOrWhiteSpace(parsed.Host) || string.IsNullOrWhiteSpace(parsed.Database))
                    throw new InvalidOperationException("ConnectionStrings:BffSessions requires a PostgreSQL host and database.");
                return (provider, parsed.ConnectionString);
            }

            var sql = new SqlConnectionStringBuilder(raw);
            if (string.IsNullOrWhiteSpace(sql.DataSource) || string.IsNullOrWhiteSpace(sql.InitialCatalog))
                throw new InvalidOperationException("ConnectionStrings:BffSessions requires a SQL Server host and database.");
            return (provider, sql.ConnectionString);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("ConnectionStrings:BffSessions is not a valid connection string for the selected provider.");
        }
    }

    // Configuration.Abstractions is sufficient here. Preserve the binder's
    // false default for missing keys, but reject malformed explicit values.
    private static bool ReadFlag(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        if (value is null)
            return false;
        if (bool.TryParse(value, out var enabled))
            return enabled;
        throw new InvalidOperationException($"Configuration setting {key} must be true or false.");
    }

    /// <summary>Preflight the selected session schema before the Web host starts workers or traffic.</summary>
    public static async Task VerifyConfiguredAsync(IConfiguration configuration, CancellationToken ct = default)
    {
        if (ReadConfiguration(configuration, requireRelational: true) is not { } settings)
            return;

        await using DbConnection connection = settings.Provider == DatabaseProvider.PostgreSql
            ? new NpgsqlConnection(settings.ConnectionString)
            : new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(ct);
        await VerifyAsync(connection, settings.Provider, ct);
    }

    /// <summary>Apply the existing reviewed DDL in a transaction on the caller's locked session.</summary>
    public static async Task ApplyAsync(DbConnection connection, DatabaseProvider provider, CancellationToken ct)
    {
        var name = provider == DatabaseProvider.PostgreSql
            ? "Foundation.Bff.PostgreSqlSchema.sql" : "Foundation.Bff.SqlServerSchema.sql";
        using var resource = typeof(BffStorageSchema).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("BFF schema resource missing.");
        using var reader = new StreamReader(resource);
        var ddl = await reader.ReadToEndAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ddl;
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct);
        await VerifyAsync(connection, provider, ct, transaction);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Read-only schema check, shared with the Web startup guards.</summary>
    public static async Task VerifyAsync(DbConnection connection, DatabaseProvider provider,
        CancellationToken ct, DbTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = provider == DatabaseProvider.PostgreSql
            ? """
            SELECT
                (SELECT count(*) FROM pg_catalog.pg_attribute
                    WHERE attrelid = to_regclass('public.foundation_bff_sessions')
                      AND attnum > 0 AND NOT attisdropped
                      AND (attname, atttypid) IN (
                          ('session_key', 'varchar'::regtype),
                          ('subject_id', 'uuid'::regtype),
                          ('ticket_ciphertext', 'bytea'::regtype),
                          ('created_utc', 'timestamptz'::regtype),
                          ('expires_utc', 'timestamptz'::regtype),
                          ('absolute_expires_utc', 'timestamptz'::regtype),
                          ('revoked_utc', 'timestamptz'::regtype),
                          ('revision', 'bigint'::regtype))) = 8
                AND EXISTS (SELECT 1 FROM pg_catalog.pg_constraint
                    WHERE conrelid = to_regclass('public.foundation_bff_sessions')
                      AND conname = 'pk_foundation_bff_sessions'
                      AND contype = 'p' AND convalidated)
                AND (SELECT count(*) FROM pg_catalog.pg_constraint
                    WHERE conrelid = to_regclass('public.foundation_bff_sessions')
                      AND contype = 'c' AND convalidated
                      AND conname IN ('ck_foundation_bff_expiry',
                                      'ck_foundation_bff_revocation',
                                      'ck_foundation_bff_subject')) = 3
                AND (SELECT count(*) FROM pg_catalog.pg_index i
                    JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
                    WHERE i.indrelid = to_regclass('public.foundation_bff_sessions')
                      AND i.indisvalid AND i.indisready
                      AND c.relname IN ('ix_foundation_bff_cleanup',
                                        'ix_foundation_bff_subject_active')) = 2;
            """
            : """
            SELECT CASE WHEN
                OBJECT_ID(N'dbo.FoundationBffSessions', N'U') IS NOT NULL
                AND COL_LENGTH(N'dbo.FoundationBffSessions', N'SessionKey') IS NOT NULL
                AND COL_LENGTH(N'dbo.FoundationBffSessions', N'TicketCiphertext') IS NOT NULL
                AND COL_LENGTH(N'dbo.FoundationBffSessions', N'CreatedUtc') IS NOT NULL
                AND COL_LENGTH(N'dbo.FoundationBffSessions', N'ExpiresUtc') IS NOT NULL
                AND COL_LENGTH(N'dbo.FoundationBffSessions', N'AbsoluteExpiresUtc') IS NOT NULL
                AND COL_LENGTH(N'dbo.FoundationBffSessions', N'RevokedUtc') IS NOT NULL
                AND COL_LENGTH(N'dbo.FoundationBffSessions', N'Revision') IS NOT NULL
                AND COL_LENGTH(N'dbo.FoundationBffSessions', N'SubjectId') IS NOT NULL
                AND EXISTS (
                    SELECT 1 FROM sys.key_constraints
                    WHERE parent_object_id = OBJECT_ID(N'dbo.FoundationBffSessions')
                        AND name = N'PK_FoundationBffSessions' AND type = 'PK')
                AND EXISTS (
                    SELECT 1 FROM sys.check_constraints
                    WHERE parent_object_id = OBJECT_ID(N'dbo.FoundationBffSessions')
                        AND name = N'CK_FoundationBffSessions_Expiry'
                        AND is_disabled = 0 AND is_not_trusted = 0)
                AND EXISTS (
                    SELECT 1 FROM sys.check_constraints
                    WHERE parent_object_id = OBJECT_ID(N'dbo.FoundationBffSessions')
                        AND name = N'CK_FoundationBffSessions_Revocation'
                        AND is_disabled = 0 AND is_not_trusted = 0)
                AND EXISTS (
                    SELECT 1 FROM sys.check_constraints
                    WHERE parent_object_id = OBJECT_ID(N'dbo.FoundationBffSessions')
                        AND name = N'CK_FoundationBffSessions_Subject'
                        AND is_disabled = 0 AND is_not_trusted = 0)
                AND EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE object_id = OBJECT_ID(N'dbo.FoundationBffSessions')
                        AND name = N'IX_FoundationBffSessions_Subject_Active'
                        AND is_disabled = 0)
                THEN 1 ELSE 0 END;
            """;
        var result = await SourceOwnedSqlTrace.ExecuteScalarAsync(command, ct);
        var valid = provider == DatabaseProvider.PostgreSql ? result is true : Convert.ToInt32(result) == 1;
        if (!valid)
            throw new InvalidOperationException(
                provider == DatabaseProvider.PostgreSql
                    ? "BFF PostgreSQL session schema/constraints are absent or unvalidated. Deploy and verify src/Web/Bff/PostgreSqlBffSessionStore.sql before enabling BFF."
                    : "BFF SQL Server session schema/constraints are absent, disabled or untrusted. Deploy and verify src/Web/Bff/SqlServerBffSessionStore.sql before enabling BFF.");
    }
}
