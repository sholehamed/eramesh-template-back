using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.System.Identity.Migrations.PostgreSql.Migrations;

/// <summary>PostgreSQL DML guards for published catalog snapshots and SQL-owned usage ledger.</summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261226212508_IdentityCommercialGuards")]
public sealed class IdentityCommercialGuards : Migration
{
    private static readonly string[] VersionChildren =
    [
        "CatalogPlanVersionModules",
        "CatalogPlanVersionCapabilityValues",
        "CatalogPlanPriceOffers",
        "CatalogPlanDisplayItems"
    ];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION eramesh_catalog_guard_version() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    IF NEW."Status" <> 'Draft' THEN
                        RAISE EXCEPTION 'Catalog version must be inserted as Draft.' USING ERRCODE = 'P0001';
                    END IF;
                    RETURN NEW;
                END IF;

                IF OLD."Status" IN ('Published', 'Retired') THEN
                    RAISE EXCEPTION 'Published/retired catalog version is immutable.' USING ERRCODE = 'P0001';
                END IF;
                IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;

                IF OLD."Status" = 'Draft' AND
                   (NEW."Status" NOT IN ('Draft', 'Published') OR
                    (NEW."Status" = 'Published' AND
                     (NEW."PublishedAtUtc" IS NULL OR char_length(rtrim(coalesce(NEW."ContentFingerprint", ''))) <> 64))) THEN
                    RAISE EXCEPTION 'Invalid Draft publication transition.' USING ERRCODE = 'P0001';
                END IF;

                IF NEW."Status" = 'Published' THEN
                    -- Serialize publication against changes to the owning plan.
                    PERFORM 1 FROM "CatalogPlans" WHERE "Id" = NEW."PlanId" FOR UPDATE;
                END IF;
                RETURN NEW;
            END;
            $$;

            CREATE FUNCTION eramesh_catalog_guard_plan() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                -- A row update/delete locks the plan before this guard. Under
                -- repeatable read, a stale snapshot could miss a newly published
                -- version, so use read committed or serializable for this write.
                IF current_setting('transaction_isolation') = 'repeatable read' THEN
                    RAISE EXCEPTION 'Catalog identity writes require read committed or serializable isolation.' USING ERRCODE = 'P0001';
                END IF;
                IF EXISTS (SELECT 1 FROM "CatalogPlanVersions"
                    WHERE "PlanId" = OLD."Id" AND "Status" IN ('Published', 'Retired')) THEN
                    RAISE EXCEPTION 'Plan identity with a published revision is immutable.' USING ERRCODE = 'P0001';
                END IF;
                IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
                RETURN NEW;
            END;
            $$;

            CREATE FUNCTION eramesh_catalog_guard_child() RETURNS trigger LANGUAGE plpgsql AS $$
            DECLARE
                old_version uuid;
                new_version uuid;
                version_row record;
            BEGIN
                IF TG_OP <> 'INSERT' THEN old_version := OLD."PlanVersionId"; END IF;
                IF TG_OP <> 'DELETE' THEN new_version := NEW."PlanVersionId"; END IF;
                -- Check both owners, locking in deterministic order. This
                -- serializes children with publication; a failed row rejects
                -- the entire multi-row statement.
                FOR version_row IN
                    SELECT "Status" FROM "CatalogPlanVersions"
                    WHERE "Id" IN (old_version, new_version)
                    ORDER BY "Id" FOR UPDATE
                LOOP
                    IF version_row."Status" IN ('Published', 'Retired') THEN
                        RAISE EXCEPTION 'Published/retired catalog child is immutable.' USING ERRCODE = 'P0001';
                    END IF;
                END LOOP;
                IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
                RETURN NEW;
            END;
            $$;

