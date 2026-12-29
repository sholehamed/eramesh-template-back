using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.MediaStorage.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261229172948_MediaProviderRead : Migration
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
            sql: "([StorageProvider] = 0 AND [StorageLocator] IS NULL) OR ([StorageProvider] = 1 AND [StorageLocator] IS NOT NULL AND [StorageLocator] <> '' AND [ContentSha256] IS NOT NULL AND [ContentSha256] <> '' AND [FileSize] > 0 AND [FileSize] <= 16777216 AND DATALENGTH([Data]) = [FileSize])");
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
            sql: "[StorageProvider] = 0 AND [StorageLocator] IS NULL");
    }
}
