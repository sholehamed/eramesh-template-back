using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.System.Identity.Migrations.PostgreSql.Migrations;

[DbContext(typeof(IdentityDbContext))]
[Migration("20261228090000_branch_membership")]
public sealed class BranchMembershipMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BranchMemberships",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                IsAssigned = table.Column<bool>(type: "boolean", nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BranchMemberships", x => x.Id);
                table.ForeignKey("FK_BranchMemberships_Branches_BranchId", x => x.BranchId,
                    "Branches", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_BranchMemberships_Users_UserId", x => x.UserId,
                    "Users", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_BranchMemberships_BranchId", "BranchMemberships", "BranchId");
        migrationBuilder.CreateIndex("IX_BranchMemberships_UserId", "BranchMemberships", "UserId");
        migrationBuilder.CreateIndex("IX_BranchMemberships_CreatedAt", "BranchMemberships", "CreatedAt",
            descending: new[] { true });
        migrationBuilder.CreateIndex("IX_BranchMemberships_TenantId_UserId_BranchId", "BranchMemberships",
            new[] { "TenantId", "UserId", "BranchId" }, unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Never discard recorded grants/revocations on an automatic downgrade.
        migrationBuilder.Sql("""DO $$ BEGIN IF EXISTS (SELECT 1 FROM "BranchMemberships") THEN RAISE EXCEPTION 'Branch membership data requires a reviewed rollback'; END IF; END; $;""");
        migrationBuilder.DropTable(name: "BranchMemberships");
    }
}