            CREATE TRIGGER "TR_CatalogPlanVersions_Immutable"
                BEFORE INSERT OR UPDATE OR DELETE ON "CatalogPlanVersions"
                FOR EACH ROW EXECUTE FUNCTION eramesh_catalog_guard_version();
            CREATE TRIGGER "TR_CatalogPlans_ImmutablePublishedIdentity"
                BEFORE UPDATE OR DELETE ON "CatalogPlans"
                FOR EACH ROW EXECUTE FUNCTION eramesh_catalog_guard_plan();
            """);

        foreach (var table in VersionChildren)
            migrationBuilder.Sql($"""
                CREATE TRIGGER "TR_CatalogChild_Immutable"
                    BEFORE INSERT OR UPDATE OR DELETE ON "{table}"
                    FOR EACH ROW EXECUTE FUNCTION eramesh_catalog_guard_child();
                """);

        // RowVersion is PostgreSQL's native xmin, as in the EF-backed module.
        migrationBuilder.Sql("""
            CREATE TABLE "TenantUsageBalances"
            (
                "TenantId" uuid NOT NULL,
                "CapabilityCode" varchar(150) NOT NULL,
                "PeriodStartUtc" timestamp with time zone NOT NULL,
                "PeriodEndUtc" timestamp with time zone NOT NULL,
                "ConsumedUnits" bigint NOT NULL DEFAULT 0,
                "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                CONSTRAINT "PK_TenantUsageBalances" PRIMARY KEY ("TenantId", "CapabilityCode", "PeriodStartUtc"),
                CONSTRAINT "FK_TenantUsageBalances_Tenants" FOREIGN KEY ("TenantId") REFERENCES "Tenants"("Id"),
                CONSTRAINT "CK_TenantUsageBalances_Units" CHECK ("ConsumedUnits" >= 0),
                CONSTRAINT "CK_TenantUsageBalances_Period" CHECK ("PeriodEndUtc" > "PeriodStartUtc"),
                CONSTRAINT "CK_TenantUsageBalances_Code" CHECK (char_length(rtrim("CapabilityCode")) > 0)
            );

            CREATE TABLE "TenantUsageEvents"
            (
                "Id" uuid NOT NULL DEFAULT gen_random_uuid(),
                "TenantId" uuid NOT NULL,
                "CapabilityCode" varchar(150) NOT NULL,
                "PeriodStartUtc" timestamp with time zone NOT NULL,
                "OperationKey" varchar(128) NOT NULL,
                "EventKind" varchar(12) NOT NULL,
                "Units" bigint NOT NULL,
                "ActorUserId" uuid NOT NULL,
                "RecordedAtUtc" timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
                CONSTRAINT "PK_TenantUsageEvents" PRIMARY KEY ("Id"),
                CONSTRAINT "FK_TenantUsageEvents_Balance" FOREIGN KEY ("TenantId", "CapabilityCode", "PeriodStartUtc")
                    REFERENCES "TenantUsageBalances"("TenantId", "CapabilityCode", "PeriodStartUtc"),
                CONSTRAINT "CK_TenantUsageEvents_Kind" CHECK ("EventKind" IN ('Consume', 'Reverse')),
                CONSTRAINT "CK_TenantUsageEvents_Units" CHECK ("Units" > 0),
                CONSTRAINT "CK_TenantUsageEvents_Key" CHECK (char_length(rtrim("OperationKey")) >= 8),
                CONSTRAINT "UX_TenantUsageEvents_OperationKind" UNIQUE
                    ("TenantId", "CapabilityCode", "PeriodStartUtc", "OperationKey", "EventKind")
            );
            CREATE INDEX "IX_TenantUsageEvents_TenantPeriod" ON "TenantUsageEvents"
                ("TenantId", "CapabilityCode", "PeriodStartUtc", "RecordedAtUtc");
            CREATE TRIGGER "TR_TenantUsageEvents_AppendOnly"
                AFTER UPDATE OR DELETE ON "TenantUsageEvents"
                FOR EACH STATEMENT EXECUTE FUNCTION eramesh_identity_reject_audit_mutation();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            LOCK TABLE "TenantUsageEvents", "TenantUsageBalances", "CatalogPlanVersions", "CatalogPlans" IN ACCESS EXCLUSIVE MODE;
            DO $$ BEGIN
                IF EXISTS (SELECT 1 FROM "TenantUsageEvents")
                    OR EXISTS (SELECT 1 FROM "TenantUsageBalances") THEN
                    RAISE EXCEPTION 'Usage retention must be reviewed before rollback.';
                END IF;
                IF EXISTS (SELECT 1 FROM "CatalogPlanVersions" WHERE "Status" IN ('Published', 'Retired')) THEN
                    RAISE EXCEPTION 'Published catalog retention must be reviewed before rollback.';
                END IF;
            END $$;
            DROP TABLE "TenantUsageEvents";
            DROP TABLE "TenantUsageBalances";
            """);
        foreach (var table in VersionChildren)
            migrationBuilder.Sql($"DROP TRIGGER \"TR_CatalogChild_Immutable\" ON \"{table}\";");
        migrationBuilder.Sql("""
            DROP TRIGGER "TR_CatalogPlans_ImmutablePublishedIdentity" ON "CatalogPlans";
            DROP TRIGGER "TR_CatalogPlanVersions_Immutable" ON "CatalogPlanVersions";
            DROP FUNCTION eramesh_catalog_guard_child();
            DROP FUNCTION eramesh_catalog_guard_plan();
            DROP FUNCTION eramesh_catalog_guard_version();
            """);
    }
}
