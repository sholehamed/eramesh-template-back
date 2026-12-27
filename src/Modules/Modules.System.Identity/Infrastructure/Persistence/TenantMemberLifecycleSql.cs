using System.Data;
using System.Data.Common;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>Fixed provider commands for pending members and hash-only invitations, on the caller's serializable transaction.</summary>
internal static partial class TenantMemberLifecycleSql
{
    internal sealed record Invitation(Guid Id, Guid TenantId, Guid TargetUserId, Guid IssuedByUserId,
        byte[] RecipientEmailHash, DateTime ExpiresAtUtc, DateTime? SubmittedAtUtc,
        DateTime? UsedAtUtc, DateTime? RevokedAtUtc);

    private static DbCommand Command(IdentityDbContext db, string sqlServer, string postgreSql)
    {
        if (!TenantSecuritySql.Supports(db)) throw new NotSupportedException("Unsupported member lifecycle provider.");
        var tx = db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("Member lifecycle writes require the caller transaction.");
        if (tx.IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Member lifecycle writes require serializable isolation.");
        var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx;
        command.CommandText = db.Database.IsNpgsql() ? postgreSql : sqlServer;
        return command;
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

    public static async Task RevokeOutstandingAsync(IdentityDbContext db, Guid tenantId, Guid targetId,
        DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[TenantMemberInvitations] SET [RevokedAtUtc] = @now
            WHERE [TenantId] = @tenant AND [TargetUserId] = @target AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
            """,
            """
            UPDATE "TenantMemberInvitations" SET "RevokedAtUtc" = @now
            WHERE "TenantId" = @tenant AND "TargetUserId" = @target AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
            """);
        Id(cmd, "@tenant", tenantId);
        Id(cmd, "@target", targetId);
        Time(cmd, "@now", now);
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task IssueAsync(IdentityDbContext db, Guid id, Guid tenantId, Guid targetId,
        Guid actorId, byte[] tokenHash, byte[] recipientHash, DateTime now, DateTime expiry, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            INSERT INTO [dbo].[TenantMemberInvitations]
                ([Id],[TenantId],[TargetUserId],[IssuedByUserId],[TokenHash],[RecipientEmailHash],[CreatedAtUtc],[ExpiresAtUtc])
            VALUES (@id,@tenant,@target,@actor,@token,@recipient,@now,@expiry)
            """,
            """
            INSERT INTO "TenantMemberInvitations"
                ("Id","TenantId","TargetUserId","IssuedByUserId","TokenHash","RecipientEmailHash","CreatedAtUtc","ExpiresAtUtc")
            VALUES (@id,@tenant,@target,@actor,@token,@recipient,@now,@expiry)
            """);
        Id(cmd, "@id", id);
        Id(cmd, "@tenant", tenantId);
        Id(cmd, "@target", targetId);
        Id(cmd, "@actor", actorId);
        Hash(cmd, "@token", tokenHash);
        Hash(cmd, "@recipient", recipientHash);
        Time(cmd, "@now", now);
        Time(cmd, "@expiry", expiry);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct) != 1)
            throw new InvalidOperationException("Invitation insert failed.");
    }

    public static async Task<int> ChangeDeliveryAsync(IdentityDbContext db, Guid id, bool submitted, DateTime now, CancellationToken ct)
    {
        await using var cmd = submitted
            ? Command(db,
                """
                UPDATE [dbo].[TenantMemberInvitations] SET [SubmittedAtUtc] = @now
                WHERE [Id] = @id AND [SubmittedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL AND [UsedAtUtc] IS NULL
                    AND [ExpiresAtUtc] > @now
                """,
                """
                UPDATE "TenantMemberInvitations" SET "SubmittedAtUtc" = @now
                WHERE "Id" = @id AND "SubmittedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL AND "UsedAtUtc" IS NULL
                    AND "ExpiresAtUtc" > @now
                """)
            : Command(db,
                """
                UPDATE [dbo].[TenantMemberInvitations] SET [RevokedAtUtc] = @now
                WHERE [Id] = @id AND [SubmittedAtUtc] IS NULL AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
                """,
                """
                UPDATE "TenantMemberInvitations" SET "RevokedAtUtc" = @now
                WHERE "Id" = @id AND "SubmittedAtUtc" IS NULL AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
                """);
        Id(cmd, "@id", id);
        Time(cmd, "@now", now);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task<Invitation?> ReadDeliveryAsync(IdentityDbContext db, Guid id, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT [Id],[TenantId],[TargetUserId],[IssuedByUserId],[RecipientEmailHash],[ExpiresAtUtc],[SubmittedAtUtc],[UsedAtUtc],[RevokedAtUtc]
            FROM [dbo].[TenantMemberInvitations] WHERE [Id] = @id
            """,
            """
            SELECT "Id","TenantId","TargetUserId","IssuedByUserId","RecipientEmailHash","ExpiresAtUtc","SubmittedAtUtc","UsedAtUtc","RevokedAtUtc"
            FROM "TenantMemberInvitations" WHERE "Id" = @id
            """);
        Id(cmd, "@id", id);
        return await ReadAsync(cmd, ct);
    }

    public static async Task<Invitation?> LockByHashAsync(IdentityDbContext db, byte[] hash, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT [Id],[TenantId],[TargetUserId],[IssuedByUserId],[RecipientEmailHash],[ExpiresAtUtc],[SubmittedAtUtc],[UsedAtUtc],[RevokedAtUtc]
            FROM [dbo].[TenantMemberInvitations] WITH (UPDLOCK,HOLDLOCK) WHERE [TokenHash] = @hash
            """,
            """
            SELECT "Id","TenantId","TargetUserId","IssuedByUserId","RecipientEmailHash","ExpiresAtUtc","SubmittedAtUtc","UsedAtUtc","RevokedAtUtc"
            FROM "TenantMemberInvitations" WHERE "TokenHash" = @hash FOR UPDATE
            """);
        Hash(cmd, "@hash", hash);
        return await ReadAsync(cmd, ct);
    }

    private static async Task<Invitation?> ReadAsync(DbCommand cmd, CancellationToken ct)
    {
        await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(cmd, ct);
        if (!await reader.ReadAsync(ct)) return null;
        DateTime Utc(int index) => DateTime.SpecifyKind(reader.GetDateTime(index), DateTimeKind.Utc);
        DateTime? Optional(int index) => reader.IsDBNull(index) ? null : Utc(index);
        var row = new Invitation(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
            reader.GetFieldValue<byte[]>(4), Utc(5), Optional(6), Optional(7), Optional(8));
        if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Invitation key is not unique.");
        return row;
    }

    public static async Task<int> ConsumeAsync(IdentityDbContext db, Guid id, DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[TenantMemberInvitations] SET [UsedAtUtc] = @now
            WHERE [Id] = @id AND [SubmittedAtUtc] IS NOT NULL AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
                AND [ExpiresAtUtc] > @now
            """,
            """
            UPDATE "TenantMemberInvitations" SET "UsedAtUtc" = @now
            WHERE "Id" = @id AND "SubmittedAtUtc" IS NOT NULL AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
                AND "ExpiresAtUtc" > @now
            """);
        Id(cmd, "@id", id);
        Time(cmd, "@now", now);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task AuditAsync(IdentityDbContext db, Guid tenantId, Guid actor, Guid target, string action, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            INSERT INTO [dbo].[TenantMemberLifecycleAuditEntries]
                ([Id],[TenantId],[ActorUserId],[TargetUserId],[Action],[OccurredAtUtc])
            VALUES (@id,@tenant,@actor,@target,@action,SYSUTCDATETIME())
            """,
            """
            INSERT INTO "TenantMemberLifecycleAuditEntries"
                ("Id","TenantId","ActorUserId","TargetUserId","Action","OccurredAtUtc")
            VALUES (@id,@tenant,@actor,@target,@action,clock_timestamp())
            """);
        Id(cmd, "@id", Guid.NewGuid());
        Id(cmd, "@tenant", tenantId);
        Id(cmd, "@actor", actor);
        Id(cmd, "@target", target);
        ProviderDbCommand.AddParameter(cmd, "@action", DbType.String, action, 32);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct) != 1)
            throw new InvalidOperationException("Member lifecycle audit insert failed.");
    }
}
