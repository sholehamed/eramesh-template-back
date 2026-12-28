using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.System.Identity.Migrations.PostgreSql.Migrations;

[DbContext(typeof(IdentityDbContext))]
[Migration("20261228160000_payment_codes")]
public sealed class PaymentCodesMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CatalogPaymentCodes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Amount = table.Column<decimal>(type: "numeric(19,2)", precision: 19, scale: 2, nullable: false),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                StartsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                EndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                RedeemedOrderId = table.Column<Guid>(type: "uuid", nullable: true),
                RedeemedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogPaymentCodes", x => x.Id);
                table.ForeignKey("FK_CatalogPaymentCodes_TenantPlanOrders_RedeemedOrderId",
                    x => x.RedeemedOrderId, "TenantPlanOrders", "Id", onDelete: ReferentialAction.Restrict);
                table.CheckConstraint("CK_CatalogPaymentCodes_Amount", "\"Amount\" > 0");
                table.CheckConstraint("CK_CatalogPaymentCodes_Currency", "\"Currency\" = 'IRR'");
                table.CheckConstraint("CK_CatalogPaymentCodes_Dates", "\"EndsAtUtc\" > \"StartsAtUtc\"");
                table.CheckConstraint("CK_CatalogPaymentCodes_Redemption", "(\"RedeemedOrderId\" IS NULL AND \"RedeemedAtUtc\" IS NULL) OR (\"RedeemedOrderId\" IS NOT NULL AND \"RedeemedAtUtc\" IS NOT NULL)");
            });
        migrationBuilder.CreateIndex("IX_CatalogPaymentCodes_CodeHash", "CatalogPaymentCodes", "CodeHash", unique: true);
        migrationBuilder.CreateIndex("IX_CatalogPaymentCodes_CreatedAt", "CatalogPaymentCodes", "CreatedAt",
            descending: new[] { true });
        migrationBuilder.CreateIndex("IX_CatalogPaymentCodes_RedeemedOrderId", "CatalogPaymentCodes", "RedeemedOrderId",
            unique: true, filter: "\"RedeemedOrderId\" IS NOT NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Issued prepaid value is financial evidence. Never discard automatically.
        migrationBuilder.Sql("""DO $$ BEGIN IF EXISTS (SELECT 1 FROM "CatalogPaymentCodes") THEN RAISE EXCEPTION 'Payment code records require a reviewed rollback'; END IF; END; $$;""");
        migrationBuilder.DropTable(name: "CatalogPaymentCodes");
    }
}
