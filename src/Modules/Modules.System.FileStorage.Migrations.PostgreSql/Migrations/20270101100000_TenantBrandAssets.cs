using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;

namespace Modules.System.FileStorage.Migrations.PostgreSql.Migrations;

public sealed partial class TenantBrandAssets : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint("CK_Media_OwnerScope", "Media");
        migrationBuilder.DropCheckConstraint("CK_Media_AvatarPurpose", "Media");
        migrationBuilder.AddCheckConstraint("CK_Media_OwnerScope", "Media", "(\"OwnerKind\" = 0 AND \"OwnerUserId\" IS NULL AND \"OwnerTenantId\" IS NULL) OR (\"OwnerKind\" = 1 AND \"OwnerUserId\" IS NOT NULL AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerTenantId\" IS NULL) OR (\"OwnerKind\" = 2 AND \"OwnerUserId\" IS NOT NULL AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerTenantId\" IS NOT NULL AND \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000') OR (\"OwnerKind\" = 3 AND \"OwnerUserId\" IS NULL AND \"OwnerTenantId\" IS NOT NULL AND \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000')");
        migrationBuilder.AddCheckConstraint("CK_Media_AvatarPurpose", "Media", "(\"Purpose\" = 0 AND \"OwnerKind\" <> 3 AND \"AvatarReleasedAtUtc\" IS NULL) OR (\"Purpose\" = 1 AND \"OwnerKind\" = 2 AND \"MediaType\" = 1 AND \"ProcessingStatus\" = 2 AND (\"AvatarReleasedAtUtc\" IS NULL OR \"AvatarReleasedAtUtc\" >= \"CreatedAt\")) OR (\"Purpose\" IN (2, 3) AND \"OwnerKind\" = 3 AND \"MediaType\" = 1 AND \"ProcessingStatus\" = 2 AND \"AvatarReleasedAtUtc\" IS NULL)");
        migrationBuilder.CreateIndex("IX_Media_TenantBrandSlot", "Media",
            new[] { "OwnerTenantId", "Purpose" }, unique: true, filter: "\"OwnerKind\" = 3");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Restoring the previous constraints rejects existing brand assets; no silent data loss.
        migrationBuilder.DropIndex("IX_Media_TenantBrandSlot", "Media");
        migrationBuilder.DropCheckConstraint("CK_Media_OwnerScope", "Media");
        migrationBuilder.DropCheckConstraint("CK_Media_AvatarPurpose", "Media");
        migrationBuilder.AddCheckConstraint("CK_Media_OwnerScope", "Media", "(\"OwnerKind\" = 0 AND \"OwnerUserId\" IS NULL AND \"OwnerTenantId\" IS NULL) OR (\"OwnerKind\" = 1 AND \"OwnerUserId\" IS NOT NULL AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerTenantId\" IS NULL) OR (\"OwnerKind\" = 2 AND \"OwnerUserId\" IS NOT NULL AND \"OwnerUserId\" <> '00000000-0000-0000-0000-000000000000' AND \"OwnerTenantId\" IS NOT NULL AND \"OwnerTenantId\" <> '00000000-0000-0000-0000-000000000000')");
        migrationBuilder.AddCheckConstraint("CK_Media_AvatarPurpose", "Media", "(\"Purpose\" = 0 AND \"AvatarReleasedAtUtc\" IS NULL) OR (\"Purpose\" = 1 AND \"OwnerKind\" = 2 AND \"MediaType\" = 1 AND \"ProcessingStatus\" = 2 AND (\"AvatarReleasedAtUtc\" IS NULL OR \"AvatarReleasedAtUtc\" >= \"CreatedAt\"))");
    }
}
