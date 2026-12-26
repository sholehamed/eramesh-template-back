# Dual database provider contract: SQL Server + PostgreSQL

Status: required specification; PostgreSQL parity is NOT implemented or certified by this document.

## Starting evidence and boundaries

At the original template-back main baseline (a9e2a9b8), Directory.Packages.props includes Npgsql but shared AddBaseInfrastructureServices uses UseSqlServer and SqlConnection; FileStorage selects Hangfire.SqlServer; Web/Bff contains SqlServerBffAtomicTicketStore, SqlServerBffSessionCleanup and explicit SQL schema; Identity PublicSignup handles SqlException duplicates; Identity and FileStorage have existing SQL Server migrations. Existing tests include SQL Server-specific test projects and provider-sensitive tracing. Replace individual provider dependencies at infrastructure boundaries, not in every command/endpoint. Inspect exact current code before editing; this is a targeted starting inventory, not an exhaustive audit.

## Contract

- One API/DTO/validation/security/tenant/branch/payment/file/job/session contract and common domain model; two providers are selectable at startup per installation, not simultaneously in a tenant's transaction. No per-request provider selection and no automatic fallback to the other DB.
- Proposed logical settings Database:Provider=SqlServer|PostgreSql, named ConnectionStrings entries and separate migration credentials. Determine exact key names during F02; support existing config migration deliberately. Reject unsupported/missing/mismatched provider or credentials. Public runtime settings never contain DB secret.
- Keep existing modules and Infrastructure.Shared/AddBaseInfrastructureServices. Add provider infrastructure registration/adapters and provider-capability interfaces only when multiple code paths really need them. No duplicate domain entities/handlers/API/service layers. Provider-specific SQL belongs in explicitly named adapter/migration/test code, not controllers or arbitrary shared domain methods.
- EF Core and actual providers must use mutually compatible supported versions, matching major when required; pin supported SDK/plugin versions. Verify Npgsql, SQL Server, OpenIddict, Hangfire storage and SQL tracing packages against official docs before selection. No fake certification based on successful package restore. Retain AutoMapper, including existing IQueryable projection; map only intended fields.
- Support clean install and defined upgrades from existing supported SQL Server versions; PostgreSQL receives its own current initial schema and increment history. Migrating LIVE data between providers is a separate export/import/cutover project, not implied by dual-provider support. Do not erase existing migrations or data without approved migration plan.
- Same functional outcomes, API status/error codes, permission checks, transactions, durability, quota/concurrency and user-visible behavior. Provider internals and measured performance can differ; establish performance acceptance after shared workload measurement. No silent feature degradation on either DB.

## Work items and invariants

| Concern | Implementation and acceptance |
|---|---|
| Connection/config | Central provider selection, correct ADO.NET connection factory for Dapper/raw SQL, pooled lifetimes and transient retry policy. Log provider/version only, never secrets. Verify context and independent migrations select correct provider; separate elevated migration account. |
| DbContexts | Inventory Identity, FileStorage, other product/shared contexts and OpenIddict mapping; same domain shape, constraints, indexes and tenant/audit interceptor behavior. Do not join provider-dependent data contexts in ways that break transaction semantics. |
| Migrations | Separate provider-specific migration sets, snapshots and history per context/provider; design-time factories select provider explicitly; no reuse of incompatible SQL Server DDL. Keep ID/time mapping and history upgrade compatibility; review generated SQL and schema diff for every feature. Both database scripts verified by clean and supported upgrade tests. |
| Data representation | GUID/StructuredGuidV7 stable identity and ordering semantics, UTC timestamp transport and precision, date-only/time-only, decimal currency precision and rounding, enum/string/nullable, byte arrays/large fields, bool, text length/defaults and database-generated fields. Validate actual EF mappings and serialization. |
| Comparisons/search | SQL Server collation vs PostgreSQL case/accent rules; define explicit normalization and search behavior for usernames, slugs, roles, duplicate detection and Persian/English names. Add tests for case, diacritics, whitespace/Farsi variants where specified, escaping LIKE wildcards, null sort and stable paging tie-breaker. No default provider behavior as implicit business rule. |
| Query translation | PageFilter/PagedList/LookupDto, AsNoTracking, joins/aggregates, Any/Contains, null handling, enums, AutoMapper ProjectTo, query filters, pagination/count and server-side evaluation. Verify result data and deterministic ordering on both; never materialize unbounded data merely to bypass translation. |
| Writes/conflicts | Unique PK/index/FK constraints and cascade/restrict behavior, explicit transaction boundaries, retries, duplicate key/deadlock/serialization/concurrency error translation to same contract; use atomic compare-and-set/conditional updates as needed. Do not rely on provider-specific exception types in generic endpoint logic. |
| Tenancy/authorization | Global query filters plus validated write scope and effective permissions; no cross-tenant read/write even through guessed IDs or privileged paths. Verify all branches/roles/groups/resource and menu paths and audit data with two tenants. |
| Seed/audit | Core/system bootstrap via trusted scope (not general HTTP bypass), stable IDs and rerunnable order. Separate dev/sample seed, no known production admin password. Audit created/modified and domain event interceptors function outside HTTP context without fabricated identity; service/system actor policy documented. |
| BFF store | Keep IBffAtomicTicketStore/IBffAccountSessionRevoker and existing distributed ticket store contract. Implement/choose PostgreSQL adapter for schema, protected opaque ticket, subject ownership, revocation, CAS/renewal, absolute expiry, cleanup and concurrent lock semantics equivalent to SQL Server. Postgres cannot use memory fallback for multi-host durable store. |
| BFF cleanup & schema | Provider-specific indexed batch cleanup, retention invariants, migration of legacy ownership and safe revoke, separate maintenance privilege; no deletion of valid/recent tickets. Migration checked against production schema, not just model. |
| Background jobs | Select compatible provider-specific Hangfire storage implementation with explicit dependency review; prove storage, scheduling, retries, concurrency/locking, job visibility, restart durability and cleanup. If provider implementation unavailable or cannot satisfy required behavior, block parity/seek approved design rather than silently using SQL Server or disabling functionality. |
| Raw SQL/Dapper/observability | Inventory SqlConnection/SqlCommand, provider-specific quoted identifiers, T-SQL functions/collations, identity/sequence, locking hints/UPDLOCK/transactions, SELECT TOP/OFFSET and migration scripts. Parameterize all values and allowlist dynamic identifiers. Use provider adapter or equivalent EF where valid. Preserve SQL tracing/transaction correlation and redact sensitive parameters and connection info. |
| FileStorage | Upload metadata/entity relationships, byte/stream storage, authorized preview, jobs and atomic updates, cleanup, volume/object storage behavior independent from DB. Test media validation/size and cross-tenant denial. |
| Billing | Published version immutable, discount/code redemption unique, atomic usage increments, simultaneous order/activation and no duplicate license; transaction rollback and audit parity. Test precision, expiration/UTC and retry/replay. |

