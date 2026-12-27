using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.System.Identity.Migrations.PostgreSql.Migrations;

/// <summary>PostgreSQL counterparts of the historical SQL-owned Identity audit ledgers and uniqueness guards.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261226212506_IdentityAuditLedgers")]
public sealed class IdentityAuditLedgers : Migration
{
    private static readonly string[] Ledgers =
    [
        "PlatformGrantAuditEntries",
        "PlatformAccessDenialAuditEntries",
        "TenantRoleGrantAuditEntries",
        "TenantRoleChangeAuditEntries",
        "TenantMemberRoleAuditEntries",
        "TenantMemberLifecycleAuditEntries",
        "TenantGroupChangeAuditEntries",
        "TenantGroupMembershipAuditEntries",
        "TenantGroupRoleAuditEntries",
        "SystemAccountLifecycleAuditEntries"
    ];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PlatformGrantAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                RelatedId = table.Column<Guid>(type: "uuid", nullable: false),
                Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                PreviousGrant = table.Column<bool>(type: "boolean", nullable: true),
                CurrentGrant = table.Column<bool>(type: "boolean", nullable: true),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            },
            constraints: table => table.PrimaryKey("PK_PlatformGrantAuditEntries", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "IX_PlatformGrantAuditEntries_Target",
            table: "PlatformGrantAuditEntries",
            columns: new[] { "TenantId", "Kind", "TargetId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "PlatformAccessDenialAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                HttpMethod = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                RouteTemplate = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            }, constraints: table =>
                table.PrimaryKey("PK_PlatformAccessDenialAuditEntries", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "IX_PlatformAccessDenialAuditEntries_ActorTime",
            table: "PlatformAccessDenialAuditEntries",
            columns: new[] { "TenantId", "ActorUserId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "TenantRoleGrantAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                PermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                PermissionCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Action = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            },
            constraints: table => table.PrimaryKey("PK_TenantRoleGrantAuditEntries", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "IX_TenantRoleGrantAuditEntries_ScopeRoleAt",
            table: "TenantRoleGrantAuditEntries",
            columns: new[] { "TenantId", "RoleId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "TenantRoleChangeAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                PreviousName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                CurrentName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                PreviousActive = table.Column<bool>(type: "boolean", nullable: true),
                CurrentActive = table.Column<bool>(type: "boolean", nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            },
            constraints: table => table.PrimaryKey("PK_TenantRoleChangeAuditEntries", x => x.Id));
        migrationBuilder.CreateIndex(
            name: "IX_TenantRoleChangeAuditEntries_ScopeRoleAt",
            table: "TenantRoleChangeAuditEntries",
            columns: new[] { "TenantId", "RoleId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "TenantMemberRoleAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Action = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            },
            constraints: table => table.PrimaryKey("PK_TenantMemberRoleAuditEntries", x => x.Id));
        migrationBuilder.CreateIndex(
            name: "IX_TenantMemberRoleAuditEntries_TenantTargetAt",
            table: "TenantMemberRoleAuditEntries",
            columns: new[] { "TenantId", "TargetUserId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "TenantMemberLifecycleAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Action = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            },
            constraints: table => table.PrimaryKey("PK_TenantMemberLifecycleAuditEntries", x => x.Id));
        migrationBuilder.CreateIndex(
            name: "IX_TenantMemberLifecycleAuditEntries_TenantMemberAt",
            table: "TenantMemberLifecycleAuditEntries",
            columns: new[] { "TenantId", "TargetUserId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "TenantGroupChangeAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                PreviousName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                CurrentName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                PreviousActive = table.Column<bool>(type: "boolean", nullable: true),
                CurrentActive = table.Column<bool>(type: "boolean", nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            },
            constraints: table => table.PrimaryKey("PK_TenantGroupChangeAuditEntries", x => x.Id));
        migrationBuilder.CreateIndex(
            name: "IX_TenantGroupChangeAuditEntries_TenantGroupAt",
            table: "TenantGroupChangeAuditEntries",
            columns: new[] { "TenantId", "GroupId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "TenantGroupMembershipAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            },
            constraints: table => table.PrimaryKey("PK_TenantGroupMembershipAuditEntries", x => x.Id));
        migrationBuilder.CreateIndex(
            name: "IX_TenantGroupMembershipAuditEntries_TenantGroupAt",
            table: "TenantGroupMembershipAuditEntries",
            columns: new[] { "TenantId", "GroupId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "TenantGroupRoleAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false,
                    defaultValueSql: "clock_timestamp()")
            },
            constraints: table => table.PrimaryKey("PK_TenantGroupRoleAuditEntries", x => x.Id));
        migrationBuilder.CreateIndex(
            name: "IX_TenantGroupRoleAuditEntries_TenantGroupAt",
            table: "TenantGroupRoleAuditEntries",
            columns: new[] { "TenantId", "GroupId", "OccurredAtUtc" });

        migrationBuilder.CreateTable(
            name: "SystemAccountLifecycleAuditEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Action = table.Column<string>(type: "character varying(40)", maxLength: 40,
                    nullable: false),
                OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone",
                    nullable: false, defaultValueSql: "clock_timestamp()")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SystemAccountLifecycleAuditEntries", x => x.Id);
                table.CheckConstraint("CK_SystemAccountLifecycleAuditEntries_Action",
                    "\"Action\" IN ('create_inactive','temp_issued','temp_verified','temp_activated','profile_updated','suspended','reactivated','locked','unlocked')");
                table.CheckConstraint("CK_SystemAccountLifecycleAuditEntries_Actor",
                    "\"ActorUserId\" <> '00000000-0000-0000-0000-000000000000'");
                table.CheckConstraint("CK_SystemAccountLifecycleAuditEntries_Target",
                    "\"TargetUserId\" <> '00000000-0000-0000-0000-000000000000'");
            });
        migrationBuilder.CreateIndex("IX_SystemAccountLifecycleAuditEntries_Target",
            "SystemAccountLifecycleAuditEntries",
            new[] { "TargetUserId", "OccurredAtUtc" });
        migrationBuilder.AddColumn<string>(
            name: "ChangedFields", table: "SystemAccountLifecycleAuditEntries",
            type: "character varying(128)", maxLength: 128, nullable: true);
        migrationBuilder.AddColumn<bool>(
            name: "PreviousIsActive", table: "SystemAccountLifecycleAuditEntries",
            type: "boolean", nullable: true);
        migrationBuilder.AddColumn<bool>(
            name: "CurrentIsActive", table: "SystemAccountLifecycleAuditEntries",
            type: "boolean", nullable: true);
        migrationBuilder.AddColumn<bool>(
            name: "PreviousIsLockedOut", table: "SystemAccountLifecycleAuditEntries",
            type: "boolean", nullable: true);
        migrationBuilder.AddColumn<bool>(
            name: "CurrentIsLockedOut", table: "SystemAccountLifecycleAuditEntries",
            type: "boolean", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "PreviousVersion", table: "SystemAccountLifecycleAuditEntries",
            type: "character varying(128)", maxLength: 128, nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "CurrentVersion", table: "SystemAccountLifecycleAuditEntries",
            type: "character varying(128)", maxLength: 128, nullable: true);

        migrationBuilder.Sql("""
            CREATE FUNCTION eramesh_identity_reject_audit_mutation()
            RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Identity audit history is append-only.' USING ERRCODE = 'P0001';
            END;
            $$;
            """);
        foreach (var table in Ledgers)
            migrationBuilder.Sql($"""
                CREATE TRIGGER "TR_IdentityAudit_AppendOnly"
                AFTER UPDATE OR DELETE ON "{table}"
                FOR EACH STATEMENT EXECUTE FUNCTION eramesh_identity_reject_audit_mutation();
                """);

        migrationBuilder.Sql("""
            ALTER TABLE "Permissions" ADD COLUMN "NormalizedCode" varchar(100)
                GENERATED ALWAYS AS (upper(btrim("Code"))) STORED;
            ALTER TABLE "Permissions" ADD CONSTRAINT "CK_Permissions_Code_Length"
                CHECK (char_length(btrim("Code")) BETWEEN 1 AND 100);
            CREATE UNIQUE INDEX "UX_Permissions_NormalizedCode" ON "Permissions" ("NormalizedCode");
            CREATE UNIQUE INDEX "UX_Users_System_NormalizedEmail" ON "Users" ("NormalizedEmail")
                WHERE "TenantId" IS NULL AND "NormalizedEmail" IS NOT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Never silently destroy security history when rolling back.
        foreach (var table in Ledgers)
            migrationBuilder.Sql($"""
                LOCK TABLE "{table}" IN ACCESS EXCLUSIVE MODE;
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "{table}") THEN
                        RAISE EXCEPTION 'Identity audit retention must be reviewed before rollback.';
                    END IF;
                END $$;
                """);
        foreach (var table in Ledgers)
            migrationBuilder.DropTable(table);
        migrationBuilder.Sql("""
            DROP FUNCTION eramesh_identity_reject_audit_mutation();
            DROP INDEX "UX_Users_System_NormalizedEmail";
            DROP INDEX "UX_Permissions_NormalizedCode";
            ALTER TABLE "Permissions" DROP CONSTRAINT "CK_Permissions_Code_Length";
            ALTER TABLE "Permissions" DROP COLUMN "NormalizedCode";
            """);
    }
}
