# Operational branch isolation (first integration slice)

Tenant-wide IAM, users, branch setup, and branch membership administration do not require a selected branch. A product entity that belongs to a branch must implement both `IMustHaveTenant` and `IMustHaveBranch`.

Before a branch-bound operation, resolve `TenantOperationalBranchScope.ResolveAsync` using the current authenticated tenant context and verified BFF preference. Zero accessible branches or multiple eligible branches without a selection yield no scope. A single eligible branch is automatic; an outdated explicit preference fails closed until the existing branch-context GET clears it. Untrusted headers do not select a branch. Native multi-branch selection is not implemented in this slice. An overflow from the eligibility reader must be treated as denial/conflict, never a fallback.

For product reads, compose `scope.Restrict(query)` before pagination, aggregation, or lookup by ID. For new records only, `scope.StampNew(entity)` requires a writable tenant, rejects mismatched nonempty IDs and assigns both IDs server-side. Product permission checks are still required; tenant write scope is not a feature grant.

This is an opt-in building block, not a global EF query filter or an automatic save interceptor. No current template product entities use it. The next slice must enforce existing-record updates/deletes and branch isolation in product persistence, including detached entities, bulk operations and provider tests. Do not expose a branch-bound endpoint until its complete authorization/persistence path is in place. Resolve scope anew per operation, do not persist or share scope across requests.

No current HTTP contract, browser selection or UI changes. Frontend continues to use the verified branch-context GET/PUT and existing zero/one/many presentation. BFF bridge scope and production gate are unchanged.
