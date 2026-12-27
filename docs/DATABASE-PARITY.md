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

## F02.01 increment — centralized configuration (SQL Server path)

Use `Database__Provider=SqlServer` and `ConnectionStrings__Application` (normal SQL Server syntax, server and database required). Existing installations without the provider key may continue the historical `DataBaseServer`, `DBNAME`, `DataBaseUsername`, `DataBasePassword` values; the named connection takes precedence when present. Explicit provider requires named configuration. Legacy settings preserve the historical MARS and TrustServerCertificate=True flags, including for development; migrate to named strings with certificate validation for production. No credentials in configuration samples, logs, public product metadata or exceptions. The database is selected per installation, not tenant/request.

Infrastructure.Shared/Persistence/DatabaseConfiguration is the shared source of connection selection and EF configuration for Identity and FileStorage, Dapper's IDbConnection and Hangfire SQL storage. Both design-time factories read the same environment variables or named connection, no hardcoded DB catalog; Identity includes the existing OpenIddict model configuration and a fresh tenant context. Existing per-context migration history names remain; FileStorage design-time now matches its runtime history name (mediastorage). BFF's dedicated ConnectionStrings:BffSessions remains independent intentionally, with its existing SQL adapter and schema guard.

PostgreSql is a recognized configuration value but **fails closed at startup** until compatible EF Core provider, isolated migration history, raw SQL, BFF and jobs adapters are implemented and tested. No fallback to SQL Server. The central package table currently lists Npgsql.EntityFrameworkCore.PostgreSQL 10.0.10 while EF Core/SQL Server use 11.0.1; the package is not referenced by Infrastructure.Shared. Compatible versions must be verified before wiring the provider; no version changes in this increment. Migrator is still a placeholder; a real migration/bootstrap command remains pending.

Unit tests exercise parser, precedence, legacy escaping, provider mismatch/unsupported settings, and EF/raw connection agreement without network. A disposable SQL Server integration test checks that EF and the raw connection both open the same actual database. Existing SQL Server CI and generated solution CI must continue to pass. No PostgreSQL test or parity claim yet. This change does not add schema migrations or touch the frontend/API contract. Rollback by reverting the configuration and registration changes; retain the legacy environment values until the new release is validated.

## F02.01/07 increment — real PostgreSQL infrastructure probe

