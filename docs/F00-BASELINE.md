# F00 backend baseline

Initial PR establishes real solution build/test and image build checks; no deploy/publish secrets. The existing SQL Server suite is an initial baseline, **not PostgreSQL parity**; F02 must implement and certify both providers. Migrator image builds only; its runtime still requires F02 implementation.

SDK: global.json selects the .NET 11 feature band with stable roll-forward, build/test packages aligned with existing EF Core 11.0.1. Dapper comes from the existing Foundation dependency baseline. Keep AutoMapper 14; resolving the known advisory/license and removing the existing suppressions are outstanding F00/F09 release gates, not silently approved exceptions. Unused Mapperly central version removed. Npgsql compatibility/provider code intentionally remains a separate F02 task. No production config changed.

From repository root:

```sh
dotnet restore EraMesh.slnx
dotnet build EraMesh.slnx -c Release --no-restore
dotnet test tests/Foundation.Bff.Tests/Foundation.Bff.Tests.csproj -c Release --no-build
dotnet test tests/Shinera.Identity.Tests/Shinera.Identity.Tests.csproj -c Release --no-build
# Set SHINERA_SQLSERVER_TEST_CONNECTION ONLY for an isolated disposable SQL Server master database.
dotnet test tests/Foundation.Bff.SqlServerTests/Foundation.Bff.SqlServerTests.csproj -c Release --no-build
dotnet test tests/Shinera.Identity.SqlServerTests/Shinera.Identity.SqlServerTests.csproj -c Release --no-build
docker build -f src/Web/Dockerfile -t eramesh-template-back:local .
docker build -f src/Migrator/Dockerfile -t eramesh-template-migrator:local .
```

All four test projects participate in the solution; the two SQL Server integration projects require disposable SQL Server and must not run against live data. CI creates its own isolated service. Both builds use repo-root Docker context, matching solution and casing. F00 exit still requires actual exact-head CI evidence, image build, dependency review and resolution of defects; no feature or deployment certified here.
