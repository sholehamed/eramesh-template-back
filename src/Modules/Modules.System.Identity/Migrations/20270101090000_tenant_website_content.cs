using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.Identity.Migrations;

[DbContext(typeof(IdentityDbContext))]
[Migration("20270101090000_tenant_website_content")]
public sealed class TenantWebsiteContentMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("PublicWebsiteDraft", "Tenants", type: "nvarchar(4000)", maxLength: 4000, nullable: true);
        migrationBuilder.AddColumn<string>("PublicWebsitePublished", "Tenants", type: "nvarchar(4000)", maxLength: 4000, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [Tenants] WHERE [PublicWebsiteDraft] IS NOT NULL OR [PublicWebsitePublished] IS NOT NULL) THROW 51000, 'Website content requires a reviewed rollback', 1;");
        migrationBuilder.DropColumn("PublicWebsiteDraft", "Tenants");
        migrationBuilder.DropColumn("PublicWebsitePublished", "Tenants");
    }
}
