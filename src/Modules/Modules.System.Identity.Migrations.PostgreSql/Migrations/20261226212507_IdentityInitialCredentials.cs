using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.System.Identity.Migrations.PostgreSql.Migrations;

/// <summary>SQL-owned invitation and initial credential state, matching historical SQL Server schema.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261226212507_IdentityInitialCredentials")]
public sealed class IdentityInitialCredentials : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "TenantMemberInvitations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
                IssuedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<byte[]>(type: "bytea", maxLength: 32, nullable: false),
                RecipientEmailHash = table.Column<byte[]>(type: "bytea", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                SubmittedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                UsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TenantMemberInvitations", x => x.Id);
                table.CheckConstraint("CK_TenantMemberInvitations_Expiry",
                    "\"ExpiresAtUtc\" > \"CreatedAtUtc\"");
            });
        migrationBuilder.CreateIndex(
            name: "UX_TenantMemberInvitations_TokenHash",
            table: "TenantMemberInvitations", column: "TokenHash", unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_TenantMemberInvitations_TenantUserCreated",
            table: "TenantMemberInvitations",
            columns: new[] { "TenantId", "TargetUserId", "CreatedAtUtc" });

        migrationBuilder.CreateTable("TenantMemberTemporaryCredentials", columns: table => new
        {
            Id = table.Column<Guid>(type: "uuid", nullable: false),
            TenantId = table.Column<Guid>(type: "uuid", nullable: false),
            TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
            IssuedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
            PasswordHash = table.Column<string>(type: "text", nullable: false),
            CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
            ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
            UsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
            RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
            FailedAttempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
        }, constraints: table =>
        {
            table.PrimaryKey("PK_TenantMemberTemporaryCredentials", x => x.Id);
            table.CheckConstraint("CK_TenantMemberTemporaryCredentials_Expiry", "\"ExpiresAtUtc\" > \"CreatedAtUtc\"");
            table.CheckConstraint("CK_TenantMemberTemporaryCredentials_Attempts", "\"FailedAttempts\" >= 0");
        });
        migrationBuilder.CreateIndex("IX_TenantMemberTemporaryCredentials_TenantTarget",
            "TenantMemberTemporaryCredentials", new[] { "TenantId", "TargetUserId", "CreatedAtUtc" });

        migrationBuilder.CreateTable("TenantMemberFirstLoginChallenges", columns: table => new
        {
            Id = table.Column<Guid>(type: "uuid", nullable: false),
            TenantId = table.Column<Guid>(type: "uuid", nullable: false),
            TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
            TemporaryCredentialId = table.Column<Guid>(type: "uuid", nullable: false),
            TokenHash = table.Column<byte[]>(type: "bytea", maxLength: 32, nullable: false),
            CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
            ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
            UsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
            RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
        }, constraints: table =>
        {
            table.PrimaryKey("PK_TenantMemberFirstLoginChallenges", x => x.Id);
            table.CheckConstraint("CK_TenantMemberFirstLoginChallenges_Expiry", "\"ExpiresAtUtc\" > \"CreatedAtUtc\"");
            table.ForeignKey("FK_TenantMemberFirstLoginChallenges_TempCredential",
                x => x.TemporaryCredentialId, "TenantMemberTemporaryCredentials", "Id",
                onDelete: ReferentialAction.Restrict);
        });
        migrationBuilder.CreateIndex("UX_TenantMemberFirstLoginChallenges_TokenHash",
            "TenantMemberFirstLoginChallenges", "TokenHash", unique: true);
        migrationBuilder.CreateIndex("IX_TenantMemberFirstLoginChallenges_TenantTarget",
            "TenantMemberFirstLoginChallenges", new[] { "TenantId", "TargetUserId", "CreatedAtUtc" });

        migrationBuilder.CreateTable(
            name: "SystemAccountTemporaryCredentials",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
                IssuedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                PasswordHash = table.Column<string>(type: "text", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                FailedAttempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SystemAccountTemporaryCredentials", x => x.Id);
                table.CheckConstraint("CK_SystemAccountTemporaryCredentials_Expiry",
                    "\"ExpiresAtUtc\" > \"CreatedAtUtc\"");
                table.CheckConstraint("CK_SystemAccountTemporaryCredentials_Attempts",
                    "\"FailedAttempts\" >= 0");
            });
        migrationBuilder.CreateIndex(
            name: "IX_SystemAccountTemporaryCredentials_Target",
            table: "SystemAccountTemporaryCredentials",
            columns: new[] { "TargetUserId", "CreatedAtUtc" });

        migrationBuilder.CreateTable(
            name: "SystemAccountFirstLoginChallenges",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
                TemporaryCredentialId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<byte[]>(type: "bytea", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SystemAccountFirstLoginChallenges", x => x.Id);
                table.CheckConstraint("CK_SystemAccountFirstLoginChallenges_Expiry",
                    "\"ExpiresAtUtc\" > \"CreatedAtUtc\"");
                table.ForeignKey("FK_SystemAccountFirstLoginChallenges_Temp",
                    x => x.TemporaryCredentialId, "SystemAccountTemporaryCredentials", "Id",
                    onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(
            name: "UX_SystemAccountFirstLoginChallenges_TokenHash",
            table: "SystemAccountFirstLoginChallenges",
            column: "TokenHash", unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_SystemAccountFirstLoginChallenges_Target",
            table: "SystemAccountFirstLoginChallenges",
            columns: new[] { "TargetUserId", "CreatedAtUtc" });

        // PostgreSQL bytea has no length modifier. Preserve the SQL Server
        // varbinary(32) storage bound rather than silently accepting larger hashes.
        migrationBuilder.AddCheckConstraint("CK_TenantMemberInvitations_TokenHash_Length",
            "TenantMemberInvitations", "octet_length(\"TokenHash\") <= 32");
        migrationBuilder.AddCheckConstraint("CK_TenantMemberInvitations_RecipientEmailHash_Length",
            "TenantMemberInvitations", "octet_length(\"RecipientEmailHash\") <= 32");
        migrationBuilder.AddCheckConstraint("CK_TenantMemberFirstLoginChallenges_TokenHash_Length",
            "TenantMemberFirstLoginChallenges", "octet_length(\"TokenHash\") <= 32");
        migrationBuilder.AddCheckConstraint("CK_SystemAccountFirstLoginChallenges_TokenHash_Length",
            "SystemAccountFirstLoginChallenges", "octet_length(\"TokenHash\") <= 32");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Do not discard live/revoked challenge or credential evidence as a
        // side-effect of a downgrade. System lifecycle ledger remains intact.
        // Lock in dependency order before checking rows.
        foreach (var table in new[]
        {
            "SystemAccountFirstLoginChallenges",
            "SystemAccountTemporaryCredentials",
            "TenantMemberFirstLoginChallenges",
            "TenantMemberTemporaryCredentials",
            "TenantMemberInvitations"
        })
        {
            migrationBuilder.Sql($"""
                LOCK TABLE "{table}" IN ACCESS EXCLUSIVE MODE;
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "{table}") THEN
                        RAISE EXCEPTION 'Initial credential retention must be reviewed before rollback.';
                    END IF;
                END $$;
                """);
        }

        // Match the historical System first-login rollback retention guard.
        migrationBuilder.Sql("""
            DO $$ BEGIN
                IF EXISTS (SELECT 1 FROM "SystemAccountLifecycleAuditEntries"
                    WHERE "Action" IN ('temp_issued','temp_verified','temp_activated')) THEN
                    RAISE EXCEPTION 'System first-login audit retention must be reviewed before rollback.';
                END IF;
            END $$;
            """);

        migrationBuilder.DropTable("SystemAccountFirstLoginChallenges");
        migrationBuilder.DropTable("SystemAccountTemporaryCredentials");
        migrationBuilder.DropTable("TenantMemberFirstLoginChallenges");
        migrationBuilder.DropTable("TenantMemberTemporaryCredentials");
        migrationBuilder.DropTable("TenantMemberInvitations");
    }
}
