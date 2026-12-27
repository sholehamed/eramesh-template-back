using System.Data;
using System.Data.Common;
using Infrastructure.Shared.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Npgsql;

namespace Modules.System.Identity.Infrastructure.Persistence;

/// <summary>Fixed, tenant-scoped SQL for the SQL-owned Identity audit ledgers.</summary>
internal static class IdentityAuditSql
{
    internal enum Query { MemberTimeline, GroupTimeline, GroupIntegrity, RoleTimeline }

    public static bool Supports(IdentityDbContext db) =>
        db.Database.IsSqlServer() || db.Database.IsNpgsql();

    public static DbCommand ReadCommand(IdentityDbContext db, Query query, Guid tenantId,
        Guid? subjectId, int skip = 0, int take = 0)
    {
        if (!Supports(db)) throw new NotSupportedException("Unsupported Identity audit provider.");
        var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = db.Database.IsNpgsql() ? PostgreSql(query) : SqlServer(query);
        ProviderDbCommand.AddParameter(cmd, "@tenantId", DbType.Guid, tenantId);
        ProviderDbCommand.AddParameter(cmd, query switch { Query.MemberTimeline => "@memberId", Query.RoleTimeline => "@roleId", _ => "@groupId" },
            DbType.Guid, (object?)subjectId ?? DBNull.Value);
        if (query != Query.GroupIntegrity)
        {
            ProviderDbCommand.AddParameter(cmd, "@skip", DbType.Int32, skip);
            ProviderDbCommand.AddParameter(cmd, "@take", DbType.Int32, take);
        }
        return cmd;
    }

