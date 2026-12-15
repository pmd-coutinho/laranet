#!/usr/bin/env bash
# M12 browser suite: the PoC app's live page (/inertia/live: broadcasting, Echo, Inertia live props) in two or three
# Chromium contexts at once, with client-side rendering only and with the Inertia SSR server, against a throwaway
# schema in the laranet_test database. The websocket server runs inside the app process, on the app's port.
#
# Needs: docker, nix (for Node 22), dotnet, and the laranet-pg container running (it is only read and written
# through a dedicated schema; the container itself is not changed).
#
#   scripts/run-m12-browser.sh            # both modes
#   MODES=ssr scripts/run-m12-browser.sh  # one mode
#   scripts/run-m12-browser.sh -g history  # extra arguments go to `playwright test`
#
# Browsers come from the Playwright Docker image (pinned below, matching @playwright/test in
# tests/browser-m12/package.json). The container is named laranet-m12-playwright and removed after each run (--rm).
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
app="$root/src/PoC.App"
suite="$root/tests/browser-m12"
image="mcr.microsoft.com/playwright:v1.56.0-noble"
port="${PORT:-19170}"
modes="${MODES:-csr ssr}"
pg_container="${PG_CONTAINER:-laranet-pg}"
base_cs="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test;Username=pedrocoutinho}"
logs="$suite/test-results/logs"
node22=(nix shell nixpkgs#nodejs_22 -c)

mkdir -p "$logs"
pids=()
schemas=()
cleanup() {
  for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
  for pid in "${pids[@]}"; do wait "$pid" 2>/dev/null || true; done
  for schema in "${schemas[@]}"; do
    docker exec "$pg_container" psql -q -U pedrocoutinho -d laranet_test -c "DROP SCHEMA IF EXISTS $schema CASCADE" >/dev/null || true
  done
}
trap cleanup EXIT

# npm ci deletes node_modules' contents before installing. When node_modules is a symlink (a scratch copy of the
# tree linked to another checkout's modules), that empties the other checkout's folder (seen in the M12 review's
# Verification 1). So a symlinked node_modules is used as it is and never reinstalled: refresh it in its own tree.
may_npm_ci() { # dir
  if [ -L "$1/node_modules" ]; then
    echo "   $1/node_modules is a symlink: not running npm ci (it would empty the linked folder); using it as it is"
    return 1
  fi
  return 0
}

wait_for() { # url, seconds
  for _ in $(seq 1 "$2"); do
    if curl -fsS -o /dev/null "$1" 2>/dev/null; then return 0; fi
    sleep 1
  done
  echo "timed out waiting for $1" >&2
  return 1
}

echo "== frontend: npm ci, vite build (client and SSR)"
if may_npm_ci "$app"; then
  (cd "$app" && "${node22[@]}" npm ci --no-audit --no-fund)
fi
(cd "$app" && "${node22[@]}" npm run build)

echo "== app: Release build (copies public/build to the output)"
taskset -c 0-7,10-31 dotnet build "$app/PoC.App.csproj" -c Release -v quiet -nologo
dll="$app/bin/Release/net10.0/PoC.App.dll"

echo "== suite: npm ci in the Playwright image"
if may_npm_ci "$suite"; then
  docker run --rm --name laranet-m12-playwright --user "$(id -u):$(id -g)" -e HOME=/tmp \
    -v "$suite:/work" -w /work "$image" npm ci --no-audit --no-fund
fi

status=0
for mode in $modes; do
  schema="m12_browser_${mode}_$$"
  schemas+=("$schema")
  docker exec "$pg_container" psql -q -U pedrocoutinho -d laranet_test -c "CREATE SCHEMA $schema" >/dev/null

  ssr_flag=0
  if [ "$mode" = ssr ]; then
    ssr_flag=1
    (cd "$app" && exec "${node22[@]}" node bootstrap/ssr/app.js) >"$logs/ssr-server.log" 2>&1 &
    pids+=("$!")
    wait_for "http://127.0.0.1:13714/health" 60
  fi

  LARANET_INERTIA_SSR=$ssr_flag taskset -c 0-7,10-31 dotnet "$dll" --port "$port" \
    --connection-string "$base_cs;Search Path=$schema" --migrate >"$logs/app-$mode.log" 2>&1 &
  app_pid=$!
  pids+=("$app_pid")
  wait_for "http://127.0.0.1:$port/inertia" 60

  echo "== playwright: $mode"
  if ! docker run --rm --name laranet-m12-playwright --network host --user "$(id -u):$(id -g)" -e HOME=/tmp \
      -e BASE_URL="http://127.0.0.1:$port" -e LARANET_INERTIA_SSR=$ssr_flag \
      -v "$suite:/work" -w /work "$image" npx playwright test --output "test-results/$mode" "$@"; then
    status=1
  fi

  kill "$app_pid" 2>/dev/null || true
  wait "$app_pid" 2>/dev/null || true
  if [ "$mode" = ssr ]; then
    curl -fsS -o /dev/null "http://127.0.0.1:13714/shutdown" 2>/dev/null || true
  fi
done

exit $status
