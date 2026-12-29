using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.System.FileStorage.Migrations.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261229171445_MediaObjectCopyVerification : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_MediaObjectWriteIntent_Shape",
            table: "MediaObjectWriteIntent");

        migrationBuilder.AddCheckConstraint(
            name: "CK_MediaObjectWriteIntent_Shape",
            table: "MediaObjectWriteIntent",
            sql: "\"Id\" <> '00000000-0000-0000-0000-000000000000' AND \"MediaId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND (\"OwnerTenantId\" IS NULL OR \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000') AND \"VariantType\" IN (1, 2, 3) AND \"ContentLength\" > 0 AND \"StorageLocator\" <> '' AND \"ContentSha256\" <> '' AND \"DestinationFingerprint\" <> '' AND (\"VerifiedAtUtc\" IS NULL OR \"VerifiedAtUtc\" >= \"CreatedAtUtc\")");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_MediaObjectWriteIntent_Shape",
            table: "MediaObjectWriteIntent");

        migrationBuilder.AddCheckConstraint(
            name: "CK_MediaObjectWriteIntent_Shape",
            table: "MediaObjectWriteIntent",
            sql: "\"Id\" <> '00000000-0000-0000-0000-000000000000' AND \"MediaId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND (\"OwnerTenantId\" IS NULL OR \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000') AND \"VariantType\" IN (1, 2, 3) AND \"ContentLength\" > 0 AND \"StorageLocator\" <> '' AND \"ContentSha256\" <> '' AND \"DestinationFingerprint\" <> '' AND \"VerifiedAtUtc\" IS NULL");
    }
}