## Mandatory test architecture

One shared provider-parameterized behavior suite with identical fixtures and assertions. Keep SQL Server adapter-specific tests and add counterpart PostgreSQL adapter tests where SQL differs. Preserve fast in-memory/SQLite/unit tests only for appropriate pure behavior; they cannot certify a relational provider. Each real provider uses a clean isolated temporary database/container or dedicated synthetic schema, pinned image version and actual EF provider. Do not use Skip as a green signal for the other provider; missing connection/extension in a parity job fails that job. Seed data must be synthetic. Run against exact same commit with separate names, results and artifacts.

| Suite | Unit/fast | MSSQL real | PG real |
|---|---|---|---|
| Mapping, validation, CQRS, DTO | required | query projection | query projection |
| Migration/schema, core/sample seed | supplemental | required | required |
| Tenant filters/read/write/authorization, audit | supplemental | required | required |
| CRUD/paging/lookup/filter/sort/unique semantics | supplemental | required | required |
| Authentication/OpenIddict/BFF session & persistence | supplemental | required | required |
| Commercial quota/order/payment/coupon races | supplemental | required | required |
| FileStorage + Hangfire durable storage/jobs | supplemental | required | required |
| Raw SQL/Dapper, trace, provider adapters | supplemental | required | required |
| Backup/restore + rollback drill | not sufficient | required | required |
| Production-mode deployed E2E | not sufficient | required | required |

Negative/race tests: two independent hosts/contexts with conflicting writes; duplicate account/slug/code and normalized values, cross-tenant forged resource, stale update, simultaneous quota/payment, failed transaction rolls back all side effects, BFF revoke vs late renew never resurrects active session, expiry/cleanup retains valid session; DB outage fails safely; retries do not duplicate side effects. Run real HTTPS browser journey for each deployed configuration (see DEPLOYMENT-AND-ACCEPTANCE.md).

Every new persistence-related PR includes migration impact for both providers, test matrix and exact results. If a provider-specific adapter is needed, implement and test both in that milestone, even if split into linked PRs; no merge/promotion that makes a previously supported provider regress. Initial F00 baseline can document the existing PostgreSQL gap, then F02 closes it. No provider-complete label until all exit gates apply.

## Migration & release evidence

- Provider names/versions and actual package versions:
- Backend SHA and CI URLs per provider:
- Applied migration IDs, schema constraints comparison:
- Core seed repeat result and sample seed isolation:
- Behavior test counts/passed/failed:
- Concurrency and negative tests:
- BFF and jobs persistence/restart:
- Approved supported upgrade path tested:
- Snapshot/backup restore and rollback drill:
- Deployed exact revision, HTTPS smoke results:
- Known provider-internal differences (only if contract unchanged):
- Remaining blockers/reviewer:

No field is implicitly PASSED.
