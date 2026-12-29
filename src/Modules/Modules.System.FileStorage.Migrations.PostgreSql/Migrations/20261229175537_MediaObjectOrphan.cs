using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.System.FileStorage.Migrations.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261229175537_MediaObjectOrphan : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_MediaObjectWriteIntent_Shape",
            table: "MediaObjectWriteIntent");

        migrationBuilder.AddColumn<DateTime>(
            name: "OrphanedAtUtc",
            table: "MediaObjectWriteIntent",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_MediaObjectWriteIntent_DestinationFingerprint_CreatedAtUtc_~",
            table: "MediaObjectWriteIntent",
            columns: new[] { "DestinationFingerprint", "CreatedAtUtc", "Id" });

        migrationBuilder.AddCheckConstraint(
            name: "CK_MediaObjectWriteIntent_Shape",
            table: "MediaObjectWriteIntent",
            sql: "\"Id\" <> '00000000-0000-0000-0000-000000000000' AND \"MediaId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND (\"OwnerTenantId\" IS NULL OR \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000') AND \"VariantType\" IN (1, 2, 3) AND \"ContentLength\" > 0 AND \"StorageLocator\" <> '' AND \"ContentSha256\" <> '' AND \"DestinationFingerprint\" <> '' AND (\"VerifiedAtUtc\" IS NULL OR \"VerifiedAtUtc\" >= \"CreatedAtUtc\") AND (\"OrphanedAtUtc\" IS NULL OR (\"OrphanedAtUtc\" >= \"CreatedAtUtc\" AND (\"VerifiedAtUtc\" IS NULL OR \"VerifiedAtUtc\" <= \"OrphanedAtUtc\")))");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_MediaObjectWriteIntent_DestinationFingerprint_CreatedAtUtc_~",
            table: "MediaObjectWriteIntent");

        migrationBuilder.DropCheckConstraint(
            name: "CK_MediaObjectWriteIntent_Shape",
            table: "MediaObjectWriteIntent");

        migrationBuilder.DropColumn(
            name: "OrphanedAtUtc",
            table: "MediaObjectWriteIntent");

        migrationBuilder.AddCheckConstraint(
            name: "CK_MediaObjectWriteIntent_Shape",
            table: "MediaObjectWriteIntent",
            sql: "\"Id\" <> '00000000-0000-0000-0000-000000000000' AND \"MediaId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND (\"OwnerTenantId\" IS NULL OR \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000') AND \"VariantType\" IN (1, 2, 3) AND \"ContentLength\" > 0 AND \"StorageLocator\" <> '' AND \"ContentSha256\" <> '' AND \"DestinationFingerprint\" <> '' AND (\"VerifiedAtUtc\" IS NULL OR \"VerifiedAtUtc\" >= \"CreatedAtUtc\")");
    }
}
