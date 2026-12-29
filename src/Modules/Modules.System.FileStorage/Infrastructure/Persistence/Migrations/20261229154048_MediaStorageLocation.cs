using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.MediaStorage.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261229154048_MediaStorageLocation : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ContentSha256",
            table: "MediaBinary",
            type: "varchar(64)",
            unicode: false,
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "StorageLocator",
            table: "MediaBinary",
            type: "nvarchar(512)",
            maxLength: 512,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "StorageProvider",
            table: "MediaBinary",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddCheckConstraint(
            name: "CK_MediaBinary_RelationalStorage",
            table: "MediaBinary",
            sql: "[StorageProvider] = 0 AND [StorageLocator] IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_MediaBinary_RelationalStorage",
            table: "MediaBinary");

        migrationBuilder.DropColumn(
            name: "ContentSha256",
            table: "MediaBinary");

        migrationBuilder.DropColumn(
            name: "StorageLocator",
            table: "MediaBinary");

        migrationBuilder.DropColumn(
            name: "StorageProvider",
            table: "MediaBinary");
    }
}
