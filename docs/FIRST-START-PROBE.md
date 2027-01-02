# First backend startup — read-only operational probe

This is an operator tool for the existing F08 deployment plan, not an installer or release certification. Follow [deployment and acceptance](DEPLOYMENT-AND-ACCEPTANCE.md) for migration, security, and rollback. Use a pre-customer isolated environment/maintenance window; do not promote merely because these probes pass.

## Before startup

1. Verify main CI for the selected immutable backend revision, compatible frontend revision, and matching Migrator image (repository root build context, `src/Migrator/Dockerfile`; Web uses `src/Web/Dockerfile`). Record both image digests and revision privately. No automatic release on PR merge.
2. Confirm target provider/database, backup/restore or verified empty installation, separate migration/runtime permissions, private network access and capacity.
3. Run matching Migrator image once with argument `bootstrap` and runtime-only install settings: database connection/provider, product/base domain, explicit initial admin opt-in and credentials for new installs, reviewed Permission.Code uniqueness migration opt-in if necessary, matching BFF configuration/session connection if enabled. No sample data. Require exit 0. Remove admin password and install-only opt-ins from Web environment.
4. Production Web requires all three distinct valid PFX keys (signing, encryption, key protection), protected read-only mounts, writable persistent keyring owned by actual non-root image UID, stable installation name. Follow existing certificate requirements. Do not weaken forwarded headers/issuer/cookie policies; verify the immediate proxy peer. Keep `Identity__Bff__TenantWorkspaceCookieBridge__Enabled` false for ordinary first-start probes. A deliberate owner-approved Production tenant-browser pilot additionally requires `Identity__Bff__TenantWorkspaceCookieBridge__AllowProductionPilot=true`; see the rollout gate below.
5. Set Web port 8080, route /api, /bff, /.well-known and the exact callback to backend without stripping path or Host. Front is SPA; health probes internal only. Disable automatic ObjectStorage orphan cleanup and avatar retention for first startup. Fresh relational-only FileStorage does not need S3 settings; existing object-backed rows do require their original S3 destination. Never purge retained source bytes.

## After startup

From a trusted operator machine that can reach both the public HTTPS origin and the **internal Web** origin (not the SPA /api route), run Python 3:

```bash
python3 scripts/ops/probe_release.py \
  --public https://example.test \
  --backend http://backend-internal:8080 \
  --product example \
  --workspace-domain example.test \
  --bff
```

All names above are placeholders; use the actual approved installation values. Omit `--bff` only if BFF intentionally disabled; the tool reports that check NOT RUN. The probes perform bounded anonymous GET requests, normal certificate verification, no redirects, no secrets, no proxy environment, no write, no new files, no deployment action. Each failed probe exits nonzero; the output does not include URL contents or key material. Do not expose port 8080 publicly to run this command; use the approved private network. The optional BFF check expects anonymous 401 instead of SPA or redirect.

The tool verifies internal liveness/readiness, exact public product metadata, public HTTPS OIDC issuer/token/JWKS URLs, public RSA key material only, and optional anonymous BFF session rejection. Unit regression uses synthetic responses; CI also separately runs actual provider/container smoke. This is not a real-domain TLS test until the operator executes it. It cannot verify the running image digest, actual PFX/key persistence, database backup, authenticated browser callback, branch/tenant authorization or paid entitlement.

After the probe, separately check image digest, browser login/logout and session restart, system admin pages, synthetic tenant registration, branch selection, plan and payment-code path without real payment, media upload/preview, and negative tenant/host access. Stop customer promotion on failures. The Production tenant cookie bridge remains off by default. After exact-head provider CI and operator approval, a controlled synthetic tenant browser pilot can be enabled using both bridge flags; this is not full certification or approval for customer promotion. Disable the bridge again if any acceptance check fails. Keep optional storage features disabled and review separate acceptance before activation.

Run local regression without network:
```bash
python3 -m unittest discover -s scripts/ops -p test_probe_release.py
```
