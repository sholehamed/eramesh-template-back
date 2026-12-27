using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Domain.Entities;
using Npgsql;
using NpgsqlTypes;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>Provider-specific concurrency and immutable ledger commands for tenant security writers.</summary>
internal static class TenantSecuritySql
{
    internal enum Target { Role, Group, Member }

    public static bool Supports(IdentityDbContext db) => db.Database.IsSqlServer() || db.Database.IsNpgsql();

    private static DbCommand Command(IdentityDbContext db, string sqlServer, string postgreSql)
    {
        if (!Supports(db)) throw new NotSupportedException("Unsupported tenant security provider.");
        var tx = db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("Tenant security writes require the caller transaction.");
        if (tx.IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Tenant security writes require serializable isolation.");
        var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx;
        command.CommandText = db.Database.IsNpgsql() ? postgreSql : sqlServer;
        return command;
    }

    /// <summary>A no-op field update advances the provider-owned concurrency token for the whole grant set.</summary>
    public static async Task<int> TouchAsync(IdentityDbContext db, Target target, Guid id, Guid tenant,
        byte[] expected, CancellationToken ct)
    {
        if (expected.Length != 8) return 0;
        var postgres = db.Database.IsNpgsql();
        var numeric = postgres ? BinaryPrimitives.ReadUInt64BigEndian(expected) : 0UL;
        if (postgres && numeric > uint.MaxValue) return 0;

        var (sqlServer, postgreSql) = target switch
        {
            Target.Role => (
                "UPDATE [dbo].[Roles] SET [Description] = [Description] WHERE [Id] = @id AND [TenantId] = @tenant AND [RowVersion] = @version;",
                """UPDATE "Roles" SET "Description" = "Description" WHERE "Id" = @id AND "TenantId" = @tenant AND xmin = @version;"""),
            Target.Group => (
                "UPDATE [dbo].[Groups] SET [Description] = [Description] WHERE [Id] = @id AND [TenantId] = @tenant AND [RowVersion] = @version;",
                """UPDATE "Groups" SET "Description" = "Description" WHERE "Id" = @id AND "TenantId" = @tenant AND xmin = @version;"""),
            Target.Member => (
                "UPDATE [dbo].[Users] SET [ConcurrencyStamp] = [ConcurrencyStamp] WHERE [Id] = @id AND [TenantId] = @tenant AND [UserType] = @userType AND [IsActive] = 1 AND [RowVersion] = @version;",
                """UPDATE "Users" SET "ConcurrencyStamp" = "ConcurrencyStamp" WHERE "Id" = @id AND "TenantId" = @tenant AND "UserType" = @userType AND "IsActive" = TRUE AND xmin = @version;"""),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        await using var command = Command(db, sqlServer, postgreSql);
        ProviderDbCommand.AddParameter(command, "@id", DbType.Guid, id);
        ProviderDbCommand.AddParameter(command, "@tenant", DbType.Guid, tenant);
        if (target == Target.Member)
            ProviderDbCommand.AddParameter(command, "@userType", DbType.Int32, (int)UserType.Tenant);
        if (postgres)
            command.Parameters.Add(new NpgsqlParameter("@version", NpgsqlDbType.Xid) { Value = (uint)numeric });
        else
            ProviderDbCommand.AddParameter(command, "@version", DbType.Binary, expected, 8);
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct);
    }

    public static async Task RecordRoleChangeAsync(IdentityDbContext db,
        Guid tenantId, Guid actorUserId, Guid roleId, string action, string? previousName, string currentName, bool? previousActive, bool currentActive, CancellationToken ct)
    {
        await using var command = Command(db,
            """
            INSERT INTO [dbo].[TenantRoleChangeAuditEntries] ([Id], [TenantId], [ActorUserId], [RoleId], [Action], [PreviousName], [CurrentName], [PreviousActive], [CurrentActive])
            VALUES (@id, @tenantId, @actorUserId, @roleId, @action, @previousName, @currentName, @previousActive, @currentActive);
            """,
            """
            INSERT INTO "TenantRoleChangeAuditEntries" ("Id", "TenantId", "ActorUserId", "RoleId", "Action", "PreviousName", "CurrentName", "PreviousActive", "CurrentActive")
            VALUES (@id, @tenantId, @actorUserId, @roleId, @action, @previousName, @currentName, @previousActive, @currentActive);
            """);
        ProviderDbCommand.AddParameter(command, "@id", DbType.Guid, Guid.NewGuid());
        ProviderDbCommand.AddParameter(command, "@tenantId", DbType.Guid, tenantId);
        ProviderDbCommand.AddParameter(command, "@actorUserId", DbType.Guid, actorUserId);
        ProviderDbCommand.AddParameter(command, "@roleId", DbType.Guid, roleId);
        ProviderDbCommand.AddParameter(command, "@action", DbType.String, action, 20);
        ProviderDbCommand.AddParameter(command, "@previousName", DbType.String, (object?)previousName ?? DBNull.Value, 100);
        ProviderDbCommand.AddParameter(command, "@currentName", DbType.String, currentName, 100);
        ProviderDbCommand.AddParameter(command, "@previousActive", DbType.Boolean, (object?)previousActive ?? DBNull.Value);
        ProviderDbCommand.AddParameter(command, "@currentActive", DbType.Boolean, currentActive);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct) != 1)
            throw new InvalidOperationException("Tenant security audit insert failed.");
    }

    public static async Task RecordGroupChangeAsync(IdentityDbContext db,
        Guid tenantId, Guid actorUserId, Guid groupId, string action, string? previousName, string currentName, bool? previousActive, bool currentActive, CancellationToken ct)
    {
        await using var command = Command(db,
            """
            INSERT INTO [dbo].[TenantGroupChangeAuditEntries] ([Id], [TenantId], [ActorUserId], [GroupId], [Action], [PreviousName], [CurrentName], [PreviousActive], [CurrentActive])
            VALUES (@id, @tenantId, @actorUserId, @groupId, @action, @previousName, @currentName, @previousActive, @currentActive);
            """,
            """
            INSERT INTO "TenantGroupChangeAuditEntries" ("Id", "TenantId", "ActorUserId", "GroupId", "Action", "PreviousName", "CurrentName", "PreviousActive", "CurrentActive")
            VALUES (@id, @tenantId, @actorUserId, @groupId, @action, @previousName, @currentName, @previousActive, @currentActive);
            """);
        ProviderDbCommand.AddParameter(command, "@id", DbType.Guid, Guid.NewGuid());
        ProviderDbCommand.AddParameter(command, "@tenantId", DbType.Guid, tenantId);
        ProviderDbCommand.AddParameter(command, "@actorUserId", DbType.Guid, actorUserId);
        ProviderDbCommand.AddParameter(command, "@groupId", DbType.Guid, groupId);
        ProviderDbCommand.AddParameter(command, "@action", DbType.String, action, 20);
        ProviderDbCommand.AddParameter(command, "@previousName", DbType.String, (object?)previousName ?? DBNull.Value, 100);
        ProviderDbCommand.AddParameter(command, "@currentName", DbType.String, currentName, 100);
        ProviderDbCommand.AddParameter(command, "@previousActive", DbType.Boolean, (object?)previousActive ?? DBNull.Value);
        ProviderDbCommand.AddParameter(command, "@currentActive", DbType.Boolean, currentActive);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct) != 1)
            throw new InvalidOperationException("Tenant security audit insert failed.");
    }

    public static async Task RecordRoleGrantAsync(IdentityDbContext db,
        Guid tenantId, Guid actorUserId, Guid roleId, Guid permissionId, string permissionCode, string action, CancellationToken ct)
    {
        await using var command = Command(db,
            """
            INSERT INTO [dbo].[TenantRoleGrantAuditEntries] ([Id], [TenantId], [ActorUserId], [RoleId], [PermissionId], [PermissionCode], [Action])
            VALUES (@id, @tenantId, @actorUserId, @roleId, @permissionId, @permissionCode, @action);
            """,
            """
            INSERT INTO "TenantRoleGrantAuditEntries" ("Id", "TenantId", "ActorUserId", "RoleId", "PermissionId", "PermissionCode", "Action")
            VALUES (@id, @tenantId, @actorUserId, @roleId, @permissionId, @permissionCode, @action);
            """);
        ProviderDbCommand.AddParameter(command, "@id", DbType.Guid, Guid.NewGuid());
        ProviderDbCommand.AddParameter(command, "@tenantId", DbType.Guid, tenantId);
        ProviderDbCommand.AddParameter(command, "@actorUserId", DbType.Guid, actorUserId);
        ProviderDbCommand.AddParameter(command, "@roleId", DbType.Guid, roleId);
        ProviderDbCommand.AddParameter(command, "@permissionId", DbType.Guid, permissionId);
        ProviderDbCommand.AddParameter(command, "@permissionCode", DbType.String, permissionCode, 100);
        ProviderDbCommand.AddParameter(command, "@action", DbType.String, action, 20);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct) != 1)
            throw new InvalidOperationException("Tenant security audit insert failed.");
    }

    public static async Task RecordGroupMemberAsync(IdentityDbContext db,
        Guid tenantId, Guid actorUserId, Guid groupId, Guid targetUserId, string action, CancellationToken ct)
    {
        await using var command = Command(db,
            """
            INSERT INTO [dbo].[TenantGroupMembershipAuditEntries] ([Id], [TenantId], [ActorUserId], [GroupId], [TargetUserId], [Action])
            VALUES (@id, @tenantId, @actorUserId, @groupId, @targetUserId, @action);
            """,
            """
            INSERT INTO "TenantGroupMembershipAuditEntries" ("Id", "TenantId", "ActorUserId", "GroupId", "TargetUserId", "Action")
            VALUES (@id, @tenantId, @actorUserId, @groupId, @targetUserId, @action);
            """);
        ProviderDbCommand.AddParameter(command, "@id", DbType.Guid, Guid.NewGuid());
        ProviderDbCommand.AddParameter(command, "@tenantId", DbType.Guid, tenantId);
        ProviderDbCommand.AddParameter(command, "@actorUserId", DbType.Guid, actorUserId);
        ProviderDbCommand.AddParameter(command, "@groupId", DbType.Guid, groupId);
        ProviderDbCommand.AddParameter(command, "@targetUserId", DbType.Guid, targetUserId);
        ProviderDbCommand.AddParameter(command, "@action", DbType.String, action, 20);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct) != 1)
            throw new InvalidOperationException("Tenant security audit insert failed.");
    }

    public static async Task RecordGroupRoleAsync(IdentityDbContext db,
        Guid tenantId, Guid actorUserId, Guid groupId, Guid roleId, string roleName, string action, CancellationToken ct)
    {
        await using var command = Command(db,
            """
            INSERT INTO [dbo].[TenantGroupRoleAuditEntries] ([Id], [TenantId], [ActorUserId], [GroupId], [RoleId], [RoleName], [Action])
            VALUES (@id, @tenantId, @actorUserId, @groupId, @roleId, @roleName, @action);
            """,
            """
            INSERT INTO "TenantGroupRoleAuditEntries" ("Id", "TenantId", "ActorUserId", "GroupId", "RoleId", "RoleName", "Action")
            VALUES (@id, @tenantId, @actorUserId, @groupId, @roleId, @roleName, @action);
            """);
        ProviderDbCommand.AddParameter(command, "@id", DbType.Guid, Guid.NewGuid());
        ProviderDbCommand.AddParameter(command, "@tenantId", DbType.Guid, tenantId);
        ProviderDbCommand.AddParameter(command, "@actorUserId", DbType.Guid, actorUserId);
        ProviderDbCommand.AddParameter(command, "@groupId", DbType.Guid, groupId);
        ProviderDbCommand.AddParameter(command, "@roleId", DbType.Guid, roleId);
        ProviderDbCommand.AddParameter(command, "@roleName", DbType.String, roleName, 100);
        ProviderDbCommand.AddParameter(command, "@action", DbType.String, action, 20);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct) != 1)
            throw new InvalidOperationException("Tenant security audit insert failed.");
    }

    public static async Task RecordMemberRoleAsync(IdentityDbContext db,
        Guid tenantId, Guid actorUserId, Guid targetUserId, Guid roleId, string roleName, string action, CancellationToken ct)
    {
        await using var command = Command(db,
            """
            INSERT INTO [dbo].[TenantMemberRoleAuditEntries] ([Id], [TenantId], [ActorUserId], [TargetUserId], [RoleId], [RoleName], [Action])
            VALUES (@id, @tenantId, @actorUserId, @targetUserId, @roleId, @roleName, @action);
            """,
            """
            INSERT INTO "TenantMemberRoleAuditEntries" ("Id", "TenantId", "ActorUserId", "TargetUserId", "RoleId", "RoleName", "Action")
            VALUES (@id, @tenantId, @actorUserId, @targetUserId, @roleId, @roleName, @action);
            """);
        ProviderDbCommand.AddParameter(command, "@id", DbType.Guid, Guid.NewGuid());
        ProviderDbCommand.AddParameter(command, "@tenantId", DbType.Guid, tenantId);
        ProviderDbCommand.AddParameter(command, "@actorUserId", DbType.Guid, actorUserId);
        ProviderDbCommand.AddParameter(command, "@targetUserId", DbType.Guid, targetUserId);
        ProviderDbCommand.AddParameter(command, "@roleId", DbType.Guid, roleId);
        ProviderDbCommand.AddParameter(command, "@roleName", DbType.String, roleName, 100);
        ProviderDbCommand.AddParameter(command, "@action", DbType.String, action, 20);
        if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct) != 1)
            throw new InvalidOperationException("Tenant security audit insert failed.");
    }
}
