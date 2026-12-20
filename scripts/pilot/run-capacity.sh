#!/usr/bin/env bash
set -euo pipefail

# M8 Capacity Search: raise offered rate in steps until P99 or backlog misses the ROADMAP comparison rules,
# comparing LaraNet (raw Kestrel) vs MinimalApi.Baseline on the same machine with Linux bench CPU pinning.
# Server pinned to 0-7,10-15; load runner pinned to 16-31 (avoids failing logical CPUs 8-9).

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OUT_DIR="${1:-$ROOT/docs/evidence/m8-pilot/capacity}"
STEP_SECONDS="${CAPACITY_STEP_SECONDS:-30}"
STEPS="${CAPACITY_STEPS:-200 500 1000 2000 4000 6000 8000 12000}"
CONCURRENCY="${CAPACITY_CONCURRENCY:-128}"
PG_DB="${CAPACITY_PG_DB:-laranet_pilot_capacity}"
PG_USER="${CAPACITY_PG_USER:-${USER:-postgres}}"

rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR"

echo "[capacity] Load average before start: $(cat /proc/loadavg)"

taskset -c 0-7,10-31 dotnet build "$ROOT/samples/Publishing/Publishing.App/Publishing.App.csproj" -c Release -v:quiet
taskset -c 0-7,10-31 dotnet build "$ROOT/benchmarks/MinimalApi.Baseline/MinimalApi.Baseline.csproj" -c Release -v:quiet
taskset -c 0-7,10-31 dotnet build "$ROOT/benchmarks/LaraNet.LoadRunner/LaraNet.LoadRunner.csproj" -c Release -v:quiet

POC_DLL="$ROOT/samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll"
BASE_DLL="$ROOT/benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll"
RUNNER_DLL="$ROOT/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"

free_port() {
  python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()'
}

run_psql() {
  if command -v psql >/dev/null 2>&1; then
    psql "$@"
  else
    nix shell nixpkgs#postgresql --command psql "$@"
  fi
}

cleanup() {
  set +e
  [ -n "${SERVER_PID:-}" ] && kill "$SERVER_PID" 2>/dev/null || true
  run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$PG_DB' AND pid <> pg_backend_pid();" >/dev/null 2>&1 || true
  run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "DROP DATABASE IF EXISTS \"$PG_DB\";" >/dev/null 2>&1 || true
}
trap cleanup EXIT

CSV_OUT="$OUT_DIR/capacity-results.csv"
echo "host,offered_rps,offered_publish_rps,achieved_rps,client_cpu_cores,requests,ok_2xx,err_4xx,err_5xx,conn_err,p50_ms,p95_ms,p99_ms,max_ms,backlog_end,loadavg_1m" > "$CSV_OUT"

run_host() {
  local label="$1"
  local dll="$2"

  for rps in $STEPS; do
    local pub_rps
    pub_rps="$(python3 -c "print(max(4.0, round($rps * 0.01, 1)))")"
    echo "[capacity] === $label @ ${rps} req/s (pub=${pub_rps}/s, ${STEP_SECONDS}s) ==="
    run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$PG_DB' AND pid <> pg_backend_pid();" >/dev/null 2>&1 || true
    run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "DROP DATABASE IF EXISTS \"$PG_DB\";" >/dev/null
    run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "CREATE DATABASE \"$PG_DB\";" >/dev/null

    local port
    port="$(free_port)"
    local conn="Host=127.0.0.1;Port=5432;Database=$PG_DB;Username=$PG_USER"

    env \
      APP_ENV=local \
      LARANET_CONNECTION_STRING="$conn" \
      LARANET_DB_MAX_POOL_SIZE=32 \
      LARANET_ENABLE_WORKER=1 \
      LARANET_WORKER_POLL_MS=25 \
      LARANET_WORKER_RETRY_AFTER_SECONDS=30 \
      LARANET_WORKER_TIMEOUT_SECONDS=20 \
      LARANET_SHUTDOWN_TIMEOUT_SECONDS=30 \
      MAIL_MAILER=array \
      taskset -c 0-7,10-15 dotnet "$dll" --port "$port" --connection-string "$conn" --db-max-pool-size 32 --enable-worker --worker-poll-ms 25 --migrate \
      >/dev/null 2>&1 &
    SERVER_PID=$!

    for _ in $(seq 1 100); do
      if curl -fsS "http://127.0.0.1:$port/health" >/dev/null 2>&1; then break; fi
      sleep 0.2
    done

    # Warmup 5s with a distinct slug prefix so zero 409 collisions carry into the measured run.
    taskset -c 16-31 dotnet "$RUNNER_DLL" --capacity \
      --base-url "http://127.0.0.1:$port" \
      --duration 5 \
      --rps "$rps" \
      --publish-rps "$pub_rps" \
      --concurrency "$CONCURRENCY" \
      --slug-prefix "warm-${label}-${rps}" >/dev/null

    local sum_json="$OUT_DIR/${label}-${rps}.summary.json"
    taskset -c 16-31 dotnet "$RUNNER_DLL" --capacity \
      --base-url "http://127.0.0.1:$port" \
      --duration "$STEP_SECONDS" \
      --rps "$rps" \
      --publish-rps "$pub_rps" \
      --concurrency "$CONCURRENCY" \
      --slug-prefix "meas-${label}-${rps}" \
      --summary-out "$sum_json" >/dev/null

    local backlog
    backlog="$(run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d "$PG_DB" -t -A -c "SELECT count(*) FROM post_notifications WHERE status IN ('pending','processing');")"
    local load1
    load1="$(awk '{print $1}' /proc/loadavg)"

    kill -TERM "$SERVER_PID" 2>/dev/null || true
    wait "$SERVER_PID" 2>/dev/null || true
    SERVER_PID=""

    python3 - "$label" "$rps" "$pub_rps" "$sum_json" "$backlog" "$load1" >> "$CSV_OUT" <<'PY'
import json, sys
label, rps, pub_rps, path, backlog, load1 = sys.argv[1:]
d = json.load(open(path))
t = d["totals"]
print(
    f"{label},{rps},{pub_rps},{d['achieved_rps']},{d['client_cpu_cores']},"
    f"{t['total']},{t['ok_2xx']},{t['err_4xx']},{t['err_5xx']},{t['conn_err']},"
    f"{d['overall_p50_ms']},{d['overall_p95_ms']},{d['overall_p99_ms']},{d['overall_max_ms']},"
    f"{backlog},{load1}"
)
PY
    tail -n 1 "$CSV_OUT"
  done
}

run_host "laranet-raw" "$POC_DLL"
run_host "minimal-api" "$BASE_DLL"

echo "[capacity] Complete! Results in $CSV_OUT"
