#!/usr/bin/env bash
# Browser suites: drive the publishing sample (samples/Publishing/Publishing.App) in Chromium with Playwright,
# against a throwaway schema in the laranet_test database.
#
#   m11  the Vue pages through Inertia (/inertia), once with client-side rendering only and once with the SSR server
#   m12  the live page (/inertia/live: broadcasting, Echo, Inertia live props) in two or three browsers at once, with
#        and without SSR. The websocket server runs inside the app process, on the app's port.
#   m17  the account pages (Blade and Vue), with the app's mail sent over SMTP to Mailpit, where the tests read it and
#        follow its links (verify an address, reset a password).
#
#   scripts/browser/run.sh m11                 # both modes
#   MODES=ssr scripts/browser/run.sh m12       # one mode (m11 and m12)
#   scripts/browser/run.sh m11 -g history      # extra arguments go to `playwright test`
#
# Needs: docker, Node 22 (from `nix shell nixpkgs#nodejs_22` unless NODE_CMD is set, for example NODE_CMD= to use
# the node on PATH), dotnet, and PostgreSQL reachable through `docker exec $PG_CONTAINER psql` (default laranet-pg;
# only a dedicated schema is created and dropped, the container itself is not changed). m17 also needs Mailpit
# (SMTP 127.0.0.1:19390, API 127.0.0.1:19391 by default).
#
# Browsers come from the Playwright Docker image (pinned below, matching @playwright/test in the suite's
# package.json). The container is named laranet-<suite>-playwright and removed after each run (--rm).
# m17 listens on port 19347 (M17's range 19340-19359) by default: do not run it while the xUnit suite runs
# AuthGuardM17Tests.
set -euo pipefail

name="${1:-}"
case "$name" in
  m11) port="${PORT:-19160}" modes="${MODES:-csr ssr}" ready_path=/inertia ;;
  m12) port="${PORT:-19170}" modes="${MODES:-csr ssr}" ready_path=/inertia ;;
  m17) port="${PORT:-19347}" modes=mail ready_path=/login ;;
  m27) exec bash "$(cd "$(dirname "$0")/../.." && pwd)/tests/browser/m27/run.sh" "${@:2}" ;;
  m28) exec bash "$(cd "$(dirname "$0")/../.." && pwd)/tests/browser/m28/run.sh" "${@:2}" ;;
  *) echo "usage: $0 m11|m12|m17|m27|m28 [playwright arguments]" >&2; exit 2 ;;
esac
shift

root="$(cd "$(dirname "$0")/../.." && pwd)"
app="$root/samples/Publishing/Publishing.App"
suite="$root/tests/browser/$name"
image="mcr.microsoft.com/playwright:v1.56.0-noble"
pg_container="${PG_CONTAINER:-laranet-pg}"
pg_user="${PG_USER:-$(id -un)}"
base_cs="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test;Username=$pg_user}"
mail_host="${MAILPIT_HOST:-127.0.0.1}"
mail_port="${MAILPIT_SMTP_PORT:-19390}"
mail_api="${MAILPIT_API:-http://127.0.0.1:19391}"
logs="$suite/test-results/logs"
# CPUs 8 and 9 of the development machine are faulty; CPU_PIN= runs unpinned (CI).
read -r -a pin <<<"${CPU_PIN-taskset -c 0-7,10-31}"
read -r -a node22 <<<"${NODE_CMD-nix shell nixpkgs#nodejs_22 -c}"

mkdir -p "$logs"
pids=()
schemas=()
cleanup() {
  for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
  for pid in "${pids[@]}"; do wait "$pid" 2>/dev/null || true; done
  for schema in "${schemas[@]}"; do
    docker exec "$pg_container" psql -q -U "$pg_user" -d laranet_test -c "SET client_min_messages=warning" -c "DROP SCHEMA IF EXISTS $schema CASCADE" >/dev/null || true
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

if [ "$name" = m17 ]; then
  curl -fsS -o /dev/null "$mail_api/api/v1/info" || { echo "Mailpit is not answering at $mail_api" >&2; exit 1; }
fi

echo "== frontend: npm ci, vite build (client and SSR)"
if may_npm_ci "$app"; then
  (cd "$app" && "${node22[@]}" npm ci --no-audit --no-fund)
fi
(cd "$app" && "${node22[@]}" npm run build)

echo "== app: Release build (copies public/build to the output)"
"${pin[@]}" dotnet build "$app/Publishing.App.csproj" -c Release -v quiet -nologo
dll="$app/bin/Release/net10.0/Publishing.App.dll"

echo "== suite: npm ci in the Playwright image"
if may_npm_ci "$suite"; then
  docker run --rm --name "laranet-$name-playwright" --user "$(id -u):$(id -g)" -e HOME=/tmp \
    -v "$suite:/work" -w /work "$image" npm ci --no-audit --no-fund
fi

status=0
for mode in $modes; do
  schema="${name}_browser_${mode}_$$"
  schemas+=("$schema")
  docker exec "$pg_container" psql -q -U "$pg_user" -d laranet_test -c "CREATE SCHEMA $schema" >/dev/null

  ssr_flag=0
  if [ "$mode" = ssr ]; then
    ssr_flag=1
    (cd "$app" && exec "${node22[@]}" node bootstrap/ssr/app.js) >"$logs/ssr-server.log" 2>&1 &
    pids+=("$!")
    wait_for "http://127.0.0.1:13714/health" 60
  fi

  app_env=("LARANET_INERTIA_SSR=$ssr_flag")
  if [ "$name" = m17 ]; then
    # APP_URL is the address the browser uses: the links in the mail point back at this app. A fixed APP_KEY keeps
    # signed links valid for the whole run (the app would otherwise pick a random one per process, also fine here).
    app_env+=(APP_URL="http://127.0.0.1:$port" APP_KEY="base64:$(head -c 32 /dev/urandom | base64)"
      MAIL_MAILER=smtp MAIL_HOST="$mail_host" MAIL_PORT="$mail_port" MAIL_FROM_ADDRESS="publishing@example.test")
  fi
  env "${app_env[@]}" "${pin[@]}" dotnet "$dll" --port "$port" \
    --connection-string "$base_cs;Search Path=$schema" --migrate >"$logs/app-$mode.log" 2>&1 &
  app_pid=$!
  pids+=("$app_pid")
  wait_for "http://127.0.0.1:$port$ready_path" 60

  echo "== playwright: $mode"
  output=()
  if [ "$name" != m17 ]; then output=(--output "test-results/$mode"); fi
  if ! docker run --rm --name "laranet-$name-playwright" --network host --user "$(id -u):$(id -g)" -e HOME=/tmp \
      -e BASE_URL="http://127.0.0.1:$port" -e LARANET_INERTIA_SSR=$ssr_flag -e MAILPIT_API="$mail_api" \
      -v "$suite:/work" -w /work "$image" npx playwright test "${output[@]}" "$@"; then
    status=1
  fi

  kill "$app_pid" 2>/dev/null || true
  wait "$app_pid" 2>/dev/null || true
  if [ "$mode" = ssr ]; then
    curl -fsS -o /dev/null "http://127.0.0.1:13714/shutdown" 2>/dev/null || true
  fi
done

exit $status
