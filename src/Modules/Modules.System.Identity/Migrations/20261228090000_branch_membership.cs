using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.Identity.Migrations;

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
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                BranchId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                IsAssigned = table.Column<bool>(type: "bit", nullable: false),
                CreatedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                CreatedByIp = table.Column<string>(type: "nvarchar(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "nvarchar(45)", maxLength: 45, nullable: true),
                RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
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
        migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [BranchMemberships]) THROW 51000, 'Branch membership data requires a reviewed rollback', 1;");
        migrationBuilder.DropTable(name: "BranchMemberships");
    }
}
