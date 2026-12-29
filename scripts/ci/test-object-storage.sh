#!/usr/bin/env bash
# Real HTTPS S3 compatibility test. Run only on a disposable Linux CI runner.
set -euo pipefail
if [[ "${GITHUB_ACTIONS:-}" != true || "${RUNNER_OS:-}" != Linux ]]; then
  echo "This fixture must run on a disposable GitHub Linux runner." >&2
  exit 1
fi
root="$(mktemp -d)"
name="eramesh-s3-ci-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"
ca="/usr/local/share/ca-certificates/$name.crt"
started=0
trusted=0
cleanup() {
  if [[ "$started" == 1 ]]; then docker rm -f "$name" >/dev/null 2>&1 || true; fi
  if [[ "$trusted" == 1 ]]; then sudo rm -f "$ca"; sudo update-ca-certificates >/dev/null; fi
  sudo rm -rf -- "$root"
}
trap cleanup EXIT
mkdir "$root/tls" "$root/data"
# No TLS bypass: a unique, short-lived local CA and IP SAN.
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -sha256 \
  -subj "/CN=EraMesh disposable S3 fixture CA" \
  -addext "basicConstraints=critical,CA:TRUE" \
  -addext "keyUsage=critical,keyCertSign,cRLSign" \
  -keyout "$root/ca.key" -out "$root/ca.crt" >/dev/null 2>&1
openssl req -new -newkey rsa:2048 -nodes -subj "/CN=127.0.0.1" \
  -keyout "$root/tls/rustfs_key.pem" -out "$root/server.csr" >/dev/null 2>&1
printf '%s\n' 'subjectAltName=IP:127.0.0.1' 'basicConstraints=critical,CA:FALSE' 'extendedKeyUsage=serverAuth' > "$root/server.ext"
openssl x509 -req -in "$root/server.csr" -CA "$root/ca.crt" -CAkey "$root/ca.key" \
  -CAcreateserial -days 1 -sha256 -extfile "$root/server.ext" \
  -out "$root/tls/rustfs_cert.pem" >/dev/null 2>&1
sudo install -m 0644 "$root/ca.crt" "$ca"
trusted=1
sudo update-ca-certificates >/dev/null
sudo chown -R 10001:10001 "$root/tls" "$root/data"
sudo chmod 700 "$root/tls" "$root/data"
sudo chmod 600 "$root/tls/rustfs_key.pem"
export RUSTFS_ACCESS_KEY="$(openssl rand -hex 12)"
export RUSTFS_SECRET_KEY="$(openssl rand -hex 24)"
echo "::add-mask::$RUSTFS_ACCESS_KEY"
echo "::add-mask::$RUSTFS_SECRET_KEY"
# Official amd64 image digest, isolated test only; no mutable tag or public listener.
image="ghcr.io/rustfs/rustfs:1.1.0@sha256:731e5da6197ab36a70be97a3fc094e9b56958c2f6ec2c1386189c5817f28b249"
docker run -d --name "$name" -p 127.0.0.1::9000 \
  -e RUSTFS_ACCESS_KEY -e RUSTFS_SECRET_KEY \
  -e RUSTFS_ADDRESS=:9000 -e RUSTFS_CONSOLE_ENABLE=false \
  -e RUSTFS_TLS_PATH=/certs -e RUSTFS_OBS_LOGGER_LEVEL=error \
  --mount "type=bind,src=$root/tls,dst=/certs,readonly" \
  --mount "type=bind,src=$root/data,dst=/data" "$image" /data >/dev/null
started=1
port="$(docker port "$name" 9000/tcp | sed -n 's/^127\.0\.0\.1:\([0-9][0-9]*\)$/\1/p')"
[[ "$port" =~ ^[0-9]+$ ]]
export ERAMESH_S3_TEST_ENDPOINT="https://127.0.0.1:$port"
export ERAMESH_S3_TEST_ACCESS_KEY="$RUSTFS_ACCESS_KEY"
export ERAMESH_S3_TEST_SECRET_KEY="$RUSTFS_SECRET_KEY"
ready=false
for attempt in $(seq 1 60); do
  if curl --silent --fail --max-time 2 "$ERAMESH_S3_TEST_ENDPOINT/health" >/dev/null 2>&1; then
    ready=true
    break
  fi
  sleep 2
done
if [[ "$ready" != true ]]; then
  echo "Disposable HTTPS S3 fixture did not become ready." >&2
  docker ps -a --filter "name=$name" --format '{{.Status}}'
  exit 1
fi
dotnet test tests/Foundation.ObjectStorage.Tests/Foundation.ObjectStorage.Tests.csproj -c Release --logger "trx;LogFileName=object-storage-results.trx"
