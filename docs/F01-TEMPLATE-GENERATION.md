# F01.03 — Generate a backend solution

From a dedicated **clean template checkout** with the SDK pinned by global.json:

```bash
dotnet new install .
dotnet new eramesh-sln --name AtlasDemo --output ../AtlasDemo
cd ../AtlasDemo
dotnet restore AtlasDemo.slnx
dotnet build AtlasDemo.slnx -c Release --no-restore
dotnet test tests/Foundation.Bff.Tests/Foundation.Bff.Tests.csproj -c Release --no-build
dotnet test tests/Shinera.Identity.Tests/Shinera.Identity.Tests.csproj -c Release --no-build
```

Use a new empty directory; never use --force over an existing product. The output solution name is replaced by dotnet new, including the generated CI workflow solution references. Project paths, assembly names, namespaces, test identities and source files stay stable deliberately; broad source replacements could change authorization keys, deterministic IDs or persisted protocol names. Directory.Build.props, Directory.Build.targets and Directory.Packages.props remain solution items. Keep AGENTS.md, architecture docs and ordinary CI. The template-generation-only workflow is excluded from output.

The explicit source allowlist keeps repository infrastructure, source, tests and docs. Exclusions remove build caches, template metadata, machine settings, local environment/production settings and common secret artifacts. This is not a secret scanner: use a clean, reviewed checkout without any real secrets or local modifications. Keep production secrets outside the repository. Development launch profiles are retained; they are not production configuration.

For runtime branding set Product__Key, Product__DisplayName and Tenant__WorkspaceBaseDomain on the backend, plus optional asset paths as described in F01-PRODUCT-CONFIGURATION.md. Product metadata is independent of the solution filename. The frontend generation process is documented in its own repository.

## Verification

Template generation CI runs two independent generated solutions (AtlasDemo and NorthwindDemo), checks names, missing cache/secret-marker files, byte-identical source and required governance/CI files, then restores, builds and runs both existing unit/HTTP test projects. Record actual exact-head results after CI. Real SQL Server/PostgreSQL migration, seed, API startup, deployment and removal of remaining product-specific commercial content are separate acceptance gates. Existing tests/assembly names retain historical Shinera labels intentionally. No AutoMapper, package, schema or runtime changes in this increment.
