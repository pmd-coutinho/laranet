#!/usr/bin/env bash
set -euo pipefail

# M8 Dress Rehearsal Orchestrator (>= 2 hours by default; override REHEARSAL_SECONDS for smoke tests).
# Uses:
#   - Self-contained ReadyToRun Publishing.App under systemctl --user
#   - Private Mailpit (nix shell nixpkgs#mailpit, --max 50000, scratch DB) — NEVER touches shared laranet-mailpit
#   - Loopback-only SMTP fault-injecting proxy + loopback-only telemetry collector
#   - Dedicated PostgreSQL database laranet_pilot (dropped on cleanup)
#   - CPU pinning avoiding failing cores 8-9: server on 0-7,10-15; loadgen on 16-31

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
EVIDENCE_DIR="${1:-$ROOT/docs/evidence/m8-pilot/rehearsal}"
DURATION="${REHEARSAL_SECONDS:-7200}"
OFFERED_RPS="${REHEARSAL_RPS:-50}"
PUBLISH_RPS="${REHEARSAL_PUBLISH_RPS:-2}"
PG_DB="${PILOT_PG_DB:-laranet_pilot}"
PG_USER="${PILOT_PG_USER:-${USER:-postgres}}"
UNIT_NAME="laranet-publishing-rehearsal.service"
UNIT_DIR="$HOME/.config/systemd/user"
SCRATCH_PARENT="${XDG_CACHE_HOME:-$HOME/.cache}"
mkdir -p "$SCRATCH_PARENT"
SCRATCH="$(mktemp -d "$SCRATCH_PARENT/laranet-m8-rehearsal.XXXXXX")"
TASKSET_BIN="$(command -v taskset)"

mkdir -p "$EVIDENCE_DIR" "$UNIT_DIR" "$SCRATCH/storage" "$SCRATCH/keys" "$SCRATCH/cache"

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

APP_PORT="$(free_port)"
DIAG_PORT="$(free_port)"
MAILPIT_SMTP_PORT="$(free_port)"
MAILPIT_API_PORT="$(free_port)"
PROXY_SMTP_PORT="$(free_port)"
PROXY_CTRL_PORT="$(free_port)"

MAILPIT_PID=""
PROXY_PID=""
COLLECTOR_PID=""
LOADGEN_PID=""

cleanup() {
  set +e
  echo "[rehearsal] Cleaning up..."
  [ -n "$LOADGEN_PID" ] && kill "$LOADGEN_PID" 2>/dev/null || true
  [ -n "$COLLECTOR_PID" ] && kill "$COLLECTOR_PID" 2>/dev/null || true
  systemctl --user stop "$UNIT_NAME" 2>/dev/null || true
  rm -f "$UNIT_DIR/$UNIT_NAME"
  systemctl --user daemon-reload 2>/dev/null || true
  [ -n "$PROXY_PID" ] && kill "$PROXY_PID" 2>/dev/null || true
  [ -n "$MAILPIT_PID" ] && kill "$MAILPIT_PID" 2>/dev/null || true
  run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$PG_DB' AND pid <> pg_backend_pid();" >/dev/null 2>&1 || true
  run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "DROP DATABASE IF EXISTS \"$PG_DB\";" >/dev/null 2>&1 || true
  rm -rf "$SCRATCH"
}
trap cleanup EXIT

echo "[rehearsal] Load average before start: $(cat /proc/loadavg)"
echo "[rehearsal] Ports: app=$APP_PORT diag=$DIAG_PORT proxy_smtp=$PROXY_SMTP_PORT proxy_ctrl=$PROXY_CTRL_PORT mailpit_smtp=$MAILPIT_SMTP_PORT mailpit_api=$MAILPIT_API_PORT"

# 1. Build two self-contained R2R releases (v1 and v2) for the planned deploy drill
"$ROOT/scripts/pilot/publish-pilot.sh" "$SCRATCH/release-v1"
cp -a "$SCRATCH/release-v1" "$SCRATCH/release-v2"
ln -sfn "$SCRATCH/release-v1" "$SCRATCH/current"

# 2. Create dedicated pilot DB
run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "DROP DATABASE IF EXISTS \"$PG_DB\";"
run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d postgres -c "CREATE DATABASE \"$PG_DB\";"

