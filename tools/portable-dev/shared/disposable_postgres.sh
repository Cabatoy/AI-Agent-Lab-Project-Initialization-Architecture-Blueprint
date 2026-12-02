#!/bin/bash
# Start a disposable PostgreSQL 16 container, run the coordination tests, and
# remove that container. Refuses any database name outside hic_coord_test_.
set -euo pipefail

ROOT="${HIC_COORD_CI_ROOT:-/tmp/hic-coord-ci-disposable}"
PG_NAME="${HIC_COORD_PG_CONTAINER:-hic-shared-coord-pg}"
APP_NAME="${HIC_COORD_APP_CONTAINER:-hic-coord-service}"
PORT="${HIC_COORD_PG_PORT:-54331}"
REPO_ROOT="$(cd "$(dirname "$0")/../../.." && pwd)"
export REPO_ROOT

if docker info >/dev/null 2>&1; then
  docker_cmd() { docker "$@"; }
else
  docker_cmd() { sudo docker "$@"; }
fi

require_safe_dsn() {
  python3 - "$1" <<'PY'
import sys
from psycopg.conninfo import conninfo_to_dict
options = conninfo_to_dict(sys.argv[1])
name = options.get("dbname", "")
if not name.startswith("hic_coord_test_"):
    raise SystemExit("refusing a database outside the hic_coord_test_ prefix")
if options.get("sslmode") != "verify-full" or not options.get("sslrootcert"):
    raise SystemExit("refusing a PostgreSQL connection without verify-full")
PY
}

redact() {
  local password="$1"
  local file="$2"
  python3 - "$password" "$file" <<'PY'
import pathlib, sys
password, path = sys.argv[1], sys.argv[2]
text = pathlib.Path(path).read_text(encoding="utf-8", errors="replace")
sys.stdout.write(text.replace(password, "[redacted]"))
PY
}

start_postgres() {
  if [ -f "$ROOT/env" ]; then
    # shellcheck disable=SC1091
    source "$ROOT/env"
    if docker_cmd ps -q -f "name=^${PG_NAME}$" | grep -q .; then
      require_safe_dsn "$HIC_COORDINATION_TEST_DSN"
      return
    fi
  fi
  rm -rf "$ROOT"
  mkdir -p "$ROOT/pgcerts" "$ROOT/svc"
  chmod 700 "$ROOT"
  openssl req -x509 -newkey rsa:2048 -nodes -days 1 \
    -subj "/CN=hic-coord-test-ca" \
    -addext basicConstraints=critical,CA:TRUE \
    -addext keyUsage=critical,keyCertSign,cRLSign \
    -keyout "$ROOT/pgcerts/ca.key" -out "$ROOT/pgcerts/ca.crt" >/dev/null 2>&1
  openssl req -newkey rsa:2048 -nodes -subj "/CN=127.0.0.1" \
    -keyout "$ROOT/pgcerts/server.key" -out "$ROOT/pgcerts/server.csr" >/dev/null 2>&1
  printf 'subjectAltName=IP:127.0.0.1,DNS:localhost\n' > "$ROOT/pgcerts/server.ext"
  openssl x509 -req -in "$ROOT/pgcerts/server.csr" \
    -CA "$ROOT/pgcerts/ca.crt" -CAkey "$ROOT/pgcerts/ca.key" -CAcreateserial -days 1 \
    -extfile "$ROOT/pgcerts/server.ext" -out "$ROOT/pgcerts/server.crt" >/dev/null 2>&1
  chmod 600 "$ROOT/pgcerts/server.key" "$ROOT/pgcerts/ca.key"
  local password
  password="$(openssl rand -hex 24)"
  install -m 600 /dev/null "$ROOT/password"
  printf '%s' "$password" > "$ROOT/password"
  if [ -n "${GITHUB_ACTIONS:-}" ]; then
    echo "::add-mask::$password"
  fi
  docker_cmd rm -f "$PG_NAME" >/dev/null 2>&1 || true
  docker_cmd run -d --name "$PG_NAME" --network host \
    -e POSTGRES_PASSWORD="$password" \
    -e POSTGRES_DB=postgres \
    -v "$ROOT/pgcerts:/certs:ro" \
    --entrypoint bash \
    postgres:16-alpine \
    -c "cp /certs/server.crt /tmp/server.crt && cp /certs/server.key /tmp/server.key && chown postgres:postgres /tmp/server.key /tmp/server.crt && chmod 600 /tmp/server.key && exec docker-entrypoint.sh postgres -c listen_addresses=127.0.0.1 -c port=${PORT} -c ssl=on -c ssl_cert_file=/tmp/server.crt -c ssl_key_file=/tmp/server.key" \
    >/dev/null
  local ready=0
  for _ in $(seq 1 60); do
    if docker_cmd logs "$PG_NAME" 2>&1 | grep -q 'PostgreSQL init process complete' &&
      docker_cmd exec -u postgres "$PG_NAME" psql -p "$PORT" -d postgres -tAc 'select 1' 2>/dev/null | grep -qx '1'; then
      ready=1
      break
    fi
    sleep 1
  done
  if [ "$ready" -ne 1 ]; then
    echo 'Disposable PostgreSQL did not finish initialization' >&2
    exit 1
  fi
  docker_cmd exec -u postgres -e PGPASSWORD="$password" "$PG_NAME" \
    psql -p "$PORT" -d postgres -v ON_ERROR_STOP=1 \
    -c "CREATE ROLE hic_coord_runner LOGIN PASSWORD '${password}' NOSUPERUSER NOCREATEDB NOCREATEROLE;" \
    -c "CREATE DATABASE hic_coord_test_ci OWNER hic_coord_runner;" \
    -c "REVOKE ALL ON DATABASE hic_coord_test_ci FROM PUBLIC;" \
    -c "GRANT CONNECT, TEMP, CREATE ON DATABASE hic_coord_test_ci TO hic_coord_runner;" \
    >/dev/null
  install -m 600 /dev/null "$ROOT/env"
  cat > "$ROOT/env" <<EOF
HIC_COORDINATION_TEST_DSN='host=127.0.0.1 port=${PORT} dbname=hic_coord_test_ci user=hic_coord_runner password=${password} sslmode=verify-full sslrootcert=${ROOT}/pgcerts/ca.crt'
HIC_COORDINATION_TEST_REQUIRED=1
EOF
  require_safe_dsn "host=127.0.0.1 port=${PORT} dbname=hic_coord_test_ci user=hic_coord_runner sslmode=verify-full sslrootcert=${ROOT}/pgcerts/ca.crt"
}

