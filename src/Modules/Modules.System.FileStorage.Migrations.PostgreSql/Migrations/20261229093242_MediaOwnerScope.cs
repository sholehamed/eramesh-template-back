using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.System.FileStorage.Migrations.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261229093242_MediaOwnerScope : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "OwnerKind",
            table: "Media",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<Guid>(
            name: "OwnerTenantId",
            table: "Media",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "OwnerUserId",
            table: "Media",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Media_OwnerKind_OwnerTenantId_OwnerUserId",
            table: "Media",
            columns: new[] { "OwnerKind", "OwnerTenantId", "OwnerUserId" });

        migrationBuilder.AddCheckConstraint(
            name: "CK_Media_OwnerScope",
            table: "Media",
            sql: "(\"OwnerKind\" = 0 AND \"OwnerUserId\" IS NULL AND \"OwnerTenantId\" IS NULL) OR (\"OwnerKind\" = 1 AND \"OwnerUserId\" IS NOT NULL AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerTenantId\" IS NULL) OR (\"OwnerKind\" = 2 AND \"OwnerUserId\" IS NOT NULL AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerTenantId\" IS NOT NULL AND \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000')");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Media_OwnerKind_OwnerTenantId_OwnerUserId",
            table: "Media");

        migrationBuilder.DropCheckConstraint(
            name: "CK_Media_OwnerScope",
            table: "Media");

        migrationBuilder.DropColumn(
            name: "OwnerKind",
            table: "Media");

        migrationBuilder.DropColumn(
            name: "OwnerTenantId",
            table: "Media");

        migrationBuilder.DropColumn(
            name: "OwnerUserId",
            table: "Media");
    }
}
