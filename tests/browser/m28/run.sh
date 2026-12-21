#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../../.." && pwd -P)"
suite="$root/tests/browser/m28"
host_proj="$root/tests/hosts/LaraNet.Telescope.BrowserHost/LaraNet.Telescope.BrowserHost.csproj"
pulse_host_proj="$root/tests/hosts/LaraNet.Pulse.BrowserHost/LaraNet.Pulse.BrowserHost.csproj"
image="mcr.microsoft.com/playwright:v1.56.0-noble"
tmp="$(mktemp -d)"
local_pid=""
prod_pid=""
pulse_local_pid=""
pulse_prod_pid=""

cleanup() {
  local rc=$?
  if [ "$rc" -ne 0 ]; then
    for log in "$tmp/local.log" "$tmp/prod.log" "$tmp/pulse-local.log" "$tmp/pulse-prod.log"; do
      if [ -f "$log" ]; then
        echo "--- $(basename "$log") ---" >&2
        tail -n 60 "$log" >&2 || true
      fi
    done
  fi
  for pid in "$local_pid" "$prod_pid" "$pulse_local_pid" "$pulse_prod_pid"; do
    if [ -n "$pid" ]; then
      kill "$pid" 2>/dev/null || true
      wait "$pid" 2>/dev/null || true
    fi
  done
  rm -rf "$tmp"
}
trap cleanup EXIT

# Pick free local TCP ports so we never collide with other workers.
pick_port() {
  python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()'
}

local_port="${PORT:-$(pick_port)}"
prod_port="${PROD_PORT:-$(pick_port)}"
pulse_local_port="${PULSE_PORT:-$(pick_port)}"
pulse_prod_port="${PULSE_PROD_PORT:-$(pick_port)}"

read -r -a pin <<<"${CPU_PIN-taskset -c 0-7,10-31}"

echo "== M28 browser hosts: Release build"
${pin[@]+"${pin[@]}"} dotnet build "$host_proj" -c Release -v quiet --nologo
${pin[@]+"${pin[@]}"} dotnet build "$pulse_host_proj" -c Release -v quiet --nologo
host_dll="$root/tests/hosts/LaraNet.Telescope.BrowserHost/bin/Release/net10.0/LaraNet.Telescope.BrowserHost.dll"
pulse_host_dll="$root/tests/hosts/LaraNet.Pulse.BrowserHost/bin/Release/net10.0/LaraNet.Pulse.BrowserHost.dll"

echo "== Starting local Telescope host on 127.0.0.1:$local_port (seeded with XSS + watcher entries)"
${pin[@]+"${pin[@]}"} dotnet "$host_dll" --port "$local_port" --env local --db "$tmp/local.db" --seed >"$tmp/local.log" 2>&1 &
local_pid=$!

echo "== Starting production Telescope host on 127.0.0.1:$prod_port (no viewTelescope gate)"
${pin[@]+"${pin[@]}"} dotnet "$host_dll" --port "$prod_port" --env production --db "$tmp/prod.db" >"$tmp/prod.log" 2>&1 &
prod_pid=$!

echo "== Starting local Pulse host on 127.0.0.1:$pulse_local_port (seeded with XSS on all 9 cards + custom card)"
${pin[@]+"${pin[@]}"} dotnet "$pulse_host_dll" --port "$pulse_local_port" --env local --db "$tmp/pulse-local.db" --seed >"$tmp/pulse-local.log" 2>&1 &
pulse_local_pid=$!

echo "== Starting production Pulse host on 127.0.0.1:$pulse_prod_port (no viewPulse gate)"
${pin[@]+"${pin[@]}"} dotnet "$pulse_host_dll" --port "$pulse_prod_port" --env production --db "$tmp/pulse-prod.db" >"$tmp/pulse-prod.log" 2>&1 &
pulse_prod_pid=$!

wait_for() {
  for _ in $(seq 1 40); do
    if curl -fsS -o /dev/null "$1"; then return 0; fi
    sleep 0.25
  done
  echo "Timed out waiting for $1" >&2
  return 1
}

wait_for "http://127.0.0.1:$local_port/up"
wait_for "http://127.0.0.1:$prod_port/up"
wait_for "http://127.0.0.1:$pulse_local_port/up"
wait_for "http://127.0.0.1:$pulse_prod_port/up"

if [ ! -L "$suite/node_modules" ]; then
  docker run --rm --name laranet-m28-playwright --user "$(id -u):$(id -g)" -e HOME=/tmp \
    -v "$suite:/work" -w /work "$image" npm ci --no-audit --no-fund
fi

docker run --rm --name laranet-m28-playwright --network host --user "$(id -u):$(id -g)" -e HOME=/tmp \
  -e BASE_URL="http://127.0.0.1:$local_port" \
  -e PROD_URL="http://127.0.0.1:$prod_port" \
  -e PULSE_BASE_URL="http://127.0.0.1:$pulse_local_port" \
  -e PULSE_PROD_URL="http://127.0.0.1:$pulse_prod_port" \
  -v "$suite:/work" -w /work "$image" npx playwright test "$@"