Npgsql EF Core provider and driver are pinned to 11.0.0, compatible with the project's EF Core 11.0.1 according to the provider's [NuGet dependency range](https://www.nuget.org/packages/Npgsql.EntityFrameworkCore.PostgreSQL/11.0.0). Both providers now parse and validate their own named connection strings, create their matching ADO.NET connections, and configure EF Core. PostgreSQL EF configuration requires an explicit provider-specific migration assembly, with separate PostgreSQL history table suffix; it cannot silently use the existing SQL Server migrations. SQL Server storage access rejects PostgreSQL settings.

The prior F02.01 startup restriction remains at the Web host and system module registration, **not** at the underlying connection factory. PostgreSQL application startup is still unsupported until real migrations, provider-specific SQL, BFF storage and Hangfire adapters are ready. No claims of application-level parity, no changes to AutoMapper, legacy SQL behavior, or frontend. The two design-time factories still reject PostgreSQL without an explicit migration assembly; the next increment will supply it.

Foundation.Database.Tests is provider-neutral and runs on a unique disposable database created and deleted through EF Core. It uses the same assertions for EF insert/query, decimal persistence, parameterized Dapper read, transaction rollback, and duplicate unique-key rejection. It intentionally uses EnsureCreated only for the synthetic probe; it does not certify application migrations. The SQL Server job runs this suite in addition to the complete historical SQL tests; back-db-postgresql starts a real PostgreSQL 18 service and runs the same suite. Both reject non-loopback or non-administrative test database connection strings before attempting database creation. No skip on missing settings.

Run the shared test project using ERAMESH_PROVIDER_TEST_PROVIDER=SqlServer or PostgreSql and ERAMESH_PROVIDER_TEST_CONNECTION for an isolated loopback container (SQL Server master at port 1433, PostgreSQL postgres at port 5432). Do not point the suite at production. CI checks and TRX evidence pending.

## F02.02 increment — FileStorage PostgreSQL schema candidate

FileStorage is the first actual system module exercised against PostgreSQL. AppDbContext maps MediaBinary.Data to bytea on PostgreSQL only. Both Media and MediaBinary map the existing opaque eight-byte RowVersion DTO/storage contract to PostgreSQL xmin (uint converted to big-endian byte array) while SQL Server retains its existing rowversion. See [Npgsql concurrency tokens](https://www.npgsql.org/efcore/modeling/concurrency.html). xmin changes on committed transactions, not necessarily every update within the same transaction, and is provider-local; do not compare tokens across databases. The shared regression suite checks independent-context stale-write rejection and binary roundtrip on both providers; broader concurrency semantics, raw SQL writers and portability of all existing UI tokens still require review before application parity.

A separate FileStorage PostgreSQL migrations project owns its own design-time factory and will own the generated migrations and snapshot. The factory uses the existing DatabaseConfiguration with explicit PostgreSQL provider and separate history table. SQL Server migrations and runtime host remain unchanged. No EF migration code is hand-reconstructed. CI scaffolds the initial migration with pinned dotnet-ef 11.0.1, applies it twice to a disposable database, verifies no pending model changes and publishes the generated C# candidate for review. The next increment must commit these exact generated files and switch CI from scaffolding to application/drift verification. Candidate artifacts are not production release artifacts; full app runtime remains fail-closed.

Known remaining Identity model blockers: SQL Server-specific bracketed identifiers in filtered indexes and check constraints, numeric boolean expressions, unique nullable index behavior, binary concurrency mapping, raw SQL/migration-only objects and provider-specific query behavior. These must be evaluated separately; do not port T-SQL migrations as-is. No AutoMapper, API, front-end, customer DB or deployment changes.

## F02.02 follow-up — committed FileStorage baseline and Identity model candidate

FileStorage initial PostgreSQL migration `20261226211454_InitialFileStorage`, designer and snapshot were produced by the green PR #10 PostgreSQL job and are committed without manual model reconstruction. The generator applied the migration twice and reported no pending model changes. Evidence: [exact-head PR #10](https://github.com/sholehamed/eramesh-template-back/pull/10) [back-db-postgresql job](https://github.com/sholehamed/eramesh-template-back/actions/runs/52009539316/job/160808422226) (head 4d93148891ca13cc070b170116d0bd5074405995). CI now applies committed migrations and tests binary roundtrip/concurrency using actual migrated FileStorage databases on both providers.

Identity PostgreSQL model has its own design-time migration assembly. Existing code-owned check and filtered index expressions are rendered with PostgreSQL quoted identifiers and boolean comparisons only for PostgreSQL, preserving SQL Server literals and model. Existing database-managed byte-array concurrency properties use the shared xmin conversion. New shared relational regression covers the real Identity model's tenant read filter and one-main-branch unique invariant with an isolated database. CI scaffolds and applies a candidate initial Identity model migration and checks snapshot drift; the generated source must be reviewed and committed in a subsequent increment.

Important: the Identity model candidate does **not** contain SQL migration-only objects such as audit tables, immutable-plan triggers and atomic usage tables. Review all historical SQL Server DDL and implement equivalent PostgreSQL migration operations and behavior tests before certification. Existing audit entity DateTime.Now writes also require a deliberate UTC compatibility fix. Runtime PostgreSQL startup remains fail-closed. No customer deployment, AutoMapper update or frontend change.

## F02.02 follow-up — committed Identity baseline and migration-only security ledgers

The three EF-generated Identity baseline files (`20261226212505_InitialIdentity`, designer, snapshot) are copied verbatim from the [PR #11 PostgreSQL job](https://github.com/sholehamed/eramesh-template-back/pull/11) (job 160812076021, head d6c7545a0285ad835afa18100e8fcb48824f9500). The candidate was applied twice with no pending model changes. CI now applies committed migrations twice and checks drift rather than generating sources on every run. The shared Identity tests use real migrations on both providers.

The follow-up PostgreSQL migration recreates all ten SQL-owned platform/tenant/system audit ledgers with their historical columns, indexes, action constraints and final System lifecycle columns. A statement-level trigger rejects UPDATE and DELETE (including attempts bypassing EF). As on SQL Server, this is append-only DML, not tamper-evident storage; elevated DDL permissions must be restricted. PostgreSQL rollback refuses to remove populated ledgers, requiring an approved retention plan. Permission normalized-code and null-tenant normalized-email uniqueness are also enforced; normalization uses PostgreSQL upper/btrim, and full collation equivalence still requires explicit case/accent/Unicode tests. Shared tests insert synthetic entries, assert update/delete rejection and verify retained rows on both providers. This increment does not port the runtime SQL audit readers/writers, invitation/credential tables, immutable catalog guards, atomic usage tables, or BFF/jobs adapters. PostgreSQL host startup remains fail-closed; no deployment or runtime parity claim. New checks pending.

## F02.02 follow-up — migrated Identity invitation and first-login state

PR #12 (head 3f8afaa5e4ec3b7fe9e90e70c5c297e07477ac6d) passed all eight checks, including the real SQL Server and PostgreSQL migration/ledger suites. The committed Identity baseline and append-only guards are now on main.

PostgreSQL migration `20261226212507_IdentityInitialCredentials` ports the five SQL-owned tables from historical SQL Server migrations `20261109020000_tenantmemberinvitation`, `20261109030000_tenantmemberfirstlogin`, and `20261109060000_systemfirstlogin`: TenantMemberInvitations, TenantMemberTemporaryCredentials, TenantMemberFirstLoginChallenges, SystemAccountTemporaryCredentials, SystemAccountFirstLoginChallenges. Tenant/System state remains separate; existing PKs, unique token hashes, expiry checks, nonnegative failed-attempt checks, defaults, indexes and restrictive challenge-to-credential FKs are preserved. PostgreSQL uses uuid, UTC timestamp with time zone, text and bytea; explicit octet-length checks preserve the 32-byte varbinary storage bound. No plaintext secrets or new EF entities. The already-final System lifecycle action constraint is left untouched.

Rollback drops challenges before credentials and refuses to discard populated tables or System first-login audit events; perform schema downgrades only under maintenance with an approved retention plan. This additional PostgreSQL rollback protection is intentional; historical SQL Server migrations are unchanged.

The shared real-provider test applies committed migrations and verifies successful writes, expiry/attempt rejection, unique hashes, hash length bounds, FK rejection/restrict, and a competing conditional consumption update with exactly one winner and replay rejection for invitation, temporary credential and challenge rows. It identifies expected provider constraint error codes and checks persisted consumption time. The fixture is synthetic; it tests database invariants, not the existing runtime T-SQL writers, API token issuance, or password verification. Both real-provider checks must pass. Next: immutable catalog and usage tables, provider-specific runtime SQL, UTC writes, BFF, background jobs and migration/bootstrap command. PostgreSQL application startup still fails closed. No AutoMapper, frontend, customer database or deployment changes.

### PR #13 CI correction — actual binary bounds and referential error semantics

The first PR #13 real-provider run exposed two genuine differences: PostgreSQL `ON DELETE RESTRICT` returns SQLSTATE 23001 (while a missing FK on INSERT returns 23503); SQL Server accepted a 33-byte binary input against a varbinary(32) column without raising the expected error. Do not equate physical storage length with rejection of invalid input. A new incremental SQL Server migration widens the four SQL-owned hash columns to varbinary(33) with trusted DATALENGTH <= 32 checks and recreates the same unique token indexes. The effective stored limit stays 32; an oversized write reaching the database cannot silently become a valid 32-byte hash. Historical migrations remain intact. Downgrade restores legacy truncation behavior and needs explicit approval. Runtime writers must also validate the exact required hash length before parameter binding on either provider (a caller that truncates its value first cannot be detected by the database). Shared tests explicitly bind the full binary length and exercise all four bounds, expect SQL Server check error 547 / PostgreSQL 23514, and distinguish PostgreSQL restrict from missing FK errors. CI revalidation pending.
