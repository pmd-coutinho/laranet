#!/usr/bin/env bash
# M17 phase 2 browser suite: drives the PoC app's account pages (Blade and Vue) in Chromium against a throwaway schema
# in the laranet_test database, with the app's mail sent over SMTP to Mailpit, where the tests read it and follow its
# links (verify an address, reset a password).
#
# Needs: docker, nix (for Node 22), dotnet, and the laranet-pg and laranet-mailpit containers running (the schema is
# created and dropped by this script; neither container is changed). Mailpit: SMTP 127.0.0.1:19390, API 127.0.0.1:19391.
#
#   scripts/run-m17-browser.sh            # the whole suite
#   scripts/run-m17-browser.sh -g vue     # extra arguments go to `playwright test`
#
# Port 19347 (M17's range 19340-19359) by default: do not run it while the xUnit suite runs AuthGuardM17Tests.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
app="$root/src/PoC.App"
suite="$root/tests/browser-m17"
image="mcr.microsoft.com/playwright:v1.56.0-noble"
port="${PORT:-19347}"
pg_container="${PG_CONTAINER:-laranet-pg}"
base_cs="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test;Username=pedrocoutinho}"
mail_host="${MAILPIT_HOST:-127.0.0.1}"
mail_port="${MAILPIT_SMTP_PORT:-19390}"
mail_api="${MAILPIT_API:-http://127.0.0.1:19391}"
logs="$suite/test-results/logs"
node22=(nix shell nixpkgs#nodejs_22 -c)
schema="m17_browser_$$"

mkdir -p "$logs"
app_pid=""
cleanup() {
  if [ -n "$app_pid" ]; then kill "$app_pid" 2>/dev/null || true; wait "$app_pid" 2>/dev/null || true; fi
  docker exec "$pg_container" psql -q -U pedrocoutinho -d laranet_test -c "DROP SCHEMA IF EXISTS $schema CASCADE" >/dev/null || true
}
trap cleanup EXIT

# See scripts/run-m11-browser.sh: never npm ci into a symlinked node_modules.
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

curl -fsS -o /dev/null "$mail_api/api/v1/info" || { echo "Mailpit is not answering at $mail_api" >&2; exit 1; }

echo "== frontend: npm ci, vite build (client and SSR)"
if may_npm_ci "$app"; then
  (cd "$app" && "${node22[@]}" npm ci --no-audit --no-fund)
fi
(cd "$app" && "${node22[@]}" npm run build)

echo "== app: Release build"
taskset -c 0-7,10-31 dotnet build "$app/PoC.App.csproj" -c Release -v quiet -nologo
dll="$app/bin/Release/net10.0/PoC.App.dll"

echo "== suite: npm ci in the Playwright image"
if may_npm_ci "$suite"; then
  docker run --rm --name laranet-m17-playwright --user "$(id -u):$(id -g)" -e HOME=/tmp \
    -v "$suite:/work" -w /work "$image" npm ci --no-audit --no-fund
fi

docker exec "$pg_container" psql -q -U pedrocoutinho -d laranet_test -c "CREATE SCHEMA $schema" >/dev/null
# APP_URL is the address the browser uses: the links in the mail point back at this app. A fixed APP_KEY keeps signed
# links valid for the whole run (the app would otherwise pick a random one per process, which is also fine here).
APP_URL="http://127.0.0.1:$port" APP_KEY="base64:$(head -c 32 /dev/urandom | base64)" \
MAIL_MAILER=smtp MAIL_HOST="$mail_host" MAIL_PORT="$mail_port" MAIL_FROM_ADDRESS="publishing@example.test" \
  taskset -c 0-7,10-31 dotnet "$dll" --port "$port" \
  --connection-string "$base_cs;Search Path=$schema" --migrate >"$logs/app.log" 2>&1 &
app_pid=$!
wait_for "http://127.0.0.1:$port/login" 60

echo "== playwright"
status=0
docker run --rm --name laranet-m17-playwright --network host --user "$(id -u):$(id -g)" -e HOME=/tmp \
  -e BASE_URL="http://127.0.0.1:$port" -e MAILPIT_API="$mail_api" \
  -v "$suite:/work" -w /work "$image" npx playwright test "$@" || status=1
exit $status