run_tests() {
  # shellcheck disable=SC1091
  source "$ROOT/env"
  require_safe_dsn "$HIC_COORDINATION_TEST_DSN"
  export HIC_COORDINATION_TEST_DSN HIC_COORDINATION_TEST_REQUIRED
  local log="$ROOT/integration.log"
  local password
  password="$(cat "$ROOT/password")"
  set +e
  python3 -m unittest -v tests.shared_coordination_integration_tests >"$log" 2>&1
  local status=$?
  set -e
  redact "$password" "$log"
  if grep -q 'skipped' "$log"; then
    echo 'PostgreSQL integration test was skipped' >&2
    exit 1
  fi
  if [ "$status" -ne 0 ] || ! grep -q '^OK$' "$log"; then
    exit 1
  fi
}

run_image() {
  # shellcheck disable=SC1091
  source "$ROOT/env"
  require_safe_dsn "$HIC_COORDINATION_TEST_DSN"
  local password
  password="$(cat "$ROOT/password")"
  PGPASSWORD="$password" psql "$HIC_COORDINATION_TEST_DSN" -v ON_ERROR_STOP=1 \
    -f "$REPO_ROOT/tools/portable-dev/shared/schema.sql" >/dev/null
  docker_cmd build -f "$REPO_ROOT/tools/portable-dev/shared/Containerfile" \
    -t hic-coord:ci "$REPO_ROOT/tools/portable-dev/shared" >/dev/null
  local svc="$ROOT/svc"
  rm -rf "$svc"
  mkdir -p "$svc"
  openssl req -x509 -newkey rsa:2048 -nodes -days 1 \
    -subj "/CN=hic-coord-service-ca" \
    -addext basicConstraints=critical,CA:TRUE \
    -addext keyUsage=critical,keyCertSign,cRLSign \
    -keyout "$svc/ca.key" -out "$svc/ca.crt" >/dev/null 2>&1
  openssl req -newkey rsa:2048 -nodes -subj "/CN=127.0.0.1" \
    -keyout "$svc/server.key" -out "$svc/server.csr" >/dev/null 2>&1
  openssl req -newkey rsa:2048 -nodes -subj "/CN=image-agent" \
    -keyout "$svc/client.key" -out "$svc/client.csr" >/dev/null 2>&1
  printf 'subjectAltName=IP:127.0.0.1,DNS:localhost\nextendedKeyUsage=serverAuth\n' > "$svc/server.ext"
  printf 'extendedKeyUsage=clientAuth\n' > "$svc/client.ext"
  openssl x509 -req -in "$svc/server.csr" -CA "$svc/ca.crt" -CAkey "$svc/ca.key" \
    -CAcreateserial -days 1 -extfile "$svc/server.ext" -out "$svc/server.crt" >/dev/null 2>&1
  openssl x509 -req -in "$svc/client.csr" -CA "$svc/ca.crt" -CAkey "$svc/ca.key" \
    -CAcreateserial -days 1 -extfile "$svc/client.ext" -out "$svc/client.crt" >/dev/null 2>&1
  cp "$ROOT/pgcerts/ca.crt" "$svc/pg-ca.crt"
  LEASE_FILE="$svc/lease" SVC_DIR="$svc" python3 - <<'PY'
import hashlib, json, os, ssl
from pathlib import Path
directory = Path(os.environ["SVC_DIR"])
pem = (directory / "client.crt").read_text(encoding="ascii")
fingerprint = hashlib.sha256(ssl.PEM_cert_to_DER_cert(pem)).hexdigest()
(directory / "principals.json").write_text(json.dumps({
    fingerprint: {"agentId": "image-agent", "issues": [243]}
}), encoding="utf-8")
PY
  chmod 755 "$svc"
  chmod 644 "$svc/ca.crt" "$svc/server.crt" "$svc/client.crt" "$svc/client.key" \
    "$svc/pg-ca.crt" "$svc/principals.json"
  chmod 600 "$svc/server.key"
  sudo chown 65532:65532 "$svc/server.key" "$svc/server.crt" "$svc/ca.crt" \
    "$svc/pg-ca.crt" "$svc/principals.json" "$svc/client.crt" "$svc/client.key"
  install -m 600 /dev/null "$ROOT/service.env"
  cat > "$ROOT/service.env" <<EOF
HIC_COORDINATION_PRINCIPALS=/secrets/principals.json
HIC_COORDINATION_CERT=/secrets/server.crt
HIC_COORDINATION_KEY=/secrets/server.key
HIC_COORDINATION_CLIENT_CA=/secrets/ca.crt
HIC_COORDINATION_DATABASE=host=127.0.0.1 port=${PORT} dbname=hic_coord_test_ci user=hic_coord_runner password=${password} sslmode=verify-full sslrootcert=/secrets/pg-ca.crt
HIC_COORDINATION_HOST=127.0.0.1
HIC_COORDINATION_PORT=8443
EOF
  docker_cmd rm -f "$APP_NAME" >/dev/null 2>&1 || true
  docker_cmd run -d --name "$APP_NAME" --network host \
    --env-file "$ROOT/service.env" \
    -v "$svc:/secrets:ro" \
    hic-coord:ci >/dev/null
  local ready=0 code=""
  for _ in $(seq 1 30); do
    code="$(curl --silent --max-time 2 \
      --cacert "$svc/ca.crt" --cert "$svc/client.crt" --key "$svc/client.key" \
      --output "$ROOT/get.json" --write-out '%{http_code}' \
      https://127.0.0.1:8443/v1/tasks/243 2>/dev/null || true)"
    if [ "$code" = "404" ]; then
      ready=1
      break
    fi
    sleep 1
  done
  if [ "$ready" -ne 1 ]; then
    echo "coordination image did not serve an authorized request (last status: ${code:-none})" >&2
    docker_cmd logs "$APP_NAME" >"$ROOT/image.log" 2>&1 || true
    redact "$password" "$ROOT/image.log" >&2
    exit 1
  fi
  LEASE_FILE="$svc/lease" SVC_DIR="$svc" python3 - <<'PY'
import importlib.util, os
from pathlib import Path
directory = Path(os.environ["SVC_DIR"])
spec = importlib.util.spec_from_file_location(
    "adapter",
    Path(os.environ["REPO_ROOT"]) / "tools/portable-dev/shared/adapter.py",
)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
client = module.CoordinationAdapter(
    "https://127.0.0.1:8443",
    directory / "ca.crt",
    directory / "client.crt",
    directory / "client.key",
)
lease = module.CoordinationAdapter.new_lease()
result = client.request("POST", 243, "claim", {"leaseId": lease, "leaseSeconds": 30})
if result.get("state") != "claimed" or result.get("agentId") != "image-agent":
    raise SystemExit("image claim did not return the expected state")
if lease in str(result) or __import__("hashlib").sha256(lease.encode()).hexdigest() in str(result):
    raise SystemExit("image response contained lease material")
view = client.request("GET", 243)
if view.get("active") is not True or view.get("state") != "claimed":
    raise SystemExit("image read did not report the active claim")
(directory / "lease").write_text(lease, encoding="utf-8")
PY
  docker_cmd logs "$APP_NAME" >"$ROOT/image.log" 2>&1 || true
  local lease
  lease="$(cat "$svc/lease")"
  if grep -F -q "$password" "$ROOT/image.log" || grep -F -q "$lease" "$ROOT/image.log"; then
    echo 'coordination image logs contained secret material' >&2
    exit 1
  fi
  echo 'OCI image served mTLS, rejected a missing task, and accepted one claim'
  docker_cmd rm -f "$APP_NAME" >/dev/null
}

stop_postgres() {
  docker_cmd rm -f "$APP_NAME" "$PG_NAME" >/dev/null 2>&1 || true
  rm -rf "$ROOT"
}

case "${1:-}" in
  start) start_postgres ;;
  test)
    cd "$REPO_ROOT"
    run_tests
    ;;
  image)
    cd "$REPO_ROOT"
    REPO_ROOT="$REPO_ROOT" run_image
    ;;
  stop) stop_postgres ;;
  *)
    echo 'usage: disposable_postgres.sh start|test|image|stop' >&2
    exit 2
    ;;
esac
