using System.Data;
using System.Data.Common;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Data.SqlClient;
using Npgsql;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>System-only initial credential commands; never accept a Tenant identifier.</summary>
internal static class SystemAccountFirstLoginSql
{
    internal static bool Supports(IdentityDbContext db) => db.Database.IsSqlServer() || db.Database.IsNpgsql();

    internal static DbCommand Command(IdentityDbContext db, string sqlServer, string postgreSql)
    {
        if (!Supports(db)) throw new NotSupportedException("Unsupported System lifecycle provider.");
        var tx = db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("System lifecycle writes require the caller transaction.");
        if (tx.IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("System lifecycle writes require serializable isolation.");
        var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = db.Database.IsNpgsql() ? postgreSql : sqlServer;
        return cmd;
    }

    private static void Id(DbCommand cmd, string key, Guid value) =>
        ProviderDbCommand.AddParameter(cmd, key, DbType.Guid, value);
    private static void Time(DbCommand cmd, string key, DateTime value) =>
        ProviderDbCommand.AddParameter(cmd, key, DbType.DateTime2, value);
    private static void Hash(DbCommand cmd, string key, byte[] value)
    {
        if (value.Length != 32) throw new ArgumentException("Expected SHA-256 digest.");
        ProviderDbCommand.AddParameter(cmd, key, DbType.Binary, value, 32);
    }

    // Only concurrency errors are mapped to the established conflict outcomes.
    internal static bool IsSerializationAbort(Exception error) => error switch
    {
        DbUpdateConcurrencyException => true,
        PostgresException pg => pg.SqlState is "40001" or "40P01",
        SqlException sql => sql.Number is 1205 or 3960,
        DbUpdateException update when update.InnerException is not null => IsSerializationAbort(update.InnerException),
        InvalidOperationException wrapper when wrapper.InnerException is not null => IsSerializationAbort(wrapper.InnerException),
        _ => false
    };

    internal static bool IsDuplicate(Exception error) => error switch
    {
        PostgresException pg => pg.SqlState == "23505",
        SqlException sql => sql.Number is 2601 or 2627,
        DbUpdateException update when update.InnerException is not null => IsDuplicate(update.InnerException),
        _ => false
    };

    // A suspended previously activated account must use the dedicated lifecycle
    // workflow, not initial credential issuance (which is not password reset).
    internal static async Task<bool> HasActivatedAsync(IdentityDbContext db, Guid target, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT CAST(COUNT(*) AS int) FROM [dbo].[SystemAccountLifecycleAuditEntries]
            WHERE [TargetUserId]=@target AND [Action]='temp_activated'
            """,
            """
            SELECT CAST(COUNT(*) AS int) FROM "SystemAccountLifecycleAuditEntries"
            WHERE "TargetUserId"=@target AND "Action"='temp_activated'
            """);
        Id(cmd, "@target", target);
        return Convert.ToInt32(await SourceOwnedSqlTrace.ExecuteScalarAsync(cmd, ct)) > 0;
    }

    public static async Task AuditAsync(IdentityDbContext db, Guid actor, Guid target, string action, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            INSERT INTO [dbo].[SystemAccountLifecycleAuditEntries]
                ([Id],[ActorUserId],[TargetUserId],[Action],[OccurredAtUtc])
            VALUES (@id,@actor,@target,@action,SYSUTCDATETIME())
            """,
            """
            INSERT INTO "SystemAccountLifecycleAuditEntries"
                ("Id","ActorUserId","TargetUserId","Action","OccurredAtUtc")
            VALUES (@id,@actor,@target,@action,clock_timestamp())
            """);
        Id(cmd, "@id", Guid.NewGuid()); Id(cmd, "@actor", actor); Id(cmd, "@target", target);
        ProviderDbCommand.AddParameter(cmd, "@action", DbType.String, action, 32);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct) != 1)
            throw new InvalidOperationException("System lifecycle audit insert failed.");
    }

    internal sealed record TemporaryCredential(Guid Id, Guid TargetUserId, string PasswordHash,
        DateTime ExpiresAtUtc, DateTime? UsedAtUtc, DateTime? RevokedAtUtc, int FailedAttempts);
    internal sealed record FirstLoginChallenge(Guid Id, Guid TargetUserId, Guid TemporaryCredentialId,
        DateTime ExpiresAtUtc, DateTime? UsedAtUtc, DateTime? RevokedAtUtc);

    public static async Task RevokeTemporaryCredentialsAsync(IdentityDbContext db, Guid target,
        DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[SystemAccountTemporaryCredentials] SET [RevokedAtUtc]=@now
            WHERE [TargetUserId]=@target AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
            """,
            """
            UPDATE "SystemAccountTemporaryCredentials" SET "RevokedAtUtc"=@now
            WHERE "TargetUserId"=@target AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
            """);
        Id(cmd, "@target", target); Time(cmd, "@now", now);
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task RevokeFirstLoginChallengesAsync(IdentityDbContext db, Guid target,
        DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[SystemAccountFirstLoginChallenges] SET [RevokedAtUtc]=@now
            WHERE [TargetUserId]=@target AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
            """,
            """
            UPDATE "SystemAccountFirstLoginChallenges" SET "RevokedAtUtc"=@now
            WHERE "TargetUserId"=@target AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
            """);
        Id(cmd, "@target", target); Time(cmd, "@now", now);
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task InsertTemporaryCredentialAsync(IdentityDbContext db, Guid target, Guid actor,
        string passwordHash, DateTime now, DateTime expires, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            INSERT INTO [dbo].[SystemAccountTemporaryCredentials]
                ([Id],[TargetUserId],[IssuedByUserId],[PasswordHash],[CreatedAtUtc],[ExpiresAtUtc],[FailedAttempts])
            VALUES (@id,@target,@actor,@passwordHash,@now,@expires,0)
            """,
            """
            INSERT INTO "SystemAccountTemporaryCredentials"
                ("Id","TargetUserId","IssuedByUserId","PasswordHash","CreatedAtUtc","ExpiresAtUtc","FailedAttempts")
            VALUES (@id,@target,@actor,@passwordHash,@now,@expires,0)
            """);
        Id(cmd, "@id", Guid.NewGuid()); Id(cmd, "@target", target); Id(cmd, "@actor", actor);
        ProviderDbCommand.AddParameter(cmd, "@passwordHash", DbType.String, passwordHash);
        Time(cmd, "@now", now); Time(cmd, "@expires", expires);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct) != 1)
            throw new InvalidOperationException("Temporary credential insert failed.");
    }

    public static async Task<TemporaryCredential?> LockCurrentCredentialAsync(IdentityDbContext db, Guid target, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT TOP (1) [Id],[TargetUserId],[PasswordHash],[ExpiresAtUtc],[UsedAtUtc],[RevokedAtUtc],[FailedAttempts]
            FROM [dbo].[SystemAccountTemporaryCredentials] WITH (UPDLOCK,HOLDLOCK)
            WHERE [TargetUserId]=@target AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
            ORDER BY [CreatedAtUtc] DESC,[Id] DESC
            """,
            """
            SELECT "Id","TargetUserId","PasswordHash","ExpiresAtUtc","UsedAtUtc","RevokedAtUtc","FailedAttempts"
            FROM "SystemAccountTemporaryCredentials"
            WHERE "TargetUserId"=@target AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
            ORDER BY "CreatedAtUtc" DESC,"Id" DESC LIMIT 1 FOR UPDATE
            """);
        Id(cmd, "@target", target);
        return await ReadCredentialAsync(cmd, ct);
    }

    public static async Task<TemporaryCredential?> LockCredentialAsync(IdentityDbContext db, Guid id, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT [Id],[TargetUserId],[PasswordHash],[ExpiresAtUtc],[UsedAtUtc],[RevokedAtUtc],[FailedAttempts]
            FROM [dbo].[SystemAccountTemporaryCredentials] WITH (UPDLOCK,HOLDLOCK) WHERE [Id]=@id
            """,
            """
            SELECT "Id","TargetUserId","PasswordHash","ExpiresAtUtc","UsedAtUtc","RevokedAtUtc","FailedAttempts"
            FROM "SystemAccountTemporaryCredentials" WHERE "Id"=@id FOR UPDATE
            """);
        Id(cmd, "@id", id);
        return await ReadCredentialAsync(cmd, ct);
    }

    private static async Task<TemporaryCredential?> ReadCredentialAsync(DbCommand cmd, CancellationToken ct)
    {
        await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(cmd, ct);
        if (!await reader.ReadAsync(ct)) return null;
        DateTime Utc(int index) => DateTime.SpecifyKind(reader.GetDateTime(index), DateTimeKind.Utc);
        DateTime? Optional(int index) => reader.IsDBNull(index) ? null : Utc(index);
        var row = new TemporaryCredential(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            Utc(3), Optional(4), Optional(5), reader.GetInt32(6));
        if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Credential key is not unique.");
        return row;
    }

    public static async Task<int> RecordFailedAttemptAsync(IdentityDbContext db, Guid id, DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[SystemAccountTemporaryCredentials] SET [FailedAttempts]=[FailedAttempts]+1
            WHERE [Id]=@id AND [FailedAttempts]<5 AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL AND [ExpiresAtUtc]>@now
            """,
            """
            UPDATE "SystemAccountTemporaryCredentials" SET "FailedAttempts"="FailedAttempts"+1
            WHERE "Id"=@id AND "FailedAttempts"<5 AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL AND "ExpiresAtUtc">@now
            """);
        Id(cmd, "@id", id); Time(cmd, "@now", now);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task InsertFirstLoginChallengeAsync(IdentityDbContext db, Guid target, Guid credential,
        byte[] digest, DateTime now, DateTime expires, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            INSERT INTO [dbo].[SystemAccountFirstLoginChallenges]
                ([Id],[TargetUserId],[TemporaryCredentialId],[TokenHash],[CreatedAtUtc],[ExpiresAtUtc])
            VALUES (@id,@target,@credential,@digest,@now,@expires)
            """,
            """
            INSERT INTO "SystemAccountFirstLoginChallenges"
                ("Id","TargetUserId","TemporaryCredentialId","TokenHash","CreatedAtUtc","ExpiresAtUtc")
            VALUES (@id,@target,@credential,@digest,@now,@expires)
            """);
        Id(cmd, "@id", Guid.NewGuid()); Id(cmd, "@target", target); Id(cmd, "@credential", credential);
        Hash(cmd, "@digest", digest); Time(cmd, "@now", now); Time(cmd, "@expires", expires);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct) != 1)
            throw new InvalidOperationException("First-login challenge insert failed.");
    }

    public static async Task<FirstLoginChallenge?> LockFirstLoginChallengeAsync(IdentityDbContext db, byte[] digest, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT [Id],[TargetUserId],[TemporaryCredentialId],[ExpiresAtUtc],[UsedAtUtc],[RevokedAtUtc]
            FROM [dbo].[SystemAccountFirstLoginChallenges] WITH (UPDLOCK,HOLDLOCK) WHERE [TokenHash]=@digest
            """,
            """
            SELECT "Id","TargetUserId","TemporaryCredentialId","ExpiresAtUtc","UsedAtUtc","RevokedAtUtc"
            FROM "SystemAccountFirstLoginChallenges" WHERE "TokenHash"=@digest FOR UPDATE
            """);
        Hash(cmd, "@digest", digest);
        await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(cmd, ct);
        if (!await reader.ReadAsync(ct)) return null;
        DateTime Utc(int index) => DateTime.SpecifyKind(reader.GetDateTime(index), DateTimeKind.Utc);
        DateTime? Optional(int index) => reader.IsDBNull(index) ? null : Utc(index);
        var row = new FirstLoginChallenge(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            Utc(3), Optional(4), Optional(5));
        if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Challenge hash is not unique.");
        return row;
    }

    public static async Task<int> ConsumeFirstLoginChallengeAsync(IdentityDbContext db, Guid id, DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[SystemAccountFirstLoginChallenges] SET [UsedAtUtc]=@now
            WHERE [Id]=@id AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL AND [ExpiresAtUtc]>@now
            """,
            """
            UPDATE "SystemAccountFirstLoginChallenges" SET "UsedAtUtc"=@now
            WHERE "Id"=@id AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL AND "ExpiresAtUtc">@now
            """);
        Id(cmd, "@id", id); Time(cmd, "@now", now);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task<int> ConsumeTemporaryCredentialAsync(IdentityDbContext db, Guid id, DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[SystemAccountTemporaryCredentials] SET [UsedAtUtc]=@now
            WHERE [Id]=@id AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL AND [ExpiresAtUtc]>@now AND [FailedAttempts]<5
            """,
            """
            UPDATE "SystemAccountTemporaryCredentials" SET "UsedAtUtc"=@now
            WHERE "Id"=@id AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL AND "ExpiresAtUtc">@now AND "FailedAttempts"<5
            """);
        Id(cmd, "@id", id); Time(cmd, "@now", now);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }
}
