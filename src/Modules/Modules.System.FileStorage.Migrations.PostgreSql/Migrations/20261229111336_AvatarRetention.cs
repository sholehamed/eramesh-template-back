using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.System.FileStorage.Migrations.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261229111336_AvatarRetention : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "AvatarReleasedAtUtc",
            table: "Media",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Purpose",
            table: "Media",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.CreateIndex(
            name: "IX_Media_Purpose_AvatarReleasedAtUtc_Id",
            table: "Media",
            columns: new[] { "Purpose", "AvatarReleasedAtUtc", "Id" });

        migrationBuilder.AddCheckConstraint(
            name: "CK_Media_AvatarPurpose",
            table: "Media",
            sql: "(\"Purpose\" = 0 AND \"AvatarReleasedAtUtc\" IS NULL) OR (\"Purpose\" = 1 AND \"OwnerKind\" = 2 AND \"MediaType\" = 1 AND \"ProcessingStatus\" = 2 AND (\"AvatarReleasedAtUtc\" IS NULL OR \"AvatarReleasedAtUtc\" >= \"CreatedAt\"))");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Media_Purpose_AvatarReleasedAtUtc_Id",
            table: "Media");

        migrationBuilder.DropCheckConstraint(
            name: "CK_Media_AvatarPurpose",
            table: "Media");

        migrationBuilder.DropColumn(
            name: "AvatarReleasedAtUtc",
            table: "Media");

        migrationBuilder.DropColumn(
            name: "Purpose",
            table: "Media");
    }
}
