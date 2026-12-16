#!/usr/bin/env bash
# Review m2: the time of POST /forgot-password for a sent link, an unknown address and a throttled one, on the live
# publishing app (PostgreSQL, bcrypt 12, SMTP to Mailpit), interleaved. Needs laranet-pg and laranet-mailpit running;
# creates and drops its own schema. Port 19348 (M17's range). Prints one line per request, then the summary.
set -euo pipefail
root="$(cd "$(dirname "$0")/../../.." && pwd)"
app="$root/src/PoC.App"
port="${PORT:-19348}"
n="${N:-16}"
schema="m17_timing_$$"
base_cs="Host=127.0.0.1;Port=5432;Database=laranet_test;Username=pedrocoutinho"
work="$(mktemp -d)"
app_pid=""
cleanup() {
  if [ -n "$app_pid" ]; then kill "$app_pid" 2>/dev/null || true; wait "$app_pid" 2>/dev/null || true; fi
  docker exec laranet-pg psql -q -U pedrocoutinho -d laranet_test -c "DROP SCHEMA IF EXISTS $schema CASCADE" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

taskset -c 0-7,10-31 dotnet build "$app/PoC.App.csproj" -c Release -v quiet -nologo >/dev/null
docker exec laranet-pg psql -q -U pedrocoutinho -d laranet_test -c "CREATE SCHEMA $schema" >/dev/null
APP_URL="http://127.0.0.1:$port" APP_KEY="base64:$(head -c 32 /dev/urandom | base64)" \
MAIL_MAILER=smtp MAIL_HOST=127.0.0.1 MAIL_PORT=19390 MAIL_FROM_ADDRESS="publishing@example.test" \
  taskset -c 0-7,10-31 dotnet "$app/bin/Release/net10.0/PoC.App.dll" --port "$port" \
  --connection-string "$base_cs;Search Path=$schema" --migrate >"$work/app.log" 2>&1 &
app_pid=$!
for _ in $(seq 1 60); do curl -fsS -o /dev/null "http://127.0.0.1:$port/login" 2>/dev/null && break; sleep 1; done

for i in $(seq 1 "$n"); do
  docker exec laranet-pg psql -q -U pedrocoutinho -d laranet_test -c \
    "INSERT INTO $schema.authors (name, email, password, email_verified_at) SELECT 'Timing $i', 'timing$i@example.test', password, now() FROM $schema.authors WHERE password IS NOT NULL LIMIT 1" >/dev/null
done

post() { # email -> milliseconds
  local jar="$work/jar.$RANDOM" token
  token="$(curl -fsS -c "$jar" -b "$jar" "http://127.0.0.1:$port/forgot-password" | grep -o 'name="_token" value="[^"]*"' | head -1 | sed 's/.*value="//;s/"$//')"
  curl -sS -o /dev/null -c "$jar" -b "$jar" -w '%{time_total}' --data-urlencode "_token=$token" --data-urlencode "email=$1" \
    "http://127.0.0.1:$port/forgot-password" | awk '{printf "%.1f", $1 * 1000}'
}

post "warmup@example.test" >/dev/null; post "timing1@example.test" >/dev/null # JIT and pools; timing1 is now throttled
for i in $(seq 2 "$n"); do
  echo "sent $(post "timing$i@example.test")"
  echo "unknown $(post "nobody$i@example.test")"
  echo "throttled $(post "timing1@example.test")"
done | tee "$work/times"
echo "-- answer: count median min max (ms)"
for kind in sent unknown throttled; do
  grep "^$kind " "$work/times" | awk '{print $2}' | sort -n | awk -v k="$kind" '{a[NR]=$1} END {m=(NR%2)?a[(NR+1)/2]:(a[NR/2]+a[NR/2+1])/2; printf "%s %d %.1f %.1f %.1f\n", k, NR, m, a[1], a[NR]}'
done
