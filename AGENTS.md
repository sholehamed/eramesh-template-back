# AGENTS.md — EraMesh Template

These instructions govern all work in this repository. Read them before edits and read the nearest scoped instructions if present. The user's explicit decisions supersede outdated examples. Inspect the actual current code; the roadmap describes the target, not already implemented status.

## Required reading and workflow

1. Read [stabilization roadmap](docs/TEMPLATE-ROADMAP.md), [delivery/acceptance](docs/DEPLOYMENT-AND-ACCEPTANCE.md), and the repository-specific guide below. Locate existing implementation, related tests and shared abstractions before making a change. Check current corresponding backend/frontend API contract.
2. Identify milestone/feature ID, relevant files, authorization and tenant scope, dependencies, storage/provider impact, UI/API impact, migration/seed/registry and verification. Reuse existing architecture. No unrelated cleanup or speculative abstractions.
3. Keep changes in the correct module/layer. If a capability is missing from shared core, improve that core compatibly and test it, rather than duplicating it within features. If the existing architecture cannot support the feature, document the gap and proposed narrow deviation in an ADR and obtain owner agreement before adding a parallel framework.
4. Production-quality behavior, no mock success or placeholder as completed feature; negative/error/empty/concurrency cases where applicable. Maintain existing behavior unless changing it is part of the task. Avoid unsupported assumptions.
5. Every new page, action and API with permissions must be registered in the existing centralized feature/resource/permission/menu registry and core seed mechanism when applicable. It must not be possible to grant an unauthorized action merely because a UI element is hidden. Server is authoritative.
6. Use a focused branch/PR, link related PRs in both template repos, review exact-head checks. Run reusable tests and relevant provider/browser suite; do not merge on failing or missing required checks. Record actual test commands/results, SHA, run URLs and limitations. Update roadmap/checklist only with evidence, not estimates.
7. No secrets, known production passwords, actual user data, private endpoint IDs or tokens in public repo, generated artifact, logs or issue. Never weaken validation, authorization, tenant scope, CSRF or encryption to pass tests. Do not remove tests or suppress warnings just to get green. No automatic changes to customer production; approved releases only.
8. Treat the two DB providers (SQL Server and PostgreSQL) as first class, same user/API behavior. Coordinate related work; storage changes must be certified on both. Initial baseline may explicitly record existing gaps, never mislabel them as completed support.
9. AutoMapper remains the sole standard object mapping approach. Do not introduce/migrate to Mapperly. Review dependency advisories/licensing and do not add blanket suppressions.
10. Product-independent: shared system modules and UI infrastructure work for Shinera, Dinera and other products; product branding, names/domains, and commercial content are configuration. No product business modules inside the template. The same-origin API contract is /api, BFF /bff; no /workspace prefix in tenant-facing routes, /portal for customer scope, /system for platform admin. Verify host/auth policy server-side.

## Backend requirements

Read [database parity contract](docs/DATABASE-PARITY.md) for all persistence changes.

### Architecture and conventions