# 3. Start private Mailpit (never touches shared laranet-mailpit)
nix shell nixpkgs#mailpit --command mailpit \
  --smtp "127.0.0.1:$MAILPIT_SMTP_PORT" \
  --listen "127.0.0.1:$MAILPIT_API_PORT" \
  --max 50000 \
  --database "$SCRATCH/mailpit.db" \
  >"$SCRATCH/mailpit.log" 2>&1 &
MAILPIT_PID=$!

for _ in $(seq 1 50); do
  if curl -fsS "http://127.0.0.1:$MAILPIT_API_PORT/api/v1/info" >/dev/null 2>&1; then break; fi
  sleep 0.2
done
echo "[rehearsal] Private Mailpit ready (PID $MAILPIT_PID)"

# 4. Start loopback-only SMTP fault proxy
python3 "$ROOT/scripts/pilot/smtp-fault-proxy.py" \
  --listen-port "$PROXY_SMTP_PORT" \
  --upstream-host 127.0.0.1 \
  --upstream-port "$MAILPIT_SMTP_PORT" \
  --control-port "$PROXY_CTRL_PORT" \
  >"$SCRATCH/proxy.log" 2>&1 &
PROXY_PID=$!

for _ in $(seq 1 50); do
  if curl -fsS "http://127.0.0.1:$PROXY_CTRL_PORT/status" >/dev/null 2>&1; then break; fi
  sleep 0.1
done
echo "[rehearsal] SMTP fault proxy ready (PID $PROXY_PID)"

# 5. Write restricted env file (0600) with production startup checks enabled
APP_KEY_VAL="base64:$(openssl rand -base64 32)"
SIGNING_KEY_VAL="$(openssl rand -hex 32)"
CONN_STR="Host=127.0.0.1;Port=5432;Database=$PG_DB;Username=$PG_USER"

cat >"$SCRATCH/pilot.env" <<EOF
APP_NAME=LaraNet Publishing Pilot
APP_ENV=production
APP_DEBUG=false
APP_URL=http://127.0.0.1:$APP_PORT
APP_KEY=$APP_KEY_VAL
LARANET_BIND_ADDRESS=127.0.0.1
LARANET_PORT=$APP_PORT
LARANET_SHUTDOWN_TIMEOUT_SECONDS=30
LARANET_DIAGNOSTICS_PORT=$DIAG_PORT
LARANET_METRICS=1
LARANET_CONNECTION_STRING=$CONN_STR
LARANET_DB_MAX_POOL_SIZE=32
LARANET_DATA_MODE=direct
LARANET_SESSION_STORE=database
LARANET_CACHE_STORE=array
LARANET_ENABLE_WORKER=1
LARANET_WORKER_POLL_MS=25
LARANET_WORKER_RETRY_AFTER_SECONDS=30
LARANET_WORKER_TIMEOUT_SECONDS=20
LARANET_WORKER_BASE_RETRY_DELAY_SECONDS=5
LARANET_STORAGE_ROOT=$SCRATCH/storage
LARANET_KEYS_DIRECTORY=$SCRATCH/keys
LARANET_CACHE_PATH=$SCRATCH/cache
LARANET_AUTH_SIGNING_KEY=$SIGNING_KEY_VAL
MAIL_MAILER=smtp
MAIL_HOST=127.0.0.1
MAIL_PORT=$PROXY_SMTP_PORT
MAIL_SCHEME=smtp
MAIL_REQUIRE_TLS=false
MAIL_TIMEOUT=10
MAIL_FROM_ADDRESS=noreply@pilot.laranet.local
MAIL_FROM_NAME=LaraNet Publishing
EOF
chmod 0600 "$SCRATCH/pilot.env"

# 6. Write and start systemd user unit (pinned to cores 0-7,10-15)
cat >"$UNIT_DIR/$UNIT_NAME" <<EOF
[Unit]
Description=LaraNet Publishing M8 Dress Rehearsal

[Service]
Type=simple
WorkingDirectory=$SCRATCH/current
EnvironmentFile=$SCRATCH/pilot.env
ExecStart=$SCRATCH/current/Publishing.App --enable-worker --data-mode direct --migrate
CPUAffinity=0-7 10-15
KillSignal=SIGTERM
TimeoutStopSec=35
Restart=on-failure
RestartSec=2
NoNewPrivileges=true
PrivateTmp=true
StandardOutput=journal
StandardError=journal
SyslogIdentifier=laranet-publishing-rehearsal
EOF