    // Independent denial persistence must not enlist even in an ambient
    // TransactionScope, not only an EF local transaction.
    public static DbConnection CreateIndependentConnection(IDbConnection factory) => factory switch
    {
        SqlConnection => new SqlConnection(new SqlConnectionStringBuilder(factory.ConnectionString)
            { Enlist = false }.ConnectionString),
        NpgsqlConnection => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(factory.ConnectionString)
            { Enlist = false }.ConnectionString),
        _ => throw new NotSupportedException("Unsupported Identity audit provider.")
    };

    public static DbCommand DenialCommand(DbConnection connection, Guid id, Guid master, Guid? actor,
        string method, string route, string outcome)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = connection switch
        {
            SqlConnection => """
                INSERT INTO [dbo].[PlatformAccessDenialAuditEntries]
                    ([Id], [TenantId], [ActorUserId], [HttpMethod], [RouteTemplate], [Outcome])
                VALUES (@id, @master, @actor, @method, @route, @outcome);
                """,
            NpgsqlConnection => """
                INSERT INTO "PlatformAccessDenialAuditEntries"
                    ("Id", "TenantId", "ActorUserId", "HttpMethod", "RouteTemplate", "Outcome")
                VALUES (@id, @master, @actor, @method, @route, @outcome);
                """,
            _ => throw new NotSupportedException("Unsupported Identity audit provider.")
        };
        ProviderDbCommand.AddParameter(cmd, "@id", DbType.Guid, id);
        ProviderDbCommand.AddParameter(cmd, "@master", DbType.Guid, master);
        ProviderDbCommand.AddParameter(cmd, "@actor", DbType.Guid, (object?)actor ?? DBNull.Value);
        ProviderDbCommand.AddParameter(cmd, "@method", DbType.String, method, 8);
        ProviderDbCommand.AddParameter(cmd, "@route", DbType.String, route, 256);
        ProviderDbCommand.AddParameter(cmd, "@outcome", DbType.String, outcome, 16);
        return cmd;
    }

    public static DbCommand GrantCommand(IdentityDbContext db, Guid id, Guid master, Guid actor,
        string kind, Guid target, Guid related, string action, bool? previous, bool? current)
    {
        if (!Supports(db)) throw new NotSupportedException("Unsupported Identity audit provider.");
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("Grant audit requires the caller transaction.");
        var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = db.Database.IsNpgsql()
            ? """
              INSERT INTO "PlatformGrantAuditEntries"
                  ("Id", "TenantId", "ActorUserId", "Kind", "TargetId", "RelatedId", "Action", "PreviousGrant", "CurrentGrant")
              VALUES (@id, @master, @actor, @kind, @target, @related, @action, @previous, @current);
              """
            : """
              INSERT INTO [dbo].[PlatformGrantAuditEntries]
                  ([Id], [TenantId], [ActorUserId], [Kind], [TargetId], [RelatedId], [Action], [PreviousGrant], [CurrentGrant])
              VALUES (@id, @master, @actor, @kind, @target, @related, @action, @previous, @current);
              """;
        ProviderDbCommand.AddParameter(cmd, "@id", DbType.Guid, id);
        ProviderDbCommand.AddParameter(cmd, "@master", DbType.Guid, master);
        ProviderDbCommand.AddParameter(cmd, "@actor", DbType.Guid, actor);
        ProviderDbCommand.AddParameter(cmd, "@kind", DbType.String, kind, 32);
        ProviderDbCommand.AddParameter(cmd, "@target", DbType.Guid, target);
        ProviderDbCommand.AddParameter(cmd, "@related", DbType.Guid, related);
        ProviderDbCommand.AddParameter(cmd, "@action", DbType.String, action, 16);
        ProviderDbCommand.AddParameter(cmd, "@previous", DbType.Boolean, (object?)previous ?? DBNull.Value);
        ProviderDbCommand.AddParameter(cmd, "@current", DbType.Boolean, (object?)current ?? DBNull.Value);
        return cmd;
    }

    // Only fixed SQL fragments; the term and subject are always typed parameters.
    internal enum PlatformLedger { Grant, Lifecycle, Denial }

    public static DbCommand PlatformGrantReadCommand(IdentityDbContext db, Guid master,
        string term, Guid? subject, bool countOnly, int skip, int take) =>
        PlatformHistoryReadCommand(db, PlatformLedger.Grant, master, term, subject, countOnly, skip, take);

    // Every identifier and expression below comes from the fixed ledger enum.
    // Lifecycle is a dedicated System-only ledger with no TenantId column.
    // Retain historic rows even if the account no longer exists.
    public static DbCommand PlatformHistoryReadCommand(IdentityDbContext db, PlatformLedger ledger,
        Guid master, string term, Guid? subject, bool countOnly, int skip, int take)
    {
        if (!Supports(db)) throw new NotSupportedException("Unsupported Identity audit provider.");
        var pg = db.Database.IsNpgsql();
        string Q(string name) => pg ? $"\"{name}\"" : $"[{name}]";
        string Contains(string name) => pg
            ? $"strpos(lower({Q(name)}), @term) > 0"
            : $"CHARINDEX(@term, LOWER({Q(name)}) COLLATE Latin1_General_100_BIN2) > 0";
        var (table, columns, references, searchable) = ledger switch
        {
            PlatformLedger.Grant => ("PlatformGrantAuditEntries",
                new[] { "Id", "ActorUserId", "Kind", "TargetId", "RelatedId", "Action", "PreviousGrant", "CurrentGrant", "OccurredAtUtc" },
                new[] { "Id", "ActorUserId", "TargetId", "RelatedId" }, new[] { "Kind", "Action" }),
            PlatformLedger.Lifecycle => ("SystemAccountLifecycleAuditEntries",
                new[] { "Id", "ActorUserId", "TargetUserId", "Action", "OccurredAtUtc", "PreviousIsActive", "CurrentIsActive", "PreviousIsLockedOut", "CurrentIsLockedOut" },
                new[] { "Id", "ActorUserId", "TargetUserId" }, new[] { "Action" }),
            PlatformLedger.Denial => ("PlatformAccessDenialAuditEntries",
                new[] { "Id", "ActorUserId", "HttpMethod", "RouteTemplate", "Outcome", "OccurredAtUtc" },
                new[] { "Id", "ActorUserId" }, new[] { "HttpMethod", "RouteTemplate", "Outcome" }),
            _ => throw new ArgumentOutOfRangeException(nameof(ledger))
        };
        var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("Platform audit read requires the caller transaction.");
        var select = countOnly ? (pg ? "COUNT(*)" : "COUNT_BIG(*)") : string.Join(", ", columns.Select(Q));
        var from = pg ? Q(table) : "[dbo]." + Q(table);
        var scope = ledger == PlatformLedger.Lifecycle ? "" : Q("TenantId") + " = @master AND ";
        var ids = string.Join(" OR ", references.Select(x => Q(x) + " = @subject"));
        var terms = string.Join(" OR ", searchable.Select(Contains));
        cmd.CommandText = $"SELECT {select} FROM {from} WHERE {scope}(@term = '' OR (@subject IS NOT NULL AND ({ids})) OR (@subject IS NULL AND ({terms})))";
        if (!countOnly)
            cmd.CommandText += pg
                ? " ORDER BY \"OccurredAtUtc\" DESC, CAST(\"Id\" AS text) COLLATE \"C\" DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY"
                : " ORDER BY [OccurredAtUtc] DESC, LOWER(CONVERT(char(36), [Id])) COLLATE Latin1_General_100_BIN2 DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY";
        if (ledger != PlatformLedger.Lifecycle)
            ProviderDbCommand.AddParameter(cmd, "@master", DbType.Guid, master);
        ProviderDbCommand.AddParameter(cmd, "@term", DbType.String, term, 100);
        ProviderDbCommand.AddParameter(cmd, "@subject", DbType.Guid, (object?)subject ?? DBNull.Value);
        if (!countOnly)
        {
            ProviderDbCommand.AddParameter(cmd, "@skip", DbType.Int32, skip);
            ProviderDbCommand.AddParameter(cmd, "@take", DbType.Int32, take);
        }
        return cmd;
    }

    // Text GUID ordering is a stable cross-provider tie breaker (native SQL
    // Server uniqueidentifier sort order differs from PostgreSQL uuid).
    private static string SqlServer(Query query) => query switch
    {
        Query.MemberTimeline => """
            WITH [events] AS
            (
                SELECT [Id], [ActorUserId], [TargetUserId], [Action],
                    [OccurredAtUtc],
                    CAST(N'member' AS nvarchar(16)) AS [Category],
                    CAST(NULL AS nvarchar(100)) AS [RoleName]
                FROM [dbo].[TenantMemberLifecycleAuditEntries]
                WHERE [TenantId] = @tenantId
                  AND (@memberId IS NULL OR [TargetUserId] = @memberId)
                UNION ALL
                SELECT [Id], [ActorUserId], [TargetUserId], [Action],
                    [OccurredAtUtc],
                    CAST(N'member_role' AS nvarchar(16)) AS [Category],
                    [RoleName]
                FROM [dbo].[TenantMemberRoleAuditEntries]
                WHERE [TenantId] = @tenantId
                  AND (@memberId IS NULL OR [TargetUserId] = @memberId)
            )
            SELECT e.[Id], e.[Category], e.[Action], e.[OccurredAtUtc],
                e.[ActorUserId], actor.[UserName],
                e.[TargetUserId], target.[UserName], e.[RoleName]
            FROM [events] e
            LEFT JOIN [dbo].[Users] actor
              ON actor.[Id] = e.[ActorUserId] AND actor.[TenantId] = @tenantId
            LEFT JOIN [dbo].[Users] target
              ON target.[Id] = e.[TargetUserId] AND target.[TenantId] = @tenantId
            ORDER BY e.[OccurredAtUtc] DESC, CONVERT(char(36), e.[Id]) COLLATE Latin1_General_100_BIN2 DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """,
        Query.RoleTimeline => """
            WITH [events] AS
            (
                SELECT [Id], [ActorUserId], [OccurredAtUtc], [Action],
                    CAST(N'role' AS nvarchar(24)) AS [Category],
                    CAST(NULL AS uniqueidentifier) AS [TargetUserId], CAST(NULL AS uniqueidentifier) AS [GroupId], CAST(NULL AS uniqueidentifier) AS [PermissionId], CAST(NULL AS nvarchar(100)) AS [PermissionCode], CAST(NULL AS nvarchar(100)) AS [RoleName],
                    [PreviousName], [CurrentName], [PreviousActive], [CurrentActive]
                FROM [dbo].[TenantRoleChangeAuditEntries]
                WHERE [TenantId] = @tenantId AND [RoleId] = @roleId
                UNION ALL
                SELECT [Id], [ActorUserId], [OccurredAtUtc], [Action],
                    CAST(N'role_permission' AS nvarchar(24)),
                    CAST(NULL AS uniqueidentifier), CAST(NULL AS uniqueidentifier), [PermissionId], [PermissionCode], CAST(NULL AS nvarchar(100)),
                    CAST(NULL AS nvarchar(100)), CAST(NULL AS nvarchar(100)), CAST(NULL AS bit), CAST(NULL AS bit)
                FROM [dbo].[TenantRoleGrantAuditEntries]
                WHERE [TenantId] = @tenantId AND [RoleId] = @roleId
                UNION ALL
                SELECT [Id], [ActorUserId], [OccurredAtUtc], [Action],
                    CAST(N'member_role' AS nvarchar(24)),
                    [TargetUserId], CAST(NULL AS uniqueidentifier), CAST(NULL AS uniqueidentifier), CAST(NULL AS nvarchar(100)), [RoleName],
                    CAST(NULL AS nvarchar(100)), CAST(NULL AS nvarchar(100)), CAST(NULL AS bit), CAST(NULL AS bit)
                FROM [dbo].[TenantMemberRoleAuditEntries]
                WHERE [TenantId] = @tenantId AND [RoleId] = @roleId
                UNION ALL
                SELECT [Id], [ActorUserId], [OccurredAtUtc], [Action],
                    CAST(N'group_role' AS nvarchar(24)),
                    CAST(NULL AS uniqueidentifier), [GroupId], CAST(NULL AS uniqueidentifier), CAST(NULL AS nvarchar(100)), [RoleName],
                    CAST(NULL AS nvarchar(100)), CAST(NULL AS nvarchar(100)), CAST(NULL AS bit), CAST(NULL AS bit)
                FROM [dbo].[TenantGroupRoleAuditEntries]
                WHERE [TenantId] = @tenantId AND [RoleId] = @roleId
            )
            SELECT e.[Id], e.[Category], e.[Action], e.[OccurredAtUtc],
                e.[ActorUserId], actor.[UserName], e.[TargetUserId], target.[UserName],
                e.[GroupId], grp.[Name], e.[PermissionId], e.[PermissionCode],
                e.[RoleName], e.[PreviousName], e.[CurrentName], e.[PreviousActive], e.[CurrentActive]
            FROM [events] e
            LEFT JOIN [dbo].[Users] actor
              ON actor.[Id] = e.[ActorUserId] AND actor.[TenantId] = @tenantId
            LEFT JOIN [dbo].[Users] target
              ON target.[Id] = e.[TargetUserId] AND target.[TenantId] = @tenantId
            LEFT JOIN [dbo].[Groups] grp
              ON grp.[Id] = e.[GroupId] AND grp.[TenantId] = @tenantId
            ORDER BY e.[OccurredAtUtc] DESC, CONVERT(char(36), e.[Id]) COLLATE Latin1_General_100_BIN2 DESC, e.[Category]
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """,
        Query.GroupTimeline => """
            WITH [events] AS
            (
                SELECT [Id], [ActorUserId], [OccurredAtUtc], [Action],
                    CAST(N'group' AS nvarchar(24)) AS [Category],
                    CAST(NULL AS uniqueidentifier) AS [TargetUserId],
                    CAST(NULL AS uniqueidentifier) AS [RoleId],
                    CAST(NULL AS nvarchar(100)) AS [RoleName],
                    [PreviousName], [CurrentName], [PreviousActive], [CurrentActive]
                FROM [dbo].[TenantGroupChangeAuditEntries]
                WHERE [TenantId] = @tenantId AND [GroupId] = @groupId
                UNION ALL
                SELECT [Id], [ActorUserId], [OccurredAtUtc], [Action],
                    CAST(N'group_member' AS nvarchar(24)) AS [Category],
                    [TargetUserId], CAST(NULL AS uniqueidentifier),
                    CAST(NULL AS nvarchar(100)), CAST(NULL AS nvarchar(100)),
                    CAST(NULL AS nvarchar(100)), CAST(NULL AS bit), CAST(NULL AS bit)
                FROM [dbo].[TenantGroupMembershipAuditEntries]
                WHERE [TenantId] = @tenantId AND [GroupId] = @groupId
                UNION ALL
                SELECT [Id], [ActorUserId], [OccurredAtUtc], [Action],
                    CAST(N'group_role' AS nvarchar(24)) AS [Category],
                    CAST(NULL AS uniqueidentifier), [RoleId], [RoleName],
                    CAST(NULL AS nvarchar(100)), CAST(NULL AS nvarchar(100)),
                    CAST(NULL AS bit), CAST(NULL AS bit)
                FROM [dbo].[TenantGroupRoleAuditEntries]
                WHERE [TenantId] = @tenantId AND [GroupId] = @groupId
            )
            SELECT e.[Id], e.[Category], e.[Action], e.[OccurredAtUtc],
                e.[ActorUserId], actor.[UserName],
                e.[TargetUserId], target.[UserName],
                e.[RoleId], e.[RoleName], e.[PreviousName], e.[CurrentName],
                e.[PreviousActive], e.[CurrentActive]
            FROM [events] e
            LEFT JOIN [dbo].[Users] actor
              ON actor.[Id] = e.[ActorUserId] AND actor.[TenantId] = @tenantId
            LEFT JOIN [dbo].[Users] target
              ON target.[Id] = e.[TargetUserId] AND target.[TenantId] = @tenantId
            ORDER BY e.[OccurredAtUtc] DESC, CONVERT(char(36), e.[Id]) COLLATE Latin1_General_100_BIN2 DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """,
        Query.GroupIntegrity => """
            SELECT
              (SELECT COUNT(*) FROM [dbo].[UserGroups] ug
               WHERE ug.[TenantId] = @tenantId AND ug.[GroupId] = @groupId),
              (SELECT COUNT(*) FROM [dbo].[GroupRoles] gr
               WHERE gr.[TenantId] = @tenantId AND gr.[GroupId] = @groupId),
              (SELECT COUNT(*) FROM [dbo].[UserGroups] ug
               WHERE ug.[TenantId] = @tenantId AND ug.[GroupId] = @groupId
                 AND EXISTS
                   (SELECT 1 FROM [dbo].[UserRoles] ur
                    INNER JOIN [dbo].[Roles] ownerRole
                      ON ownerRole.[Id] = ur.[RoleId] AND ownerRole.[TenantId] = @tenantId
                    WHERE ur.[TenantId] = @tenantId
                      AND ur.[UserId] = ug.[UserId]
                      AND ownerRole.[NormalizedName] = N'OWNER')),
              (SELECT COUNT(*) FROM [dbo].[UserGroups] ug
               LEFT JOIN [dbo].[Users] u
                 ON u.[Id] = ug.[UserId] AND u.[TenantId] = @tenantId
               WHERE ug.[TenantId] = @tenantId AND ug.[GroupId] = @groupId
                 AND (u.[Id] IS NULL OR u.[UserType] <> 2)),
              (SELECT COUNT(*) FROM [dbo].[GroupRoles] gr
               LEFT JOIN [dbo].[Roles] r
                 ON r.[Id] = gr.[RoleId] AND r.[TenantId] = @tenantId
               WHERE gr.[TenantId] = @tenantId AND gr.[GroupId] = @groupId
                 AND (r.[Id] IS NULL OR r.[NormalizedName] = N'OWNER'
                   OR r.[Scope] <> 2)),
              (SELECT COUNT(*) FROM [dbo].[UserGroups] ug
               WHERE ug.[TenantId] = @tenantId AND ug.[GroupId] = @groupId
                 AND NOT EXISTS
                   (SELECT 1 FROM [dbo].[TenantGroupMembershipAuditEntries] audit
                    WHERE audit.[TenantId] = ug.[TenantId]
                      AND audit.[GroupId] = ug.[GroupId]
                      AND audit.[TargetUserId] = ug.[UserId]
                      AND audit.[Action] = N'grant')),
              (SELECT COUNT(*) FROM [dbo].[GroupRoles] gr
               WHERE gr.[TenantId] = @tenantId AND gr.[GroupId] = @groupId
                 AND NOT EXISTS
                   (SELECT 1 FROM [dbo].[TenantGroupRoleAuditEntries] audit
                    WHERE audit.[TenantId] = gr.[TenantId]
                      AND audit.[GroupId] = gr.[GroupId]
                      AND audit.[RoleId] = gr.[RoleId]
                      AND audit.[Action] = N'grant'));
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(query))
    };

    private static string PostgreSql(Query query) => query switch
    {
        Query.MemberTimeline => """
            WITH "events" AS
            (
                SELECT "Id", "ActorUserId", "TargetUserId", "Action",
                    "OccurredAtUtc",
                    CAST('member' AS varchar(16)) AS "Category",
                    CAST(NULL AS varchar(100)) AS "RoleName"
                FROM "TenantMemberLifecycleAuditEntries"
                WHERE "TenantId" = @tenantId
                  AND (@memberId IS NULL OR "TargetUserId" = @memberId)
                UNION ALL
                SELECT "Id", "ActorUserId", "TargetUserId", "Action",
                    "OccurredAtUtc",
                    CAST('member_role' AS varchar(16)) AS "Category",
                    "RoleName"
                FROM "TenantMemberRoleAuditEntries"
                WHERE "TenantId" = @tenantId
                  AND (@memberId IS NULL OR "TargetUserId" = @memberId)
            )
            SELECT e."Id", e."Category", e."Action", e."OccurredAtUtc",
                e."ActorUserId", actor."UserName",
                e."TargetUserId", target."UserName", e."RoleName"
            FROM "events" e
            LEFT JOIN "Users" actor
              ON actor."Id" = e."ActorUserId" AND actor."TenantId" = @tenantId
            LEFT JOIN "Users" target
              ON target."Id" = e."TargetUserId" AND target."TenantId" = @tenantId
            ORDER BY e."OccurredAtUtc" DESC, CAST(e."Id" AS text) COLLATE "C" DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """,
        Query.RoleTimeline => """
            WITH "events" AS
            (
                SELECT "Id", "ActorUserId", "OccurredAtUtc", "Action",
                    CAST('role' AS varchar(24)) AS "Category",
                    CAST(NULL AS uuid) AS "TargetUserId", CAST(NULL AS uuid) AS "GroupId", CAST(NULL AS uuid) AS "PermissionId", CAST(NULL AS varchar(100)) AS "PermissionCode", CAST(NULL AS varchar(100)) AS "RoleName",
                    "PreviousName", "CurrentName", "PreviousActive", "CurrentActive"
                FROM "TenantRoleChangeAuditEntries"
                WHERE "TenantId" = @tenantId AND "RoleId" = @roleId
                UNION ALL
                SELECT "Id", "ActorUserId", "OccurredAtUtc", "Action",
                    CAST('role_permission' AS varchar(24)),
                    CAST(NULL AS uuid), CAST(NULL AS uuid), "PermissionId", "PermissionCode", CAST(NULL AS varchar(100)),
                    CAST(NULL AS varchar(100)), CAST(NULL AS varchar(100)), CAST(NULL AS boolean), CAST(NULL AS boolean)
                FROM "TenantRoleGrantAuditEntries"
                WHERE "TenantId" = @tenantId AND "RoleId" = @roleId
                UNION ALL
                SELECT "Id", "ActorUserId", "OccurredAtUtc", "Action",
                    CAST('member_role' AS varchar(24)),
                    "TargetUserId", CAST(NULL AS uuid), CAST(NULL AS uuid), CAST(NULL AS varchar(100)), "RoleName",
                    CAST(NULL AS varchar(100)), CAST(NULL AS varchar(100)), CAST(NULL AS boolean), CAST(NULL AS boolean)
                FROM "TenantMemberRoleAuditEntries"
                WHERE "TenantId" = @tenantId AND "RoleId" = @roleId
                UNION ALL
                SELECT "Id", "ActorUserId", "OccurredAtUtc", "Action",
                    CAST('group_role' AS varchar(24)),
                    CAST(NULL AS uuid), "GroupId", CAST(NULL AS uuid), CAST(NULL AS varchar(100)), "RoleName",
                    CAST(NULL AS varchar(100)), CAST(NULL AS varchar(100)), CAST(NULL AS boolean), CAST(NULL AS boolean)
                FROM "TenantGroupRoleAuditEntries"
                WHERE "TenantId" = @tenantId AND "RoleId" = @roleId
            )
            SELECT e."Id", e."Category", e."Action", e."OccurredAtUtc",
                e."ActorUserId", actor."UserName", e."TargetUserId", target."UserName",
                e."GroupId", grp."Name", e."PermissionId", e."PermissionCode",
                e."RoleName", e."PreviousName", e."CurrentName", e."PreviousActive", e."CurrentActive"
            FROM "events" e
            LEFT JOIN "Users" actor
              ON actor."Id" = e."ActorUserId" AND actor."TenantId" = @tenantId
            LEFT JOIN "Users" target
              ON target."Id" = e."TargetUserId" AND target."TenantId" = @tenantId
            LEFT JOIN "Groups" grp
              ON grp."Id" = e."GroupId" AND grp."TenantId" = @tenantId
            ORDER BY e."OccurredAtUtc" DESC, CAST(e."Id" AS text) COLLATE "C" DESC, e."Category"
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """,
        Query.GroupTimeline => """
            WITH "events" AS
            (
                SELECT "Id", "ActorUserId", "OccurredAtUtc", "Action",
                    CAST('group' AS varchar(24)) AS "Category",
                    CAST(NULL AS uuid) AS "TargetUserId",
                    CAST(NULL AS uuid) AS "RoleId",
                    CAST(NULL AS varchar(100)) AS "RoleName",
                    "PreviousName", "CurrentName", "PreviousActive", "CurrentActive"
                FROM "TenantGroupChangeAuditEntries"
                WHERE "TenantId" = @tenantId AND "GroupId" = @groupId
                UNION ALL
                SELECT "Id", "ActorUserId", "OccurredAtUtc", "Action",
                    CAST('group_member' AS varchar(24)) AS "Category",
                    "TargetUserId", CAST(NULL AS uuid),
                    CAST(NULL AS varchar(100)), CAST(NULL AS varchar(100)),
                    CAST(NULL AS varchar(100)), CAST(NULL AS boolean), CAST(NULL AS boolean)
                FROM "TenantGroupMembershipAuditEntries"
                WHERE "TenantId" = @tenantId AND "GroupId" = @groupId
                UNION ALL
                SELECT "Id", "ActorUserId", "OccurredAtUtc", "Action",
                    CAST('group_role' AS varchar(24)) AS "Category",
                    CAST(NULL AS uuid), "RoleId", "RoleName",
                    CAST(NULL AS varchar(100)), CAST(NULL AS varchar(100)),
                    CAST(NULL AS boolean), CAST(NULL AS boolean)
                FROM "TenantGroupRoleAuditEntries"
                WHERE "TenantId" = @tenantId AND "GroupId" = @groupId
            )
            SELECT e."Id", e."Category", e."Action", e."OccurredAtUtc",
                e."ActorUserId", actor."UserName",
                e."TargetUserId", target."UserName",
                e."RoleId", e."RoleName", e."PreviousName", e."CurrentName",
                e."PreviousActive", e."CurrentActive"
            FROM "events" e
            LEFT JOIN "Users" actor
              ON actor."Id" = e."ActorUserId" AND actor."TenantId" = @tenantId
            LEFT JOIN "Users" target
              ON target."Id" = e."TargetUserId" AND target."TenantId" = @tenantId
            ORDER BY e."OccurredAtUtc" DESC, CAST(e."Id" AS text) COLLATE "C" DESC
            OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """,
        Query.GroupIntegrity => """
            SELECT
              (SELECT CAST(COUNT(*) AS integer) FROM "UserGroups" ug
               WHERE ug."TenantId" = @tenantId AND ug."GroupId" = @groupId),
              (SELECT CAST(COUNT(*) AS integer) FROM "GroupRoles" gr
               WHERE gr."TenantId" = @tenantId AND gr."GroupId" = @groupId),
              (SELECT CAST(COUNT(*) AS integer) FROM "UserGroups" ug
               WHERE ug."TenantId" = @tenantId AND ug."GroupId" = @groupId
                 AND EXISTS
                   (SELECT 1 FROM "UserRoles" ur
                    INNER JOIN "Roles" ownerRole
                      ON ownerRole."Id" = ur."RoleId" AND ownerRole."TenantId" = @tenantId
                    WHERE ur."TenantId" = @tenantId
                      AND ur."UserId" = ug."UserId"
                      AND ownerRole."NormalizedName" = 'OWNER')),
              (SELECT CAST(COUNT(*) AS integer) FROM "UserGroups" ug
               LEFT JOIN "Users" u
                 ON u."Id" = ug."UserId" AND u."TenantId" = @tenantId
               WHERE ug."TenantId" = @tenantId AND ug."GroupId" = @groupId
                 AND (u."Id" IS NULL OR u."UserType" <> 2)),
              (SELECT CAST(COUNT(*) AS integer) FROM "GroupRoles" gr
               LEFT JOIN "Roles" r
                 ON r."Id" = gr."RoleId" AND r."TenantId" = @tenantId
               WHERE gr."TenantId" = @tenantId AND gr."GroupId" = @groupId
                 AND (r."Id" IS NULL OR r."NormalizedName" = 'OWNER'
                   OR r."Scope" <> 2)),
              (SELECT CAST(COUNT(*) AS integer) FROM "UserGroups" ug
               WHERE ug."TenantId" = @tenantId AND ug."GroupId" = @groupId
                 AND NOT EXISTS
                   (SELECT 1 FROM "TenantGroupMembershipAuditEntries" audit
                    WHERE audit."TenantId" = ug."TenantId"
                      AND audit."GroupId" = ug."GroupId"
                      AND audit."TargetUserId" = ug."UserId"
                      AND audit."Action" = 'grant')),
              (SELECT CAST(COUNT(*) AS integer) FROM "GroupRoles" gr
               WHERE gr."TenantId" = @tenantId AND gr."GroupId" = @groupId
                 AND NOT EXISTS
                   (SELECT 1 FROM "TenantGroupRoleAuditEntries" audit
                    WHERE audit."TenantId" = gr."TenantId"
                      AND audit."GroupId" = gr."GroupId"
                      AND audit."RoleId" = gr."RoleId"
                      AND audit."Action" = 'grant'));
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(query))
    };
}