- Preserve EraMesh.slnx, src/{Domain,Application,Infrastructure,Web,Migrator}, src/Modules/Modules.System.*, and src/Shared/{Domain.Shared,Application.Shared,Infrastructure.Shared,Web.Shared}. Exact path casing matters on Linux. Product domain belongs in product modules/layers; do not embed product-specific services into Identity or shared code.
- Inside system modules, follow existing Domain/Entities, Application/Abstractions and Application/Features/<Feature>/{Commands,Queries}, Infrastructure/Persistence, Web/Endpoints and module DI structure. Reference shared abstractions via established dependencies; domain does not depend on Web/Infrastructure. Web/host composes modules and endpoints; do not inject HTTP context into domain. Avoid cyclic dependencies.
- For standard features use the custom ICommand/IQuery, ICommandHandler/IQueryHandler, IDispatcher pattern; use FluentValidation validators and relevant existing pipeline/guard conventions. Keep endpoints thin, with typed results, routing metadata, scoped permission enforcement and delegation. Reuse existing specialized security/transaction executors for sensitive writes. Refactor legacy direct DbContext endpoint logic only with tests and without losing guards. No new mediator/repository/pipeline just because an agent prefers one.
- Entities use existing Domain.Shared base/entity id/audit/event/tenant/branch interfaces when applicable. Use configuration classes and existing DbContexts/interfaces/interceptors; preserve scoped reads and trusted write checks. Actor, tenant/branch scope, normalized security identifiers, server computed money/usage, audit fields are server controlled. Never trust a DTO TenantId for authorization. Do not mass assign ownership/Id/security fields through mapping.
- Use current AutoMapper IMapFrom/MapTo/MappingProfile/MappingExtensions and standard IMapper/ProjectTo query projection. Register maps in existing discovery mechanism, exercise configuration and both relational translators. No redundant handwritten mappings for routine commands/DTOs; explicit manual mapping only for nontrivial security/domain transitions with reason. Keep projections translatable and avoid loading all records; use PageFilter/PagedList/LookupDto and AsNoTracking for read-only lists; deterministic ordering, bounded pagination and cancellation. Do not expose entities, secrets, password hashes, internal exception stack/config via API.
- Standardize on existing EndpointGroupBase/group mapping, typed minimal API results and conventional /api routes; use existing resource/feature metadata and actual registry code; stable error format, validation messages/status and trace ID. Update OpenAPI/Scalar and generated Angular client contracts when changed. No invented second endpoints to bypass existing contract.
- Shared provider config through existing Infrastructure.Shared registration; provider-specific SQL only behind adapters. Maintain separate provider migrations/snapshots and schema parity per module. Do not change only SQL Server wiring when feature also affects PostgreSQL. Real DB smoke and integration, including transactions/locks/errors, BFF sessions, job storage and raw SQL. No broad IgnoreQueryFilters or tenant bypass except existing explicit trusted infrastructure policies with negative tests. No unchecked dynamic SQL, and do not leak trace data/parameters.
- Migrator is the production schema/seed execution boundary (target); use Core Seed vs Sample Seed, idempotent and ordered; sample data/dev users not produced in production. Preserve known database upgrades and deterministic bootstrap IDs; no destructive migration/drop without a reviewed plan. Runtime application credentials should not need migration rights after transition.
- BFF browser auth/security is a staged target; preserve existing native client requirements and review feature flags. Use existing module interfaces, no token leak/known secret or weak cookies. Provider-safe concurrency and cleanup are mandatory.
- Use existing FileStorage, Observability/Tempo, Scalar client generation and background-job modules rather than ad hoc uploads, tracing or generation. Respect module contracts; portable deployment settings in config/secret stores, no vendor config scattered through features.

### Backend completion checklist

- [ ] Correct module/layer, names/case, project references; shared patterns reused.
- [ ] Commands/queries/validators, mapping/projection, typed DTOs, error handling, cancellation and authorization included.
- [ ] Tenant/branch and system scope negative tests, audit and data isolation, resource/menu/permission/seed registrations.
- [ ] Both providers supported; common behavior tests + provider-specific tests; migrations/seed tested on clean and supported upgrade paths as applicable.
- [ ] OpenAPI/Scalar and frontend contracts kept in sync; relevant test projects in CI (not silent skip).
- [ ] dotnet restore/build/test with pinned SDK and required jobs, production image build and actual deployment smoke when release milestone applies. Report unrun checks as NOT RUN.
- [ ] Documents, backward compatibility/ADR, security risks, CI links/rollback updated.

Actual current command scripts and package versions take precedence over examples. No direct deployment credentials in PRs; follow deployment runbook and owner approval.

Maintain this file and roadmap when a reviewed architecture decision changes. For shared roadmap or deployment changes, keep the corresponding document in eramesh-template-front synchronized in a linked PR.