systemctl --user daemon-reload
systemctl --user start "$UNIT_NAME"

for _ in $(seq 1 100); do
  if curl -fsS "http://127.0.0.1:$DIAG_PORT/health" >/dev/null 2>&1; then break; fi
  sleep 0.2
done

# 7. Verify security posture (public port hides /_diagnostics/metrics; loopback port serves it)
PUB_DIAG_CODE="$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$APP_PORT/_diagnostics/metrics")"
LOOP_DIAG_CODE="$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$DIAG_PORT/_diagnostics/metrics")"
echo "[rehearsal] Diagnostics isolation check: public=$PUB_DIAG_CODE (expect 404), loopback=$LOOP_DIAG_CODE (expect 200)"
if [ "$PUB_DIAG_CODE" != "404" ] || [ "$LOOP_DIAG_CODE" != "200" ]; then
  echo "[rehearsal] ERROR: Diagnostics isolation check failed!" >&2
  exit 1
fi

# 8. Start telemetry collector (5 s interval, draining interval reservoirs with ?reset=1)
python3 "$ROOT/scripts/pilot/collect-telemetry.py" \
  --url "http://127.0.0.1:$DIAG_PORT/_diagnostics/metrics?reset=1" \
  --out "$EVIDENCE_DIR/telemetry.csv" \
  --routes-out "$EVIDENCE_DIR/routes.csv" \
  --interval 5 &
COLLECTOR_PID=$!

# 9. Start steady load generator (pinned to cores 16-31)
START_UTC="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
taskset -c 16-31 python3 "$ROOT/scripts/pilot/rehearsal-loadgen.py" \
  --base-url "http://127.0.0.1:$APP_PORT" \
  --duration "$DURATION" \
  --rps "$OFFERED_RPS" \
  --publish-rps "$PUBLISH_RPS" \
  --out "$EVIDENCE_DIR/loadgen-windows.csv" \
  --summary-out "$EVIDENCE_DIR/loadgen-summary.json" &
LOADGEN_PID=$!

DRILLS_LOG="$EVIDENCE_DIR/drills.jsonl"
: > "$DRILLS_LOG"
log_drill() {
  echo "{\"timestamp_utc\":\"$(date -u +%Y-%m-%dT%H:%M:%SZ)\",\"event\":\"$1\",\"detail\":\"$2\"}" | tee -a "$DRILLS_LOG"
}

# Schedule drills proportionally if DURATION < 7200 (for smoke tests), else at exact M8 rehearsal marks
if [ "$DURATION" -ge 7200 ]; then
  T_DEPLOY=1200      # 20m
  T_OUTAGE=3000      # 50m (60s outage)
  OUTAGE_DUR=60
  T_TIMEOUT=4800     # 80m (45s timeout)
  TIMEOUT_DUR=45
  T_RESTART=6000     # 100m (mid-delivery restart)
else
  T_DEPLOY=$((DURATION / 5))
  T_OUTAGE=$((DURATION * 2 / 5))
  OUTAGE_DUR=10
  T_TIMEOUT=$((DURATION * 3 / 5))
  TIMEOUT_DUR=15
  T_RESTART=$((DURATION * 4 / 5))
fi

START_EPOCH="$(date +%s)"
wait_until_offset() {
  local target=$((START_EPOCH + $1))
  while [ "$(date +%s)" -lt "$target" ]; do
    sleep 1
  done
}

# Drill 1: Planned deploy (v1 -> v2)
wait_until_offset "$T_DEPLOY"
log_drill "drill1_deploy_start" "switching symlink release-v1 -> release-v2 and restarting service"
ln -sfn "$SCRATCH/release-v2" "$SCRATCH/current"
D1_T0="$(date +%s%3N)"
systemctl --user restart "$UNIT_NAME"
for _ in $(seq 1 100); do
  if curl -fsS "http://127.0.0.1:$DIAG_PORT/health" >/dev/null 2>&1; then break; fi
  sleep 0.1
done
D1_T1="$(date +%s%3N)"
log_drill "drill1_deploy_done" "restart_ms=$((D1_T1 - D1_T0))"

