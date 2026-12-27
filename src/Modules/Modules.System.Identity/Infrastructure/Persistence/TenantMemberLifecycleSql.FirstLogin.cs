using System.Data;
using System.Data.Common;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>Tenant first-login commands share the reviewed member lifecycle serializable transaction.</summary>
internal static partial class TenantMemberLifecycleSql
{
    internal sealed record TemporaryCredential(Guid Id, Guid TenantId, Guid TargetUserId, string PasswordHash,
        DateTime ExpiresAtUtc, DateTime? UsedAtUtc, DateTime? RevokedAtUtc, int FailedAttempts);
    internal sealed record FirstLoginChallenge(Guid Id, Guid TenantId, Guid TargetUserId, Guid TemporaryCredentialId,
        DateTime ExpiresAtUtc, DateTime? UsedAtUtc, DateTime? RevokedAtUtc);

    public static async Task RevokeTemporaryCredentialsAsync(IdentityDbContext db, Guid tenant, Guid target,
        DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[TenantMemberTemporaryCredentials] SET [RevokedAtUtc]=@now
            WHERE [TenantId]=@tenant AND [TargetUserId]=@target AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
            """,
            """
            UPDATE "TenantMemberTemporaryCredentials" SET "RevokedAtUtc"=@now
            WHERE "TenantId"=@tenant AND "TargetUserId"=@target AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
            """);
        Id(cmd, "@tenant", tenant); Id(cmd, "@target", target); Time(cmd, "@now", now);
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task RevokeFirstLoginChallengesAsync(IdentityDbContext db, Guid tenant, Guid target,
        DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[TenantMemberFirstLoginChallenges] SET [RevokedAtUtc]=@now
            WHERE [TenantId]=@tenant AND [TargetUserId]=@target AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
            """,
            """
            UPDATE "TenantMemberFirstLoginChallenges" SET "RevokedAtUtc"=@now
            WHERE "TenantId"=@tenant AND "TargetUserId"=@target AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
            """);
        Id(cmd, "@tenant", tenant); Id(cmd, "@target", target); Time(cmd, "@now", now);
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task InsertTemporaryCredentialAsync(IdentityDbContext db, Guid tenant, Guid target, Guid actor,
        string passwordHash, DateTime now, DateTime expires, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            INSERT INTO [dbo].[TenantMemberTemporaryCredentials]
                ([Id],[TenantId],[TargetUserId],[IssuedByUserId],[PasswordHash],[CreatedAtUtc],[ExpiresAtUtc],[FailedAttempts])
            VALUES (@id,@tenant,@target,@actor,@passwordHash,@now,@expires,0)
            """,
            """
            INSERT INTO "TenantMemberTemporaryCredentials"
                ("Id","TenantId","TargetUserId","IssuedByUserId","PasswordHash","CreatedAtUtc","ExpiresAtUtc","FailedAttempts")
            VALUES (@id,@tenant,@target,@actor,@passwordHash,@now,@expires,0)
            """);
        Id(cmd, "@id", Guid.NewGuid()); Id(cmd, "@tenant", tenant); Id(cmd, "@target", target); Id(cmd, "@actor", actor);
        ProviderDbCommand.AddParameter(cmd, "@passwordHash", DbType.String, passwordHash);
        Time(cmd, "@now", now); Time(cmd, "@expires", expires);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct) != 1)
            throw new InvalidOperationException("Temporary credential insert failed.");
    }

    public static async Task<TemporaryCredential?> LockCurrentCredentialAsync(IdentityDbContext db, Guid tenant, Guid target, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT TOP (1) [Id],[TenantId],[TargetUserId],[PasswordHash],[ExpiresAtUtc],[UsedAtUtc],[RevokedAtUtc],[FailedAttempts]
            FROM [dbo].[TenantMemberTemporaryCredentials] WITH (UPDLOCK,HOLDLOCK)
            WHERE [TenantId]=@tenant AND [TargetUserId]=@target AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL
            ORDER BY [CreatedAtUtc] DESC,[Id] DESC
            """,
            """
            SELECT "Id","TenantId","TargetUserId","PasswordHash","ExpiresAtUtc","UsedAtUtc","RevokedAtUtc","FailedAttempts"
            FROM "TenantMemberTemporaryCredentials"
            WHERE "TenantId"=@tenant AND "TargetUserId"=@target AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL
            ORDER BY "CreatedAtUtc" DESC,"Id" DESC LIMIT 1 FOR UPDATE
            """);
        Id(cmd, "@tenant", tenant); Id(cmd, "@target", target);
        return await ReadCredentialAsync(cmd, ct);
    }

    public static async Task<TemporaryCredential?> LockCredentialAsync(IdentityDbContext db, Guid id, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT [Id],[TenantId],[TargetUserId],[PasswordHash],[ExpiresAtUtc],[UsedAtUtc],[RevokedAtUtc],[FailedAttempts]
            FROM [dbo].[TenantMemberTemporaryCredentials] WITH (UPDLOCK,HOLDLOCK) WHERE [Id]=@id
            """,
            """
            SELECT "Id","TenantId","TargetUserId","PasswordHash","ExpiresAtUtc","UsedAtUtc","RevokedAtUtc","FailedAttempts"
            FROM "TenantMemberTemporaryCredentials" WHERE "Id"=@id FOR UPDATE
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
        var row = new TemporaryCredential(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
            Utc(4), Optional(5), Optional(6), reader.GetInt32(7));
        if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Credential key is not unique.");
        return row;
    }

    public static async Task<int> RecordFailedAttemptAsync(IdentityDbContext db, Guid id, DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[TenantMemberTemporaryCredentials] SET [FailedAttempts]=[FailedAttempts]+1
            WHERE [Id]=@id AND [FailedAttempts]<5 AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL AND [ExpiresAtUtc]>@now
            """,
            """
            UPDATE "TenantMemberTemporaryCredentials" SET "FailedAttempts"="FailedAttempts"+1
            WHERE "Id"=@id AND "FailedAttempts"<5 AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL AND "ExpiresAtUtc">@now
            """);
        Id(cmd, "@id", id); Time(cmd, "@now", now);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task InsertFirstLoginChallengeAsync(IdentityDbContext db, Guid tenant, Guid target, Guid credential,
        byte[] digest, DateTime now, DateTime expires, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            INSERT INTO [dbo].[TenantMemberFirstLoginChallenges]
                ([Id],[TenantId],[TargetUserId],[TemporaryCredentialId],[TokenHash],[CreatedAtUtc],[ExpiresAtUtc])
            VALUES (@id,@tenant,@target,@credential,@digest,@now,@expires)
            """,
            """
            INSERT INTO "TenantMemberFirstLoginChallenges"
                ("Id","TenantId","TargetUserId","TemporaryCredentialId","TokenHash","CreatedAtUtc","ExpiresAtUtc")
            VALUES (@id,@tenant,@target,@credential,@digest,@now,@expires)
            """);
        Id(cmd, "@id", Guid.NewGuid()); Id(cmd, "@tenant", tenant); Id(cmd, "@target", target); Id(cmd, "@credential", credential);
        Hash(cmd, "@digest", digest); Time(cmd, "@now", now); Time(cmd, "@expires", expires);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct) != 1)
            throw new InvalidOperationException("First-login challenge insert failed.");
    }

    public static async Task<FirstLoginChallenge?> LockFirstLoginChallengeAsync(IdentityDbContext db, byte[] digest, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            SELECT [Id],[TenantId],[TargetUserId],[TemporaryCredentialId],[ExpiresAtUtc],[UsedAtUtc],[RevokedAtUtc]
            FROM [dbo].[TenantMemberFirstLoginChallenges] WITH (UPDLOCK,HOLDLOCK) WHERE [TokenHash]=@digest
            """,
            """
            SELECT "Id","TenantId","TargetUserId","TemporaryCredentialId","ExpiresAtUtc","UsedAtUtc","RevokedAtUtc"
            FROM "TenantMemberFirstLoginChallenges" WHERE "TokenHash"=@digest FOR UPDATE
            """);
        Hash(cmd, "@digest", digest);
        await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(cmd, ct);
        if (!await reader.ReadAsync(ct)) return null;
        DateTime Utc(int index) => DateTime.SpecifyKind(reader.GetDateTime(index), DateTimeKind.Utc);
        DateTime? Optional(int index) => reader.IsDBNull(index) ? null : Utc(index);
        var row = new FirstLoginChallenge(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
            Utc(4), Optional(5), Optional(6));
        if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Challenge hash is not unique.");
        return row;
    }

    public static async Task<int> ConsumeFirstLoginChallengeAsync(IdentityDbContext db, Guid id, DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[TenantMemberFirstLoginChallenges] SET [UsedAtUtc]=@now
            WHERE [Id]=@id AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL AND [ExpiresAtUtc]>@now
            """,
            """
            UPDATE "TenantMemberFirstLoginChallenges" SET "UsedAtUtc"=@now
            WHERE "Id"=@id AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL AND "ExpiresAtUtc">@now
            """);
        Id(cmd, "@id", id); Time(cmd, "@now", now);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }

    public static async Task<int> ConsumeTemporaryCredentialAsync(IdentityDbContext db, Guid id, DateTime now, CancellationToken ct)
    {
        await using var cmd = Command(db,
            """
            UPDATE [dbo].[TenantMemberTemporaryCredentials] SET [UsedAtUtc]=@now
            WHERE [Id]=@id AND [UsedAtUtc] IS NULL AND [RevokedAtUtc] IS NULL AND [ExpiresAtUtc]>@now AND [FailedAttempts]<5
            """,
            """
            UPDATE "TenantMemberTemporaryCredentials" SET "UsedAtUtc"=@now
            WHERE "Id"=@id AND "UsedAtUtc" IS NULL AND "RevokedAtUtc" IS NULL AND "ExpiresAtUtc">@now AND "FailedAttempts"<5
            """);
        Id(cmd, "@id", id); Time(cmd, "@now", now);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(cmd, ct);
    }
}
