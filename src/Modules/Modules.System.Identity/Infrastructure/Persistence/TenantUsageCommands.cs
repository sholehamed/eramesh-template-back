using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Infrastructure.Shared.Observability;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Npgsql;
using NpgsqlTypes;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>Provider-specific storage commands for the same usage decision service.</summary>
internal sealed class TenantUsageCommands(IdentityDbContext db)
{
    internal enum Operation { ReadEvents, ReadBalance, CreateBalance, UpdateBalance, AppendConsume, ReverseBalance, AppendReverse }

    public bool HasSerializableTransaction =>
        db.Database.CurrentTransaction?.GetDbTransaction() is
            { IsolationLevel: IsolationLevel.Serializable } tx &&
        ((db.Database.IsSqlServer() && tx is SqlTransaction) ||
         (db.Database.IsNpgsql() && tx is NpgsqlTransaction));

    public bool SupportsPeriodPrecision(DateTime value) =>
        !db.Database.IsNpgsql() || value.Ticks % 10 == 0;

    private DbCommand Create(string sql)
    {
        if (!HasSerializableTransaction)
            throw new InvalidOperationException("Usage storage requires the caller's serializable provider transaction.");
        var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = sql;
        return command;
    }

    public DbCommand Command(Operation operation, Guid tenant, string code, DateTime start, string? operationKey = null)
    {
        var cmd = Create(db.Database.IsNpgsql() ? PostgreSql(operation) : SqlServer(operation));
        Add(cmd, "@tenant", DbType.Guid, tenant);
        Add(cmd, "@code", DbType.String, db.Database.IsNpgsql() ? code.ToLowerInvariant() : code, 150);
        Add(cmd, "@start", DbType.DateTime2, start);
        if (operationKey is not null) Add(cmd, "@operation", DbType.String, operationKey, 128);
        return cmd;
    }

    public bool SupportsProjection => db.Database.IsSqlServer() || db.Database.IsNpgsql();

    public DbConnection CreateProjectionConnection() => db.Database.IsNpgsql()
        ? new NpgsqlConnection(db.Database.GetConnectionString())
        : db.Database.IsSqlServer()
            ? new SqlConnection(db.Database.GetConnectionString())
            : throw new InvalidOperationException("Unsupported usage projection provider.");

