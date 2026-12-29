using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.System.FileStorage.Migrations.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261229164555_MediaObjectWriteIntent : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MediaObjectWriteIntent",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MediaId = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerTenantId = table.Column<Guid>(type: "uuid", nullable: true),
                VariantType = table.Column<int>(type: "integer", nullable: false),
                StorageLocator = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                DestinationFingerprint = table.Column<string>(type: "character varying(64)", unicode: false, maxLength: 64, nullable: false),
                ContentLength = table.Column<long>(type: "bigint", nullable: false),
                ContentSha256 = table.Column<string>(type: "character varying(64)", unicode: false, maxLength: 64, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                VerifiedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MediaObjectWriteIntent", x => x.Id);
                table.CheckConstraint("CK_MediaObjectWriteIntent_Shape", "\"Id\" <> '00000000-0000-0000-0000-000000000000' AND \"MediaId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND (\"OwnerTenantId\" IS NULL OR \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000') AND \"VariantType\" IN (1, 2, 3) AND \"ContentLength\" > 0 AND \"StorageLocator\" <> '' AND \"ContentSha256\" <> '' AND \"DestinationFingerprint\" <> '' AND \"VerifiedAtUtc\" IS NULL");
            });

        migrationBuilder.CreateIndex(
            name: "IX_MediaObjectWriteIntent_VerifiedAtUtc_CreatedAtUtc_Id",
            table: "MediaObjectWriteIntent",
            columns: new[] { "VerifiedAtUtc", "CreatedAtUtc", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "MediaObjectWriteIntent");
    }
}
