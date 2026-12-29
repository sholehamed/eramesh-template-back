#!/usr/bin/env bash
# CI-only disposable databases; never reads an operator's deployment settings.
set -euo pipefail

image=${1:-eramesh-template-migrator:ci}
tmp=$(mktemp -d)
network=""
database=""
cleanup() {
  local result=$?
  if [[ -n "$database" ]]; then
    if [[ "$result" != 0 ]]; then
      docker logs --tail 40 "$database" >&2 || true
    fi
    docker rm -f "$database" >/dev/null 2>&1 || true
  fi
  if [[ -n "$network" ]]; then
    docker network rm "$network" >/dev/null 2>&1 || true
  fi
  rm -rf "$tmp"
}
trap cleanup EXIT

# Check the actual image entrypoint, exit codes and runtime identity without
# access to any network or outside configuration.
expect_exit() {
  local expected=$1 status=0
  shift
  docker run --rm --network none "$image" "$@" >"$tmp/cli.log" 2>&1 || status=$?
  if [[ "$status" != "$expected" ]]; then
    cat "$tmp/cli.log" >&2
    echo "Expected Migrator exit $expected, got $status" >&2
    exit 1
  fi
}
test "$(docker run --rm --network none --entrypoint id "$image" -u)" != 0
expect_exit 2
grep -Fq 'Usage: dotnet Migrator.dll migrate|bootstrap' "$tmp/cli.log"
expect_exit 2 unsupported-command
expect_exit 1 migrate
grep -Fq 'Application promotion must remain blocked.' "$tmp/cli.log"
expect_exit 1 bootstrap
grep -Fq 'Application promotion must remain blocked.' "$tmp/cli.log"

network="foundation-migrator-ci-$$"
docker network create --internal "$network" >/dev/null
# Intentionally synthetic fixture only; no ports published to the host,
# no registry publishing and no production environment variables inherited.
password='CiOnly_MigratorFixture_1!'
admin_password='CiOnly_InstallFixture_2026!'
await_database() {
  local attempt
  for attempt in $(seq 1 90); do
    if "$@" >/dev/null 2>&1; then return 0; fi
    if [[ "$(docker inspect --format '{{.State.Running}}' "$database")" != true ]]; then
      echo "Fixture database exited before readiness" >&2
      return 1
    fi
    sleep 1
  done
  echo "Timed out waiting for fixture database" >&2
  return 1
}

run_migrator() {
  docker run --rm --network "$network" --env-file "$tmp/settings.env" "$@"
}

for provider in PostgreSql SqlServer; do
  echo "Executing actual Migrator image on disposable $provider"
  database="foundation-migrator-ci-db-$$"
  if [[ "$provider" == PostgreSql ]]; then
    docker run -d --name "$database" --network "$network" --network-alias db \
      -e POSTGRES_USER=fixture -e POSTGRES_PASSWORD="$password" \
      -e POSTGRES_DB=foundation_image_ci postgres:18-alpine >/dev/null
    await_database docker exec "$database" pg_isready -h 127.0.0.1 -U fixture -d foundation_image_ci
    connection="Host=db;Port=5432;Database=foundation_image_ci;Username=fixture;Password=$password;Timeout=5"
    postgres=true
    sqlserver=false
  else
    docker run -d --name "$database" --network "$network" --network-alias db \
      -e ACCEPT_EULA=Y -e MSSQL_PID=Developer -e MSSQL_SA_PASSWORD="$password" \
      mcr.microsoft.com/mssql/server:2022-latest >/dev/null
    sqlcmd=(docker exec "$database" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$password" -C -b)
    await_database "${sqlcmd[@]}" -Q 'SELECT 1'
    "${sqlcmd[@]}" -Q 'CREATE DATABASE foundation_image_ci;'
    connection="Server=db,1433;Database=foundation_image_ci;User Id=sa;Password=$password;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5"
    postgres=false
    sqlserver=true
  fi

  cat >"$tmp/settings.env" <<EOF
Database__Provider=$provider
ConnectionStrings__Application=$connection
ConnectionStrings__BffSessions=$connection
Product__Key=image-fixture
Product__DisplayName=Image Fixture
Tenant__WorkspaceBaseDomain=image.example.test
Identity__PlatformPermissions__AllowCodeUniquenessMigration=true
Identity__Bff__Enabled=true
Identity__Bff__PostgreSql__Enabled=$postgres
Identity__Bff__SqlServer__Enabled=$sqlserver
Identity__Bff__Authority=https://image.example.test
Identity__Bff__ClientId=image-browser
Identity__Bff__ClientSecret=synthetic-image-browser-secret-0123456789
Identity__Bff__RedirectUris__0=https://image.example.test/signin-oidc
EOF
  run_migrator "$image" migrate
  run_migrator \
    -e Identity__Bootstrap__InitialSystemAdmin__Enabled=true \
    -e Identity__Bootstrap__InitialSystemAdmin__UserName=image-owner \
    -e Identity__Bootstrap__InitialSystemAdmin__Email=owner@image.example.test \
    -e Identity__Bootstrap__InitialSystemAdmin__Password="$admin_password" \
    "$image" bootstrap
  # Prove the image can be rerun without the initial password or migration opt-in.
  sed -i 's/AllowCodeUniquenessMigration=true/AllowCodeUniquenessMigration=false/' "$tmp/settings.env"
  run_migrator "$image" bootstrap
  docker rm -f "$database" >/dev/null
  database=""
done