    public DbCommand ProjectionCommand(DbConnection connection, Guid tenant, string code, DateTime start)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = db.Database.IsNpgsql()
            ? """
              SELECT "ConsumedUnits", "PeriodEndUtc" FROM "TenantUsageBalances"
              WHERE "TenantId"=@tenant AND "CapabilityCode"=@code AND "PeriodStartUtc"=@start;
              """
            : """
              SELECT ConsumedUnits, PeriodEndUtc FROM dbo.TenantUsageBalances
              WHERE TenantId=@tenant AND CapabilityCode=@code AND PeriodStartUtc=@start;
              """;
        Add(cmd, "@tenant", DbType.Guid, tenant);
        Add(cmd, "@code", DbType.String, db.Database.IsNpgsql() ? code.ToLowerInvariant() : code, 150);
        Add(cmd, "@start", DbType.DateTime2, start);
        return cmd;
    }

    public static void Add(DbCommand cmd, string name, DbType type, object value, int? size = null)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        if (parameter is NpgsqlParameter pg && type == DbType.DateTime2)
            pg.NpgsqlDbType = NpgsqlDbType.TimestampTz;
        else
            parameter.DbType = type;
        if (size.HasValue) parameter.Size = size.Value;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }

    public async Task<bool> LockAsync(Guid tenant, string code, DateTime? start, CancellationToken ct)
    {
        // Preserve the deployed SQL Server lock namespace. PostgreSQL uses a
        // deterministic 64-bit key (not process-local string.GetHashCode).
        var key = (start.HasValue ? "quota:" : "count:") +
                  tenant.ToString("N") + ":" + code.ToLowerInvariant() +
                  (start.HasValue ? ":" + start.Value.ToString("yyyyMMddHHmmssfffffff",
                      global::System.Globalization.CultureInfo.InvariantCulture) : "");
        if (key.Length > 255) return false;

        if (db.Database.IsSqlServer())
        {
            await using var cmd = Create(
                "DECLARE @result int; EXEC @result = sys.sp_getapplock " +
                "@Resource=@lockName, @LockMode=N'Exclusive', " +
                "@LockOwner=N'Transaction', @LockTimeout=10000; SELECT @result;");
            Add(cmd, "@lockName", DbType.String, key, 255);
            return await SourceOwnedSqlTrace.ExecuteScalarAsync(cmd, ct) is int result && result >= 0;
        }

        // Try-lock polling bounds waiting without aborting the transaction on
        // a lock_timeout error. The lock is automatically released on commit/rollback.
        var hash = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        await using var pg = Create("SELECT pg_try_advisory_xact_lock(@lockKey);");
        Add(pg, "@lockKey", DbType.Int64, hash);
        var elapsed = Stopwatch.StartNew();
        do
        {
            if (await SourceOwnedSqlTrace.ExecuteScalarAsync(pg, ct) is true) return true;
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(10)) return false;
            await Task.Delay(50, ct);
        } while (true);
    }

    // Only fixed, reviewable SQL templates. Parameter values are never interpolated.
    private static string SqlServer(Operation operation) => operation switch
    {
        Operation.ReadEvents => """
            SELECT EventKind, Units FROM dbo.TenantUsageEvents WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantId=@tenant AND CapabilityCode=@code
              AND PeriodStartUtc=@start AND OperationKey=@operation;
            """,
        Operation.ReadBalance => """
            SELECT ConsumedUnits, PeriodEndUtc
            FROM dbo.TenantUsageBalances WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantId=@tenant AND CapabilityCode=@code AND PeriodStartUtc=@start;
            """,
        Operation.CreateBalance => """
            INSERT dbo.TenantUsageBalances
                (TenantId, CapabilityCode, PeriodStartUtc, PeriodEndUtc, ConsumedUnits)
            VALUES (@tenant, @code, @start, @end, @next);
            """,
        Operation.UpdateBalance => """
            UPDATE dbo.TenantUsageBalances
            SET ConsumedUnits=@next, UpdatedAtUtc=SYSUTCDATETIME()
            WHERE TenantId=@tenant AND CapabilityCode=@code AND PeriodStartUtc=@start;
            """,
        Operation.AppendConsume => """
            INSERT dbo.TenantUsageEvents
                (TenantId, CapabilityCode, PeriodStartUtc,
                 OperationKey, EventKind, Units, ActorUserId)
            VALUES (@tenant, @code, @start, @operation, N'Consume', @units, @actor);
            """,
        Operation.ReverseBalance => """
            UPDATE dbo.TenantUsageBalances
            SET ConsumedUnits=ConsumedUnits-@units, UpdatedAtUtc=SYSUTCDATETIME()
            WHERE TenantId=@tenant AND CapabilityCode=@code
              AND PeriodStartUtc=@start AND ConsumedUnits>=@units;
            """,
        Operation.AppendReverse => """
            INSERT dbo.TenantUsageEvents
                (TenantId, CapabilityCode, PeriodStartUtc,
                 OperationKey, EventKind, Units, ActorUserId)
            VALUES (@tenant, @code, @start, @operation, N'Reverse', @units, @actor);
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private static string PostgreSql(Operation operation) => operation switch
    {
        Operation.ReadEvents => """
            SELECT "EventKind", "Units" FROM "TenantUsageEvents"
            WHERE "TenantId"=@tenant AND "CapabilityCode"=@code
              AND "PeriodStartUtc"=@start AND "OperationKey"=@operation
            FOR UPDATE;
            """,
        Operation.ReadBalance => """
            SELECT "ConsumedUnits", "PeriodEndUtc" FROM "TenantUsageBalances"
            WHERE "TenantId"=@tenant AND "CapabilityCode"=@code AND "PeriodStartUtc"=@start
            FOR UPDATE;
            """,
        Operation.CreateBalance => """
            INSERT INTO "TenantUsageBalances"
                ("TenantId", "CapabilityCode", "PeriodStartUtc", "PeriodEndUtc", "ConsumedUnits")
            VALUES (@tenant, @code, @start, @end, @next)
            ON CONFLICT ("TenantId", "CapabilityCode", "PeriodStartUtc") DO NOTHING;
            """,
        Operation.UpdateBalance => """
            UPDATE "TenantUsageBalances"
            SET "ConsumedUnits"=@next, "UpdatedAtUtc"=clock_timestamp()
            WHERE "TenantId"=@tenant AND "CapabilityCode"=@code AND "PeriodStartUtc"=@start;
            """,
        Operation.AppendConsume => """
            INSERT INTO "TenantUsageEvents"
                ("TenantId", "CapabilityCode", "PeriodStartUtc", "OperationKey", "EventKind", "Units", "ActorUserId")
            VALUES (@tenant, @code, @start, @operation, 'Consume', @units, @actor);
            """,
        Operation.ReverseBalance => """
            UPDATE "TenantUsageBalances"
            SET "ConsumedUnits"="ConsumedUnits"-@units, "UpdatedAtUtc"=clock_timestamp()
            WHERE "TenantId"=@tenant AND "CapabilityCode"=@code AND "PeriodStartUtc"=@start AND "ConsumedUnits">=@units;
            """,
        Operation.AppendReverse => """
            INSERT INTO "TenantUsageEvents"
                ("TenantId", "CapabilityCode", "PeriodStartUtc", "OperationKey", "EventKind", "Units", "ActorUserId")
            VALUES (@tenant, @code, @start, @operation, 'Reverse', @units, @actor);
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
}