# Drill 2: Provider outage
wait_until_offset "$T_OUTAGE"
log_drill "drill2_outage_start" "proxy mode=outage for ${OUTAGE_DUR}s"
curl -fsS -X POST "http://127.0.0.1:$PROXY_CTRL_PORT/mode" -d '{"mode":"outage"}' >/dev/null
sleep "$OUTAGE_DUR"
curl -fsS -X POST "http://127.0.0.1:$PROXY_CTRL_PORT/mode" -d '{"mode":"normal"}' >/dev/null
log_drill "drill2_outage_end" "proxy restored to normal"

# Drill 3: Provider timeout
wait_until_offset "$T_TIMEOUT"
log_drill "drill3_timeout_start" "proxy mode=timeout for ${TIMEOUT_DUR}s (MAIL_TIMEOUT=10s)"
curl -fsS -X POST "http://127.0.0.1:$PROXY_CTRL_PORT/mode" -d '{"mode":"timeout"}' >/dev/null
sleep "$TIMEOUT_DUR"
curl -fsS -X POST "http://127.0.0.1:$PROXY_CTRL_PORT/mode" -d '{"mode":"normal"}' >/dev/null
log_drill "drill3_timeout_end" "proxy restored to normal"

# Drill 4: Restart mid-delivery (honest, no timing avoidance)
wait_until_offset "$T_RESTART"
log_drill "drill4_mid_delivery_restart_start" "proxy mode=slow (1500ms), then systemctl restart"
curl -fsS -X POST "http://127.0.0.1:$PROXY_CTRL_PORT/mode" -d '{"mode":"slow","delay_ms":1500}' >/dev/null
sleep 3
D4_T0="$(date +%s%3N)"
systemctl --user restart "$UNIT_NAME"
for _ in $(seq 1 100); do
  if curl -fsS "http://127.0.0.1:$DIAG_PORT/health" >/dev/null 2>&1; then break; fi
  sleep 0.1
done
D4_T1="$(date +%s%3N)"
curl -fsS -X POST "http://127.0.0.1:$PROXY_CTRL_PORT/mode" -d '{"mode":"normal"}' >/dev/null
log_drill "drill4_mid_delivery_restart_done" "restart_ms=$((D4_T1 - D4_T0)), proxy restored to normal"

# Wait for loadgen to complete full duration
wait "$LOADGEN_PID" || true
LOADGEN_PID=""
END_UTC="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
log_drill "loadgen_complete" "waiting up to 120s for notification queue drain"

# Wait for queue backlog to drain cleanly
for _ in $(seq 1 120); do
  PENDING="$(run_psql -h 127.0.0.1 -p 5432 -U "$PG_USER" -d "$PG_DB" -t -A -c "SELECT count(*) FROM post_notifications WHERE status IN ('pending','processing');")"
  if [ "$PENDING" = "0" ]; then break; fi
  sleep 1
done

# Capture final metrics snapshot and proxy status
curl -fsS "http://127.0.0.1:$DIAG_PORT/_diagnostics/metrics" > "$EVIDENCE_DIR/final-metrics.json" || true
curl -fsS "http://127.0.0.1:$PROXY_CTRL_PORT/status" > "$EVIDENCE_DIR/proxy-status.json" || true

# Stop telemetry collector
kill "$COLLECTOR_PID" 2>/dev/null || true
wait "$COLLECTOR_PID" 2>/dev/null || true
COLLECTOR_PID=""

# Run exactly-once reconciliation
python3 "$ROOT/scripts/pilot/check-exactly-once.py" \
  --pg-host 127.0.0.1 \
  --pg-port 5432 \
  --pg-user "$PG_USER" \
  --pg-db "$PG_DB" \
  --mailpit-api "http://127.0.0.1:$MAILPIT_API_PORT" \
  --allow-anomalies \
  --out "$EVIDENCE_DIR/exactly-once.json"

# Record run metadata (hygienic: load average only, no hostnames/users/other processes)
cat >"$EVIDENCE_DIR/rehearsal-meta.json" <<EOF
{
  "started_utc": "$START_UTC",
  "ended_utc": "$END_UTC",
  "duration_s": $DURATION,
  "offered_rps": $OFFERED_RPS,
  "publish_rps": $PUBLISH_RPS,
  "loadavg_end": "$(cat /proc/loadavg)",
  "public_diagnostics_http_code": $PUB_DIAG_CODE,
  "loopback_diagnostics_http_code": $LOOP_DIAG_CODE
}
EOF

echo "[rehearsal] Completed! Evidence written to $EVIDENCE_DIR"
