#!/usr/bin/env bash
# CI-only disposable databases; never reads an operator's deployment settings.
set -euo pipefail

image=${1:-eramesh-template-migrator:ci}
web_image=${2:-eramesh-template-back:ci}
tmp=$(mktemp -d)
network=""
database=""
web=""
probe=""
keyring=""
cleanup() {
  local result=$?
  if [[ -n "$web" ]]; then
    if [[ "$result" != 0 ]]; then
      docker logs --tail 60 "$web" >&2 || true
    fi
    docker rm -f "$web" >/dev/null 2>&1 || true
  fi
  if [[ -n "$probe" ]]; then
    docker rm -f "$probe" >/dev/null 2>&1 || true
  fi
  if [[ -n "$keyring" ]]; then
    docker volume rm "$keyring" >/dev/null 2>&1 || true
  fi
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

# Generate fixture-only keys on the runner. Do not mount raw PEMs or bake
# credentials into either image. The PFX folder lives under private mktemp.
pfx_password='synthetic-image-fixture-pfx'
mkdir "$tmp/certs"
chmod 755 "$tmp/certs"
create_pfx() {
  local name=$1 usage=$2
  openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=fixture-$name" \
    -addext "keyUsage=critical,$usage" -keyout "$tmp/$name.key" \
    -out "$tmp/$name.crt" >/dev/null 2>&1
  openssl pkcs12 -export -inkey "$tmp/$name.key" -in "$tmp/$name.crt" \
    -out "$tmp/certs/$name.pfx" -passout "pass:$pfx_password"
  rm "$tmp/$name.key" "$tmp/$name.crt"
  chmod 444 "$tmp/certs/$name.pfx"
}
create_pfx signing digitalSignature
create_pfx encryption keyEncipherment
create_pfx protection keyEncipherment
web_uid=$(docker run --rm --network none --entrypoint id "$web_image" -u)
test "$web_uid" != 0

# Reuse the already used PostgreSQL Alpine image as a tiny HTTP probe.
# No database entrypoint is invoked, no new public ports are opened.
probe="foundation-migrator-ci-probe-$$"
docker run -d --name "$probe" --network "$network" --entrypoint sh \
  postgres:18-alpine -c 'while :; do sleep 60; done' >/dev/null
proxy_ip=$(docker inspect --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$probe")
test -n "$proxy_ip"

web_get() {
  docker exec "$probe" wget -T 5 -qO- \
    --header='Host: image.example.test' --header='X-Forwarded-Proto: https' \
    --header='X-Forwarded-For: 203.0.113.10' "http://web:8080$1"
}

await_web() {
  local attempt
  for attempt in $(seq 1 60); do
    if [[ "$(web_get /health/ready 2>/dev/null || true)" == Healthy ]]; then
      return 0
    fi
    if [[ "$(docker inspect --format '{{.State.Running}}' "$web")" != true ]]; then
      echo "Production Web image exited before readiness" >&2
      return 1
    fi
    sleep 1
  done
  echo "Timed out waiting for Production Web readiness" >&2
  return 1
}

start_web() {
  docker run -d --name "$web" --network "$network" --network-alias web \
    --env-file "$tmp/settings.env" --env-file "$tmp/web.env" \
    --mount "type=bind,source=$tmp/certs,target=/run/identity-secrets,readonly" \
    --mount "type=volume,source=$keyring,target=/var/lib/foundation/keyring" \
    "$web_image" >/dev/null
  await_web
  test "$(web_get /health/live)" = Healthy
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

  echo "Starting actual Production Web image on $provider"
  keyring="foundation-web-ci-keyring-$$"
  docker volume create "$keyring" >/dev/null
  # Only the volume ownership initializer runs as root; Web runs unchanged.
  docker run --rm --network none --user 0 \
    --mount "type=volume,source=$keyring,target=/keyring" \
    --entrypoint chown "$web_image" "$web_uid" /keyring
  cat >"$tmp/web.env" <<EOF
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_HTTP_PORTS=8080
ReverseProxy__KnownProxies__0=$proxy_ip
Identity__Bootstrap__InitialSystemAdmin__Enabled=false
Identity__Certificates__SigningPath=/run/identity-secrets/signing.pfx
Identity__Certificates__SigningPassword=$pfx_password
Identity__Certificates__EncryptionPath=/run/identity-secrets/encryption.pfx
Identity__Certificates__EncryptionPassword=$pfx_password
Identity__DataProtection__CertificatePath=/run/identity-secrets/protection.pfx
Identity__DataProtection__CertificatePassword=$pfx_password
Identity__DataProtection__KeyRingPath=/var/lib/foundation/keyring
Identity__DataProtection__ApplicationName=image-fixture-$provider
EOF
  web="foundation-web-ci-$$"
  start_web
  web_get /api/public/product >"$tmp/product.json"
  web_get /.well-known/openid-configuration >"$tmp/discovery.json"
  web_get /.well-known/jwks >"$tmp/jwks-before.json"
  # Render a fresh random challenge in the actual Production runtime image.
  # Do not log the token, read the text or enable deterministic CAPTCHA.
  web_get /api/system/Auth/captcha/new >"$tmp/captcha.json"
  captcha_path=$(python3 - "$tmp/captcha.json" <<'PY'
import json
import pathlib
import sys
challenge = json.loads(pathlib.Path(sys.argv[1]).read_text())
path = challenge["imageUrl"]
assert challenge["token"] and path.startswith("/System/Auth/captcha/image?token=")
print("/api" + path)
PY
)
  web_get "$captcha_path" >"$tmp/captcha.png"
  python3 scripts/ci/assert-captcha-ink.py "$tmp/captcha.png"
  unset captcha_path
  rm -f "$tmp/captcha.json" "$tmp/captcha.png"
  python3 - "$tmp" <<'PY'
import json
import pathlib
import sys
root = pathlib.Path(sys.argv[1])
product = json.loads((root / "product.json").read_text())
assert "image-fixture" in json.dumps(product), "Wrong product response"
metadata = json.loads((root / "discovery.json").read_text())
assert metadata["issuer"] == "https://image.example.test/"
assert metadata["token_endpoint"] == "https://image.example.test/api/system/Auth/login"
assert metadata["jwks_uri"] == "https://image.example.test/.well-known/jwks"
keys = json.loads((root / "jwks-before.json").read_text())["keys"]
assert keys and any(key.get("kty") == "RSA" for key in keys)
assert not any(set(key) & {"d", "p", "q", "dp", "dq", "qi", "oth", "k"} for key in keys)
PY

  # Recreate the container using identical mounted fixture credentials and
  # named keyring volume. Verify readiness and stable published signing keys.
  docker stop --time 15 "$web" >/dev/null
  docker rm "$web" >/dev/null
  start_web
  web_get /.well-known/jwks >"$tmp/jwks-after.json"
  python3 - "$tmp" <<'PY'
import json
import pathlib
import sys
root = pathlib.Path(sys.argv[1])
def keys(name):
    return sorted(json.dumps(key, sort_keys=True) for key in json.loads((root / name).read_text())["keys"])
assert keys("jwks-before.json") == keys("jwks-after.json"), "Signing keys changed on container recreation"
PY
  docker stop --time 15 "$web" >/dev/null
  docker rm "$web" >/dev/null
  web=""
  docker volume rm "$keyring" >/dev/null
  keyring=""
  docker rm -f "$database" >/dev/null
  database=""
done
