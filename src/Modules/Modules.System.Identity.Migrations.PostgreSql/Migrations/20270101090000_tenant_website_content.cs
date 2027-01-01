using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.System.Identity.Migrations.PostgreSql.Migrations;

[DbContext(typeof(IdentityDbContext))]
[Migration("20270101090000_tenant_website_content")]
public sealed class TenantWebsiteContentMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("PublicWebsiteDraft", "Tenants", type: "character varying(4000)", maxLength: 4000, nullable: true);
        migrationBuilder.AddColumn<string>("PublicWebsitePublished", "Tenants", type: "character varying(4000)", maxLength: 4000, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DO $$ BEGIN IF EXISTS (SELECT 1 FROM "Tenants" WHERE "PublicWebsiteDraft" IS NOT NULL OR "PublicWebsitePublished" IS NOT NULL) THEN RAISE EXCEPTION 'Website content requires a reviewed rollback'; END IF; END; $$;""");
        migrationBuilder.DropColumn("PublicWebsiteDraft", "Tenants");
        migrationBuilder.DropColumn("PublicWebsitePublished", "Tenants");
    }
}
