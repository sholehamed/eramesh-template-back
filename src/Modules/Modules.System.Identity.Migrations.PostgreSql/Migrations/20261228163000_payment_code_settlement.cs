using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.System.Identity.Migrations.PostgreSql.Migrations;

[DbContext(typeof(IdentityDbContext))]
[Migration("20261228163000_payment_code_settlement")]
public sealed class PaymentCodeSettlementMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint("CK_TenantPlanOrders_Settlement", "TenantPlanOrders");
        migrationBuilder.AddCheckConstraint("CK_TenantPlanOrders_Settlement", "TenantPlanOrders",
            "(\"Status\" <> 'Settled') OR (\"SettledAtUtc\" IS NOT NULL AND \"SettlementKind\" IS NOT NULL AND \"SettlementReference\" IS NOT NULL AND \"SettlementReference\" <> '' AND ((\"NetAmount\" = 0 AND \"SettlementKind\" = 'ZeroTotalCoupon') OR (\"NetAmount\" > 0 AND \"SettlementKind\" IN ('GatewayVerified','ExternalManual','PaymentCode'))))");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DO $$ BEGIN IF EXISTS (SELECT 1 FROM "TenantPlanOrders" WHERE "SettlementKind" = 'PaymentCode') THEN RAISE EXCEPTION 'Payment code settlements require a reviewed rollback'; END IF; END; $$;""");
        migrationBuilder.DropCheckConstraint("CK_TenantPlanOrders_Settlement", "TenantPlanOrders");
        migrationBuilder.AddCheckConstraint("CK_TenantPlanOrders_Settlement", "TenantPlanOrders",
            "(\"Status\" <> 'Settled') OR (\"SettledAtUtc\" IS NOT NULL AND \"SettlementKind\" IS NOT NULL AND \"SettlementReference\" IS NOT NULL AND \"SettlementReference\" <> '' AND ((\"NetAmount\" = 0 AND \"SettlementKind\" = 'ZeroTotalCoupon') OR (\"NetAmount\" > 0 AND \"SettlementKind\" IN ('GatewayVerified','ExternalManual'))))");
    }
}
