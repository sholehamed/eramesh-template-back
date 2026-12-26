using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.System.FileStorage.Migrations.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261226211454_InitialFileStorage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Media",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OriginalFileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                ContentType = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                FileSize = table.Column<long>(type: "bigint", nullable: false),
                MediaType = table.Column<int>(type: "integer", nullable: false),
                ProcessingStatus = table.Column<int>(type: "integer", nullable: false),
                Width = table.Column<int>(type: "integer", nullable: true),
                Height = table.Column<int>(type: "integer", nullable: true),
                DurationSeconds = table.Column<double>(type: "double precision", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ProcessedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ErrorMessage = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Media", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "MediaBinary",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MediaId = table.Column<Guid>(type: "uuid", nullable: false),
                VariantType = table.Column<int>(type: "integer", nullable: false),
                FileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                ContentType = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                Extension = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Data = table.Column<byte[]>(type: "bytea", nullable: false),
                FileSize = table.Column<long>(type: "bigint", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MediaBinary", x => x.Id);
                table.ForeignKey(
                    name: "FK_MediaBinary_Media_MediaId",
                    column: x => x.MediaId,
                    principalTable: "Media",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_MediaBinary_MediaId",
            table: "MediaBinary",
            column: "MediaId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "MediaBinary");

        migrationBuilder.DropTable(
            name: "Media");
    }
}
