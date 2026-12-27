using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Modules.System.Identity.Migrations.PostgreSql.Migrations;

/// <inheritdoc />
public partial class _20261226212505_InitialIdentity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CatalogPlans",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                ParentPlanId = table.Column<Guid>(type: "uuid", nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                SortOrder = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogPlans", x => x.Id);
                table.CheckConstraint("CK_CatalogPlans_Parent", "\"ParentPlanId\" IS NULL OR \"ParentPlanId\" <> \"Id\"");
                table.ForeignKey(
                    name: "FK_CatalogPlans_CatalogPlans_ParentPlanId",
                    column: x => x.ParentPlanId,
                    principalTable: "CatalogPlans",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Groups",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                NormalizedName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Description = table.Column<string>(type: "text", nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Groups", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "MenuCategories",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Title = table.Column<string>(type: "text", nullable: false),
                Order = table.Column<short>(type: "smallint", nullable: false),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MenuCategories", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Modules",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                SortOrder = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                IsActive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Modules", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "OpenIddictApplications",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                ApplicationType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                ClientId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                ClientSecret = table.Column<string>(type: "text", nullable: true),
                ClientType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                ConsentType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                DisplayName = table.Column<string>(type: "text", nullable: true),
                DisplayNames = table.Column<string>(type: "text", nullable: true),
                JsonWebKeySet = table.Column<string>(type: "text", nullable: true),
                Permissions = table.Column<string>(type: "text", nullable: true),
                PostLogoutRedirectUris = table.Column<string>(type: "text", nullable: true),
                Properties = table.Column<string>(type: "text", nullable: true),
                RedirectUris = table.Column<string>(type: "text", nullable: true),
                Requirements = table.Column<string>(type: "text", nullable: true),
                Settings = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OpenIddictApplications", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "OpenIddictScopes",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                Description = table.Column<string>(type: "text", nullable: true),
                Descriptions = table.Column<string>(type: "text", nullable: true),
                DisplayName = table.Column<string>(type: "text", nullable: true),
                DisplayNames = table.Column<string>(type: "text", nullable: true),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                Properties = table.Column<string>(type: "text", nullable: true),
                Resources = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OpenIddictScopes", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Roles",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<byte>(type: "smallint", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                NormalizedName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Description = table.Column<string>(type: "text", nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Roles", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Tenants",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Slug = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Domain = table.Column<string>(type: "text", nullable: true),
                Favicon = table.Column<Guid>(type: "uuid", nullable: true),
                Logo = table.Column<Guid>(type: "uuid", nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Tenants", x => x.Id);
                table.ForeignKey(
                    name: "FK_Tenants_Tenants_ParentId",
                    column: x => x.ParentId,
                    principalTable: "Tenants",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "CatalogPlanVersions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                ParentPlanVersionId = table.Column<Guid>(type: "uuid", nullable: true),
                VersionNumber = table.Column<int>(type: "integer", nullable: false),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                PublishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ContentFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                DisplayTitle = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DisplaySubtitle = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                BadgeText = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                IsRecommended = table.Column<bool>(type: "boolean", nullable: false),
                DisplayOrder = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogPlanVersions", x => x.Id);
                table.CheckConstraint("CK_CatalogPlanVersions_PublishedAt", "\"Status\" <> 'Published' OR \"PublishedAtUtc\" IS NOT NULL");
                table.CheckConstraint("CK_CatalogPlanVersions_Status", "\"Status\" IN ('Draft','Published','Retired')");
                table.CheckConstraint("CK_CatalogPlanVersions_Version", "\"VersionNumber\" > 0");
                table.ForeignKey(
                    name: "FK_CatalogPlanVersions_CatalogPlanVersions_ParentPlanVersionId",
                    column: x => x.ParentPlanVersionId,
                    principalTable: "CatalogPlanVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CatalogPlanVersions_CatalogPlans_PlanId",
                    column: x => x.PlanId,
                    principalTable: "CatalogPlans",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Resources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ModuleId = table.Column<Guid>(type: "uuid", nullable: false),
                Code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                SortOrder = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                IsActive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Resources", x => x.Id);
                table.ForeignKey(
                    name: "FK_Resources_Modules_ModuleId",
                    column: x => x.ModuleId,
                    principalTable: "Modules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "OpenIddictAuthorizations",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                ApplicationId = table.Column<string>(type: "text", nullable: true),
                ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                CreationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                Properties = table.Column<string>(type: "text", nullable: true),
                Scopes = table.Column<string>(type: "text", nullable: true),
                Status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                Subject = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                Type = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OpenIddictAuthorizations", x => x.Id);
                table.ForeignKey(
                    name: "FK_OpenIddictAuthorizations_OpenIddictApplications_Application~",
                    column: x => x.ApplicationId,
                    principalTable: "OpenIddictApplications",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "GroupRoles",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false),
                DeletedBy = table.Column<Guid>(type: "uuid", nullable: true),
                DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                DeletedByIp = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GroupRoles", x => x.Id);
                table.ForeignKey(
                    name: "FK_GroupRoles_Groups_GroupId",
                    column: x => x.GroupId,
                    principalTable: "Groups",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_GroupRoles_Roles_RoleId",
                    column: x => x.RoleId,
                    principalTable: "Roles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Branches",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Phone = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                City = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                Address = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                IsMain = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Branches", x => x.Id);
                table.ForeignKey(
                    name: "FK_Branches_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "BusinessProfiles",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                DisplayName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                ActivityType = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                Phone = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                City = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                Address = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                PostalCode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                Instagram = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                Culture = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                Timezone = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                RequestedPlanKey = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                RequestedBillingCycle = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                PromoCode = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                AcceptedTerms = table.Column<bool>(type: "boolean", nullable: false),
                AcceptedPrivacy = table.Column<bool>(type: "boolean", nullable: false),
                AcceptedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BusinessProfiles", x => x.Id);
                table.ForeignKey(
                    name: "FK_BusinessProfiles_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "TenantClosures",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                AncestorTenantId = table.Column<Guid>(type: "uuid", nullable: false),
                DescendantTenantId = table.Column<Guid>(type: "uuid", nullable: false),
                Depth = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TenantClosures", x => x.Id);
                table.CheckConstraint("CK_TenantClosures_Depth", "\"Depth\" >= 0");
                table.ForeignKey(
                    name: "FK_TenantClosures_Tenants_AncestorTenantId",
                    column: x => x.AncestorTenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_TenantClosures_Tenants_DescendantTenantId",
                    column: x => x.DescendantTenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "TenantModules",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                ModuleId = table.Column<Guid>(type: "uuid", nullable: false),
                IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                CustomExpiryDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                IsTrial = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TenantModules", x => x.Id);
                table.ForeignKey(
                    name: "FK_TenantModules_Modules_ModuleId",
                    column: x => x.ModuleId,
                    principalTable: "Modules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_TenantModules_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Users",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ImageId = table.Column<Guid>(type: "uuid", nullable: true),
                TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                UserType = table.Column<byte>(type: "smallint", nullable: false),
                UserName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                NormalizedUserName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                NormalizedEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                EmailConfirmed = table.Column<bool>(type: "boolean", nullable: false),
                PasswordHash = table.Column<string>(type: "text", nullable: false),
                SecurityStamp = table.Column<string>(type: "text", nullable: true),
                ConcurrencyStamp = table.Column<string>(type: "text", nullable: true),
                FirstName = table.Column<string>(type: "text", nullable: true),
                LastName = table.Column<string>(type: "text", nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                IsLockedOut = table.Column<bool>(type: "boolean", nullable: false),
                LockoutEndUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                AccessFailedCount = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Users", x => x.Id);
                table.ForeignKey(
                    name: "FK_Users_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "CatalogDiscountCoupons",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Value = table.Column<decimal>(type: "numeric(19,2)", precision: 19, scale: 2, nullable: false),
                PlanVersionId = table.Column<Guid>(type: "uuid", nullable: true),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                StartsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                EndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                MaxUses = table.Column<int>(type: "integer", nullable: false),
                MaxUsesPerTenant = table.Column<int>(type: "integer", nullable: false),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogDiscountCoupons", x => x.Id);
                table.CheckConstraint("CK_CatalogDiscountCoupons_Currency", "\"Currency\" = 'IRR'");
                table.CheckConstraint("CK_CatalogDiscountCoupons_Dates", "\"EndsAtUtc\" > \"StartsAtUtc\"");
                table.CheckConstraint("CK_CatalogDiscountCoupons_Kind", "\"Kind\" IN ('Percentage','FixedIRR')");
                table.CheckConstraint("CK_CatalogDiscountCoupons_Uses", "\"MaxUses\" > 0 AND \"MaxUsesPerTenant\" > 0 AND \"MaxUsesPerTenant\" <= \"MaxUses\"");
                table.CheckConstraint("CK_CatalogDiscountCoupons_Value", "\"Value\" > 0 AND (\"Kind\" <> 'Percentage' OR \"Value\" <= 100)");
                table.ForeignKey(
                    name: "FK_CatalogDiscountCoupons_CatalogPlanVersions_PlanVersionId",
                    column: x => x.PlanVersionId,
                    principalTable: "CatalogPlanVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "CatalogPlanPriceOffers",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                BillingCycle = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                Amount = table.Column<decimal>(type: "numeric(19,2)", precision: 19, scale: 2, nullable: false),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                SaleStartsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                SaleEndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogPlanPriceOffers", x => x.Id);
                table.CheckConstraint("CK_CatalogPlanPriceOffers_Amount", "\"Amount\" >= 0");
                table.CheckConstraint("CK_CatalogPlanPriceOffers_Dates", "\"SaleEndsAtUtc\" IS NULL OR \"SaleStartsAtUtc\" IS NULL OR \"SaleEndsAtUtc\" > \"SaleStartsAtUtc\"");
                table.ForeignKey(
                    name: "FK_CatalogPlanPriceOffers_CatalogPlanVersions_PlanVersionId",
                    column: x => x.PlanVersionId,
                    principalTable: "CatalogPlanVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "CatalogPlanVersionModules",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                ModuleId = table.Column<Guid>(type: "uuid", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogPlanVersionModules", x => x.Id);
                table.ForeignKey(
                    name: "FK_CatalogPlanVersionModules_CatalogPlanVersions_PlanVersionId",
                    column: x => x.PlanVersionId,
                    principalTable: "CatalogPlanVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CatalogPlanVersionModules_Modules_ModuleId",
                    column: x => x.ModuleId,
                    principalTable: "Modules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "ApiResources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                HttpMethod = table.Column<string>(type: "text", nullable: false),
                RouteTemplate = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                Source = table.Column<string>(type: "text", nullable: false, defaultValue: "Auto"),
                AllowAnonymous = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                IsActive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                IsDeprecated = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApiResources", x => x.Id);
                table.ForeignKey(
                    name: "FK_ApiResources_Resources_ResourceId",
                    column: x => x.ResourceId,
                    principalTable: "Resources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "CatalogCapabilityDefinitions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Code = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                ModuleId = table.Column<Guid>(type: "uuid", nullable: false),
                ResourceId = table.Column<Guid>(type: "uuid", nullable: true),
                Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ValueKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                MergePolicy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Unit = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogCapabilityDefinitions", x => x.Id);
                table.CheckConstraint("CK_CatalogCapabilityDefinitions_Kind", "\"Kind\" IN ('Feature','CountLimit','PeriodQuota','AllowedModes')");
                table.CheckConstraint("CK_CatalogCapabilityDefinitions_Merge", "\"MergePolicy\" IN ('Override','Additive','Maximum','SetUnion','DenyWins')");
                table.CheckConstraint("CK_CatalogCapabilityDefinitions_ValueKind", "\"ValueKind\" IN ('Boolean','Integer','ModeSet')");
                table.ForeignKey(
                    name: "FK_CatalogCapabilityDefinitions_Modules_ModuleId",
                    column: x => x.ModuleId,
                    principalTable: "Modules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CatalogCapabilityDefinitions_Resources_ResourceId",
                    column: x => x.ResourceId,
                    principalTable: "Resources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Permissions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Code = table.Column<string>(type: "text", nullable: false),
                ResourceId = table.Column<Guid>(type: "uuid", nullable: true),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "text", nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Permissions", x => x.Id);
                table.ForeignKey(
                    name: "FK_Permissions_Resources_ResourceId",
                    column: x => x.ResourceId,
                    principalTable: "Resources",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "UiResources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "text", nullable: false),
                Title = table.Column<string>(type: "text", nullable: false),
                Description = table.Column<string>(type: "text", nullable: true),
                Type = table.Column<int>(type: "integer", nullable: false),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UiResources", x => x.Id);
                table.ForeignKey(
                    name: "FK_UiResources_Resources_ResourceId",
                    column: x => x.ResourceId,
                    principalTable: "Resources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "OpenIddictTokens",
            columns: table => new
            {
                Id = table.Column<string>(type: "text", nullable: false),
                ApplicationId = table.Column<string>(type: "text", nullable: true),
                AuthorizationId = table.Column<string>(type: "text", nullable: true),
                ConcurrencyToken = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                CreationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ExpirationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                Payload = table.Column<string>(type: "text", nullable: true),
                Properties = table.Column<string>(type: "text", nullable: true),
                RedemptionDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ReferenceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                Subject = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                Type = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OpenIddictTokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_OpenIddictTokens_OpenIddictApplications_ApplicationId",
                    column: x => x.ApplicationId,
                    principalTable: "OpenIddictApplications",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_OpenIddictTokens_OpenIddictAuthorizations_AuthorizationId",
                    column: x => x.AuthorizationId,
                    principalTable: "OpenIddictAuthorizations",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "UserGroups",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserGroups", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserGroups_Groups_GroupId",
                    column: x => x.GroupId,
                    principalTable: "Groups",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_UserGroups_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "UserRoles",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserRoles", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserRoles_Roles_RoleId",
                    column: x => x.RoleId,
                    principalTable: "Roles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_UserRoles_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "UserTenantAccess",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                CanRead = table.Column<bool>(type: "boolean", nullable: false),
                CanWrite = table.Column<bool>(type: "boolean", nullable: false),
                IncludeDescendants = table.Column<bool>(type: "boolean", nullable: false),
                IsDenied = table.Column<bool>(type: "boolean", nullable: false),
                Reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RowVersion = table.Column<byte[]>(type: "bytea", nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "text", nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserTenantAccess", x => x.Id);
                table.CheckConstraint("CK_UserTenantAccess_ReadWrite", "\"CanRead\" = TRUE OR \"CanWrite\" = TRUE");
                table.ForeignKey(
                    name: "FK_UserTenantAccess_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_UserTenantAccess_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "TenantPlanOrders",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                CouponId = table.Column<Guid>(type: "uuid", nullable: true),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                BillingCycle = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                GrossAmount = table.Column<decimal>(type: "numeric(19,2)", precision: 19, scale: 2, nullable: false),
                DiscountAmount = table.Column<decimal>(type: "numeric(19,2)", precision: 19, scale: 2, nullable: false),
                NetAmount = table.Column<decimal>(type: "numeric(19,2)", precision: 19, scale: 2, nullable: false),
                QuotedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                SettledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                SettlementKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                SettlementReference = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                IdempotencyKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TenantPlanOrders", x => x.Id);
                table.CheckConstraint("CK_TenantPlanOrders_Amounts", "\"GrossAmount\" >= 0 AND \"DiscountAmount\" >= 0 AND \"DiscountAmount\" <= \"GrossAmount\" AND \"NetAmount\" = \"GrossAmount\" - \"DiscountAmount\"");
                table.CheckConstraint("CK_TenantPlanOrders_BillingCycle", "\"BillingCycle\" IN ('monthly','yearly')");
                table.CheckConstraint("CK_TenantPlanOrders_Currency", "\"Currency\" = 'IRR'");
                table.CheckConstraint("CK_TenantPlanOrders_Settlement", "(\"Status\" <> 'Settled') OR (\"SettledAtUtc\" IS NOT NULL AND \"SettlementKind\" IS NOT NULL AND \"SettlementReference\" IS NOT NULL AND \"SettlementReference\" <> '' AND ((\"NetAmount\" = 0 AND \"SettlementKind\" = 'ZeroTotalCoupon') OR (\"NetAmount\" > 0 AND \"SettlementKind\" IN ('GatewayVerified','ExternalManual'))))");
                table.CheckConstraint("CK_TenantPlanOrders_Status", "\"Status\" IN ('Pending','Settled','Cancelled','Refunded')");
                table.ForeignKey(
                    name: "FK_TenantPlanOrders_CatalogDiscountCoupons_CouponId",
                    column: x => x.CouponId,
                    principalTable: "CatalogDiscountCoupons",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_TenantPlanOrders_CatalogPlanVersions_PlanVersionId",
                    column: x => x.PlanVersionId,
                    principalTable: "CatalogPlanVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_TenantPlanOrders_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "CatalogPlanDisplayItems",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                ModuleId = table.Column<Guid>(type: "uuid", nullable: true),
                CapabilityDefinitionId = table.Column<Guid>(type: "uuid", nullable: true),
                Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                SortOrder = table.Column<int>(type: "integer", nullable: false),
                IsHighlighted = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogPlanDisplayItems", x => x.Id);
                table.CheckConstraint("CK_CatalogPlanDisplayItems_Kind", "\"Kind\" IN ('Module','Capability','Benefit')");
                table.CheckConstraint("CK_CatalogPlanDisplayItems_Owner", "(\"Kind\" = 'Module' AND \"ModuleId\" IS NOT NULL AND \"CapabilityDefinitionId\" IS NULL) OR (\"Kind\" = 'Capability' AND \"CapabilityDefinitionId\" IS NOT NULL AND \"ModuleId\" IS NULL) OR (\"Kind\" = 'Benefit' AND \"ModuleId\" IS NULL AND \"CapabilityDefinitionId\" IS NULL)");
                table.ForeignKey(
                    name: "FK_CatalogPlanDisplayItems_CatalogCapabilityDefinitions_Capabi~",
                    column: x => x.CapabilityDefinitionId,
                    principalTable: "CatalogCapabilityDefinitions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CatalogPlanDisplayItems_CatalogPlanVersions_PlanVersionId",
                    column: x => x.PlanVersionId,
                    principalTable: "CatalogPlanVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CatalogPlanDisplayItems_Modules_ModuleId",
                    column: x => x.ModuleId,
                    principalTable: "Modules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "CatalogPlanVersionCapabilityValues",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                CapabilityDefinitionId = table.Column<Guid>(type: "uuid", nullable: false),
                BooleanValue = table.Column<bool>(type: "boolean", nullable: true),
                IntegerValue = table.Column<long>(type: "bigint", nullable: true),
                ModeSetJson = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                IsUnlimited = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogPlanVersionCapabilityValues", x => x.Id);
                table.CheckConstraint("CK_CatalogPlanVersionCapabilityValues_ExactlyOne", "(CASE WHEN \"BooleanValue\" IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN \"IntegerValue\" IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN \"ModeSetJson\" IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN \"IsUnlimited\" = TRUE THEN 1 ELSE 0 END) = 1");
                table.CheckConstraint("CK_CatalogPlanVersionCapabilityValues_NonNegative", "\"IntegerValue\" IS NULL OR \"IntegerValue\" >= 0");
                table.ForeignKey(
                    name: "FK_CatalogPlanVersionCapabilityValues_CatalogCapabilityDefinit~",
                    column: x => x.CapabilityDefinitionId,
                    principalTable: "CatalogCapabilityDefinitions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CatalogPlanVersionCapabilityValues_CatalogPlanVersions_Plan~",
                    column: x => x.PlanVersionId,
                    principalTable: "CatalogPlanVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Menus",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CategoryId = table.Column<Guid>(type: "uuid", nullable: false),
                ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                IsHidden = table.Column<bool>(type: "boolean", nullable: false),
                Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Icon = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                Order = table.Column<short>(type: "smallint", nullable: false),
                Route = table.Column<string>(type: "text", nullable: true),
                ExternalUrl = table.Column<string>(type: "text", nullable: true),
                PermissionId = table.Column<Guid>(type: "uuid", nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Menus", x => x.Id);
                table.ForeignKey(
                    name: "FK_Menus_MenuCategories_CategoryId",
                    column: x => x.CategoryId,
                    principalTable: "MenuCategories",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_Menus_Menus_ParentId",
                    column: x => x.ParentId,
                    principalTable: "Menus",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_Menus_Permissions_PermissionId",
                    column: x => x.PermissionId,
                    principalTable: "Permissions",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "PermissionApiResources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                ApiResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PermissionApiResources", x => x.Id);
                table.ForeignKey(
                    name: "FK_PermissionApiResources_ApiResources_ApiResourceId",
                    column: x => x.ApiResourceId,
                    principalTable: "ApiResources",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_PermissionApiResources_Permissions_PermissionId",
                    column: x => x.PermissionId,
                    principalTable: "Permissions",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "RolePermissions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                PermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RolePermissions", x => x.Id);
                table.ForeignKey(
                    name: "FK_RolePermissions_Permissions_PermissionId",
                    column: x => x.PermissionId,
                    principalTable: "Permissions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_RolePermissions_Roles_RoleId",
                    column: x => x.RoleId,
                    principalTable: "Roles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_RolePermissions_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "UserPermissions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                PermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                IsGranted = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserPermissions", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserPermissions_Permissions_PermissionId",
                    column: x => x.PermissionId,
                    principalTable: "Permissions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_UserPermissions_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "PermissionUiResources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PermissionId = table.Column<Guid>(type: "uuid", nullable: false),
                UiResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PermissionUiResources", x => x.Id);
                table.ForeignKey(
                    name: "FK_PermissionUiResources_Permissions_PermissionId",
                    column: x => x.PermissionId,
                    principalTable: "Permissions",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_PermissionUiResources_UiResources_UiResourceId",
                    column: x => x.UiResourceId,
                    principalTable: "UiResources",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "CatalogCouponRedemptions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                CouponId = table.Column<Guid>(type: "uuid", nullable: false),
                OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                DiscountAmount = table.Column<decimal>(type: "numeric(19,2)", precision: 19, scale: 2, nullable: false),
                RedeemedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogCouponRedemptions", x => x.Id);
                table.CheckConstraint("CK_CatalogCouponRedemptions_Discount", "\"DiscountAmount\" > 0");
                table.ForeignKey(
                    name: "FK_CatalogCouponRedemptions_CatalogDiscountCoupons_CouponId",
                    column: x => x.CouponId,
                    principalTable: "CatalogDiscountCoupons",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CatalogCouponRedemptions_TenantPlanOrders_OrderId",
                    column: x => x.OrderId,
                    principalTable: "TenantPlanOrders",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_CatalogCouponRedemptions_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "TenantSubscriptions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceOrderId = table.Column<Guid>(type: "uuid", nullable: true),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                StartsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                EndsAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ActivatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                CancelledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true),
                LastModifiedBy = table.Column<Guid>(type: "uuid", nullable: true),
                LastModifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastModifiedByIp = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TenantSubscriptions", x => x.Id);
                table.CheckConstraint("CK_TenantSubscriptions_Activation", "\"Status\" <> 'Active' OR (\"SourceOrderId\" IS NOT NULL AND \"ActivatedAtUtc\" IS NOT NULL)");
                table.CheckConstraint("CK_TenantSubscriptions_Period", "\"EndsAtUtc\" > \"StartsAtUtc\"");
                table.CheckConstraint("CK_TenantSubscriptions_Status", "\"Status\" IN ('Pending','Active','Expired','Cancelled')");
                table.ForeignKey(
                    name: "FK_TenantSubscriptions_CatalogPlanVersions_PlanVersionId",
                    column: x => x.PlanVersionId,
                    principalTable: "CatalogPlanVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_TenantSubscriptions_TenantPlanOrders_SourceOrderId",
                    column: x => x.SourceOrderId,
                    principalTable: "TenantPlanOrders",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_TenantSubscriptions_Tenants_TenantId",
                    column: x => x.TenantId,
                    principalTable: "Tenants",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ApiResource_Key_Unique",
            table: "ApiResources",
            column: "Key",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ApiResources_CreatedAt",
            table: "ApiResources",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_ApiResources_ResourceId",
            table: "ApiResources",
            column: "ResourceId");

        migrationBuilder.CreateIndex(
            name: "IX_Resource_ApiResource_Method_Route",
            table: "ApiResources",
            columns: new[] { "ResourceId", "HttpMethod", "RouteTemplate" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Branches_CreatedAt",
            table: "Branches",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Branches_TenantId_IsMain",
            table: "Branches",
            columns: new[] { "TenantId", "IsMain" },
            unique: true,
            filter: "\"IsMain\" = TRUE");

        migrationBuilder.CreateIndex(
            name: "IX_BusinessProfiles_CreatedAt",
            table: "BusinessProfiles",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_BusinessProfiles_TenantId",
            table: "BusinessProfiles",
            column: "TenantId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogCapabilityDefinitions_Code",
            table: "CatalogCapabilityDefinitions",
            column: "Code",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogCapabilityDefinitions_CreatedAt",
            table: "CatalogCapabilityDefinitions",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogCapabilityDefinitions_ModuleId",
            table: "CatalogCapabilityDefinitions",
            column: "ModuleId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogCapabilityDefinitions_ResourceId",
            table: "CatalogCapabilityDefinitions",
            column: "ResourceId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogCouponRedemptions_CouponId_TenantId_RedeemedAtUtc",
            table: "CatalogCouponRedemptions",
            columns: new[] { "CouponId", "TenantId", "RedeemedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_CatalogCouponRedemptions_CreatedAt",
            table: "CatalogCouponRedemptions",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogCouponRedemptions_OrderId",
            table: "CatalogCouponRedemptions",
            column: "OrderId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogCouponRedemptions_TenantId",
            table: "CatalogCouponRedemptions",
            column: "TenantId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogDiscountCoupons_CodeHash",
            table: "CatalogDiscountCoupons",
            column: "CodeHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogDiscountCoupons_CreatedAt",
            table: "CatalogDiscountCoupons",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogDiscountCoupons_IsActive_StartsAtUtc_EndsAtUtc",
            table: "CatalogDiscountCoupons",
            columns: new[] { "IsActive", "StartsAtUtc", "EndsAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_CatalogDiscountCoupons_PlanVersionId",
            table: "CatalogDiscountCoupons",
            column: "PlanVersionId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanDisplayItems_CapabilityDefinitionId",
            table: "CatalogPlanDisplayItems",
            column: "CapabilityDefinitionId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanDisplayItems_CreatedAt",
            table: "CatalogPlanDisplayItems",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanDisplayItems_ModuleId",
            table: "CatalogPlanDisplayItems",
            column: "ModuleId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanDisplayItems_PlanVersionId_SortOrder",
            table: "CatalogPlanDisplayItems",
            columns: new[] { "PlanVersionId", "SortOrder" });

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanPriceOffers_CreatedAt",
            table: "CatalogPlanPriceOffers",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanPriceOffers_PlanVersionId_BillingCycle_Currency",
            table: "CatalogPlanPriceOffers",
            columns: new[] { "PlanVersionId", "BillingCycle", "Currency" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlans_Code",
            table: "CatalogPlans",
            column: "Code",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlans_CreatedAt",
            table: "CatalogPlans",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlans_ParentPlanId",
            table: "CatalogPlans",
            column: "ParentPlanId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersionCapabilityValues_CapabilityDefinitionId",
            table: "CatalogPlanVersionCapabilityValues",
            column: "CapabilityDefinitionId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersionCapabilityValues_CreatedAt",
            table: "CatalogPlanVersionCapabilityValues",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersionCapabilityValues_PlanVersionId_Capability~",
            table: "CatalogPlanVersionCapabilityValues",
            columns: new[] { "PlanVersionId", "CapabilityDefinitionId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersionModules_CreatedAt",
            table: "CatalogPlanVersionModules",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersionModules_ModuleId",
            table: "CatalogPlanVersionModules",
            column: "ModuleId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersionModules_PlanVersionId_ModuleId",
            table: "CatalogPlanVersionModules",
            columns: new[] { "PlanVersionId", "ModuleId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersions_CreatedAt",
            table: "CatalogPlanVersions",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersions_ParentPlanVersionId",
            table: "CatalogPlanVersions",
            column: "ParentPlanVersionId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersions_PlanId_VersionNumber",
            table: "CatalogPlanVersions",
            columns: new[] { "PlanId", "VersionNumber" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogPlanVersions_Status_DisplayOrder",
            table: "CatalogPlanVersions",
            columns: new[] { "Status", "DisplayOrder" });

        migrationBuilder.CreateIndex(
            name: "IX_GroupRoles_CreatedAt",
            table: "GroupRoles",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_GroupRoles_GroupId",
            table: "GroupRoles",
            column: "GroupId");

        migrationBuilder.CreateIndex(
            name: "IX_GroupRoles_RoleId",
            table: "GroupRoles",
            column: "RoleId");

        migrationBuilder.CreateIndex(
            name: "IX_GroupRoles_TenantId_GroupId_RoleId",
            table: "GroupRoles",
            columns: new[] { "TenantId", "GroupId", "RoleId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Groups_CreatedAt",
            table: "Groups",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Groups_TenantId_NormalizedName",
            table: "Groups",
            columns: new[] { "TenantId", "NormalizedName" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_MenuCategories_CreatedAt",
            table: "MenuCategories",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_MenuCategories_IsActive",
            table: "MenuCategories",
            column: "IsActive");

        migrationBuilder.CreateIndex(
            name: "IX_Menus_CategoryId",
            table: "Menus",
            column: "CategoryId");

        migrationBuilder.CreateIndex(
            name: "IX_Menus_CreatedAt",
            table: "Menus",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Menus_IsActive",
            table: "Menus",
            column: "IsActive");

        migrationBuilder.CreateIndex(
            name: "IX_Menus_IsHidden",
            table: "Menus",
            column: "IsHidden");

        migrationBuilder.CreateIndex(
            name: "IX_Menus_ParentId",
            table: "Menus",
            column: "ParentId");

        migrationBuilder.CreateIndex(
            name: "IX_Menus_PermissionId",
            table: "Menus",
            column: "PermissionId");

        migrationBuilder.CreateIndex(
            name: "IX_Modules_Code",
            table: "Modules",
            column: "Code",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Modules_CreatedAt",
            table: "Modules",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Modules_IsActive",
            table: "Modules",
            column: "IsActive");

        migrationBuilder.CreateIndex(
            name: "IX_Modules_SortOrder",
            table: "Modules",
            column: "SortOrder");

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictApplications_ClientId",
            table: "OpenIddictApplications",
            column: "ClientId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictAuthorizations_ApplicationId_Status_Subject_Type",
            table: "OpenIddictAuthorizations",
            columns: new[] { "ApplicationId", "Status", "Subject", "Type" });

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictScopes_Name",
            table: "OpenIddictScopes",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictTokens_ApplicationId_Status_Subject_Type",
            table: "OpenIddictTokens",
            columns: new[] { "ApplicationId", "Status", "Subject", "Type" });

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictTokens_AuthorizationId",
            table: "OpenIddictTokens",
            column: "AuthorizationId");

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictTokens_ReferenceId",
            table: "OpenIddictTokens",
            column: "ReferenceId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PermissionApiResources_ApiResourceId",
            table: "PermissionApiResources",
            column: "ApiResourceId");

        migrationBuilder.CreateIndex(
            name: "IX_PermissionApiResources_CreatedAt",
            table: "PermissionApiResources",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_PermissionApiResources_PermissionId",
            table: "PermissionApiResources",
            column: "PermissionId");

        migrationBuilder.CreateIndex(
            name: "IX_Permissions_CreatedAt",
            table: "Permissions",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Permissions_ResourceId",
            table: "Permissions",
            column: "ResourceId");

        migrationBuilder.CreateIndex(
            name: "IX_PermissionUiResources_CreatedAt",
            table: "PermissionUiResources",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_PermissionUiResources_PermissionId",
            table: "PermissionUiResources",
            column: "PermissionId");

        migrationBuilder.CreateIndex(
            name: "IX_PermissionUiResources_UiResourceId",
            table: "PermissionUiResources",
            column: "UiResourceId");

        migrationBuilder.CreateIndex(
            name: "IX_Resources_CreatedAt",
            table: "Resources",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Resources_ModuleId_Code",
            table: "Resources",
            columns: new[] { "ModuleId", "Code" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Resources_ModuleId_IsActive_SortOrder",
            table: "Resources",
            columns: new[] { "ModuleId", "IsActive", "SortOrder" });

        migrationBuilder.CreateIndex(
            name: "IX_RolePermissions_CreatedAt",
            table: "RolePermissions",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_RolePermissions_PermissionId",
            table: "RolePermissions",
            column: "PermissionId");

        migrationBuilder.CreateIndex(
            name: "IX_RolePermissions_RoleId",
            table: "RolePermissions",
            column: "RoleId");

        migrationBuilder.CreateIndex(
            name: "IX_RolePermissions_TenantId_RoleId_PermissionId",
            table: "RolePermissions",
            columns: new[] { "TenantId", "RoleId", "PermissionId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Roles_CreatedAt",
            table: "Roles",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Roles_TenantId_NormalizedName",
            table: "Roles",
            columns: new[] { "TenantId", "NormalizedName" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_TenantClosures_AncestorTenantId_Depth",
            table: "TenantClosures",
            columns: new[] { "AncestorTenantId", "Depth" });

        migrationBuilder.CreateIndex(
            name: "IX_TenantClosures_DescendantTenantId",
            table: "TenantClosures",
            column: "DescendantTenantId");

        migrationBuilder.CreateIndex(
            name: "IX_TenantModules_CreatedAt",
            table: "TenantModules",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_TenantModules_ModuleId",
            table: "TenantModules",
            column: "ModuleId");

        migrationBuilder.CreateIndex(
            name: "IX_TenantModules_TenantId_ModuleId",
            table: "TenantModules",
            columns: new[] { "TenantId", "ModuleId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_TenantPlanOrders_CouponId",
            table: "TenantPlanOrders",
            column: "CouponId");

        migrationBuilder.CreateIndex(
            name: "IX_TenantPlanOrders_CreatedAt",
            table: "TenantPlanOrders",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_TenantPlanOrders_PlanVersionId",
            table: "TenantPlanOrders",
            column: "PlanVersionId");

        migrationBuilder.CreateIndex(
            name: "IX_TenantPlanOrders_TenantId_IdempotencyKey",
            table: "TenantPlanOrders",
            columns: new[] { "TenantId", "IdempotencyKey" },
            unique: true,
            filter: "\"IdempotencyKey\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_TenantPlanOrders_TenantId_Status_SettledAtUtc",
            table: "TenantPlanOrders",
            columns: new[] { "TenantId", "Status", "SettledAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_Tenants_CreatedAt",
            table: "Tenants",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Tenants_ParentId",
            table: "Tenants",
            column: "ParentId");

        migrationBuilder.CreateIndex(
            name: "IX_Tenants_Slug",
            table: "Tenants",
            column: "Slug",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_TenantSubscriptions_CreatedAt",
            table: "TenantSubscriptions",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_TenantSubscriptions_PlanVersionId",
            table: "TenantSubscriptions",
            column: "PlanVersionId");

        migrationBuilder.CreateIndex(
            name: "IX_TenantSubscriptions_SourceOrderId",
            table: "TenantSubscriptions",
            column: "SourceOrderId",
            unique: true,
            filter: "\"SourceOrderId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_TenantSubscriptions_TenantId_Status_EndsAtUtc",
            table: "TenantSubscriptions",
            columns: new[] { "TenantId", "Status", "EndsAtUtc" });

        migrationBuilder.CreateIndex(
            name: "UX_TenantSubscriptions_OneActive",
            table: "TenantSubscriptions",
            column: "TenantId",
            unique: true,
            filter: "\"Status\" = 'Active'");

        migrationBuilder.CreateIndex(
            name: "IX_UiResources_CreatedAt",
            table: "UiResources",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_UiResources_ResourceId",
            table: "UiResources",
            column: "ResourceId");

        migrationBuilder.CreateIndex(
            name: "IX_UserGroups_CreatedAt",
            table: "UserGroups",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_UserGroups_GroupId",
            table: "UserGroups",
            column: "GroupId");

        migrationBuilder.CreateIndex(
            name: "IX_UserGroups_TenantId_UserId_GroupId",
            table: "UserGroups",
            columns: new[] { "TenantId", "UserId", "GroupId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_UserGroups_UserId",
            table: "UserGroups",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_UserPermissions_CreatedAt",
            table: "UserPermissions",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_UserPermissions_PermissionId",
            table: "UserPermissions",
            column: "PermissionId");

        migrationBuilder.CreateIndex(
            name: "IX_UserPermissions_TenantId_UserId_PermissionId",
            table: "UserPermissions",
            columns: new[] { "TenantId", "UserId", "PermissionId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_UserPermissions_UserId",
            table: "UserPermissions",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_UserRoles_CreatedAt",
            table: "UserRoles",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_UserRoles_RoleId",
            table: "UserRoles",
            column: "RoleId");

        migrationBuilder.CreateIndex(
            name: "IX_UserRoles_TenantId_UserId_RoleId",
            table: "UserRoles",
            columns: new[] { "TenantId", "UserId", "RoleId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_UserRoles_UserId",
            table: "UserRoles",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_Users_CreatedAt",
            table: "Users",
            column: "CreatedAt",
            descending: new bool[0]);

        migrationBuilder.CreateIndex(
            name: "IX_Users_TenantId_NormalizedEmail",
            table: "Users",
            columns: new[] { "TenantId", "NormalizedEmail" },
            unique: true,
            filter: "\"TenantId\" IS NOT NULL AND \"NormalizedEmail\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Users_TenantId_NormalizedUserName",
            table: "Users",
            columns: new[] { "TenantId", "NormalizedUserName" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_UserTenantAccess_TenantId",
            table: "UserTenantAccess",
            column: "TenantId");

        migrationBuilder.CreateIndex(
            name: "IX_UserTenantAccess_UserId",
            table: "UserTenantAccess",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_UserTenantAccess_UserId_ExpiresAt",
            table: "UserTenantAccess",
            columns: new[] { "UserId", "ExpiresAt" });

        migrationBuilder.CreateIndex(
            name: "UX_UserTenantAccess_UserId_TenantId",
            table: "UserTenantAccess",
            columns: new[] { "UserId", "TenantId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Branches");

        migrationBuilder.DropTable(
            name: "BusinessProfiles");

        migrationBuilder.DropTable(
            name: "CatalogCouponRedemptions");

        migrationBuilder.DropTable(
            name: "CatalogPlanDisplayItems");

        migrationBuilder.DropTable(
            name: "CatalogPlanPriceOffers");

        migrationBuilder.DropTable(
            name: "CatalogPlanVersionCapabilityValues");

        migrationBuilder.DropTable(
            name: "CatalogPlanVersionModules");

        migrationBuilder.DropTable(
            name: "GroupRoles");

        migrationBuilder.DropTable(
            name: "Menus");

        migrationBuilder.DropTable(
            name: "OpenIddictScopes");

        migrationBuilder.DropTable(
            name: "OpenIddictTokens");

        migrationBuilder.DropTable(
            name: "PermissionApiResources");

        migrationBuilder.DropTable(
            name: "PermissionUiResources");

        migrationBuilder.DropTable(
            name: "RolePermissions");

        migrationBuilder.DropTable(
            name: "TenantClosures");

        migrationBuilder.DropTable(
            name: "TenantModules");

        migrationBuilder.DropTable(
            name: "TenantSubscriptions");

        migrationBuilder.DropTable(
            name: "UserGroups");

        migrationBuilder.DropTable(
            name: "UserPermissions");

        migrationBuilder.DropTable(
            name: "UserRoles");

        migrationBuilder.DropTable(
            name: "UserTenantAccess");

        migrationBuilder.DropTable(
            name: "CatalogCapabilityDefinitions");

        migrationBuilder.DropTable(
            name: "MenuCategories");

        migrationBuilder.DropTable(
            name: "OpenIddictAuthorizations");

        migrationBuilder.DropTable(
            name: "ApiResources");

        migrationBuilder.DropTable(
            name: "UiResources");

        migrationBuilder.DropTable(
            name: "TenantPlanOrders");

        migrationBuilder.DropTable(
            name: "Groups");

        migrationBuilder.DropTable(
            name: "Permissions");

        migrationBuilder.DropTable(
            name: "Roles");

        migrationBuilder.DropTable(
            name: "Users");

        migrationBuilder.DropTable(
            name: "OpenIddictApplications");

        migrationBuilder.DropTable(
            name: "CatalogDiscountCoupons");

        migrationBuilder.DropTable(
            name: "Resources");

        migrationBuilder.DropTable(
            name: "Tenants");

        migrationBuilder.DropTable(
            name: "CatalogPlanVersions");

        migrationBuilder.DropTable(
            name: "Modules");

        migrationBuilder.DropTable(
            name: "CatalogPlans");
    }
}
