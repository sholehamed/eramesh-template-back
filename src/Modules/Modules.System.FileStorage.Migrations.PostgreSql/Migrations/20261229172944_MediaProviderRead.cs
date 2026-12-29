using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.System.FileStorage.Migrations.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261229172944_MediaProviderRead : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_MediaBinary_RelationalStorage",
            table: "MediaBinary");

        migrationBuilder.AddCheckConstraint(
            name: "CK_MediaBinary_RelationalStorage",
            table: "MediaBinary",
            sql: "(\"StorageProvider\" = 0 AND \"StorageLocator\" IS NULL) OR (\"StorageProvider\" = 1 AND \"StorageLocator\" IS NOT NULL AND \"StorageLocator\" <> '' AND \"ContentSha256\" IS NOT NULL AND \"ContentSha256\" <> '' AND \"FileSize\" > 0 AND \"FileSize\" <= 16777216 AND octet_length(\"Data\") = \"FileSize\")");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_MediaBinary_RelationalStorage",
            table: "MediaBinary");

        migrationBuilder.AddCheckConstraint(
            name: "CK_MediaBinary_RelationalStorage",
            table: "MediaBinary",
            sql: "\"StorageProvider\" = 0 AND \"StorageLocator\" IS NULL");
    }
}
