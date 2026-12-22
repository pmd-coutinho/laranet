#!/usr/bin/env bash
# End-to-end verification of the laranet-vue dotnet new template.
# Packs all 6 LaraNet packages into an isolated scratch folder with its own NUGET_PACKAGES
# cache and never clears ~/.nuget/packages.
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd -P)"
version="${LARANET_E2E_VERSION:-0.0.0-e2e}"
tmp="$(mktemp -d)"
pg_db="laranet_m27_e2e_$$"
pg_created=0
pg_app_pid=""

cleanup() {
  if [ -n "$pg_app_pid" ]; then
    kill "$pg_app_pid" 2>/dev/null || true
    wait "$pg_app_pid" 2>/dev/null || true
  fi
  if [ "$pg_created" -eq 1 ]; then
    if command -v docker >/dev/null 2>&1 && docker exec laranet-pg pg_isready -U "${PGUSER:-pedrocoutinho}" >/dev/null 2>&1; then
      docker exec laranet-pg psql -U "${PGUSER:-pedrocoutinho}" -d postgres -c "DROP DATABASE IF EXISTS \"$pg_db\" WITH (FORCE);" >/dev/null 2>&1 || true
    elif command -v psql >/dev/null 2>&1; then
      PGHOST="${PGHOST:-127.0.0.1}" PGPORT="${PGPORT:-5432}" PGUSER="${PGUSER:-pedrocoutinho}" \
        psql -d postgres -c "DROP DATABASE IF EXISTS \"$pg_db\" WITH (FORCE);" >/dev/null 2>&1 || true
    fi
  fi
  rm -rf "$tmp"
}
trap cleanup EXIT

mkdir -p "$tmp/packages" "$tmp/nuget-cache" "$tmp/cli-home" "$tmp/app" "$tmp/app-pg"

if [ "${CPU_PIN+set}" = "set" ]; then
  read -r -a pin <<<"$CPU_PIN"
elif command -v taskset >/dev/null 2>&1; then
  pin=(taskset -c 0-7,10-31)
else
  pin=()
fi

export NUGET_PACKAGES="$tmp/nuget-cache"
export DOTNET_CLI_HOME="$tmp/cli-home"
export DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

echo "== Packing LaraNet packages ($version) into scratch feed"
for proj in \
  src/LaraNet.Core/LaraNet.Core.csproj \
  src/LaraNet.Data/LaraNet.Data.csproj \
  src/LaraNet.Storage/LaraNet.Storage.csproj \
  src/LaraNet.Mail/LaraNet.Mail.csproj \
  src/LaraNet.Testing/LaraNet.Testing.csproj \
  src/LaraNet.Templates/LaraNet.Templates.csproj; do
  ${pin[@]+"${pin[@]}"} dotnet pack "$root/$proj" -c Release \
    -p:LaraNetPackageVersion="$version" \
    -o "$tmp/packages" --nologo
done

echo "== Installing LaraNet.Templates from scratch feed"
${pin[@]+"${pin[@]}"} dotnet new install "$tmp/packages/LaraNet.Templates.$version.nupkg" --force

echo "== Instantiating laranet-vue (sqlite)"
${pin[@]+"${pin[@]}"} dotnet new laranet-vue -n SmokeApp -o "$tmp/app" \
  --laranetVersion "$version" --feed "$tmp/packages" --force

echo "== Instantiating laranet-vue (postgres)"
${pin[@]+"${pin[@]}"} dotnet new laranet-vue -n SmokeAppPg -o "$tmp/app-pg" \
  --database postgres --laranetVersion "$version" --feed "$tmp/packages" --force

echo "== Instantiating laranet-vue (sqlite, --noRegister --noTwoFactor)"
${pin[@]+"${pin[@]}"} dotnet new laranet-vue -n SmokeAppClosed -o "$tmp/app-closed" \
  --noRegister --noTwoFactor --laranetVersion "$version" --feed "$tmp/packages" --force

echo "== Security hygiene assertions"
if [ -f "$tmp/app/.env" ]; then
  echo "FAIL: .env was shipped inside template!" >&2
  exit 1
fi
if ! grep -q '^APP_KEY=$' "$tmp/app/.env.example"; then
  echo "FAIL: .env.example must contain an empty APP_KEY=!" >&2
  exit 1
fi
for generated in "$tmp/app" "$tmp/app-pg" "$tmp/app-closed"; do
  if grep -rnIE '^\s*(<!--|//|##?)?\s*#(if|else|elseif|elif|endif)\b|#endif' "$generated" --exclude-dir=node_modules; then
    echo "FAIL: template conditionals left in $generated!" >&2
    exit 1
  fi
done
if ! grep -q '^DB_CONNECTION=sqlite$' "$tmp/app/.env.example" || grep -q '^DB_HOST=' "$tmp/app/.env.example"; then
  echo "FAIL: the sqlite app's .env.example must hold only the SQLite settings!" >&2
  exit 1
fi
if ! grep -q '^DB_CONNECTION=pgsql$' "$tmp/app-pg/.env.example" || grep -q 'database.sqlite' "$tmp/app-pg/.env.example"; then
  echo "FAIL: the postgres app's .env.example must hold only the PostgreSQL settings!" >&2
  exit 1
fi
if grep -rnE '(<link[^>]+href="https?://|<script[^>]+src="https?://|@import\s+["\x27]https?://)' "$tmp/app/resources" 2>/dev/null; then
  echo "FAIL: External CDN resource found in resources/!" >&2
  exit 1
fi

# --noRegister and --noTwoFactor leave the features out entirely, not just hidden.
for absent in resources/js/pages/auth/Register.vue resources/js/routes/register resources/js/pages/auth/TwoFactorChallenge.vue \
  resources/js/components/TwoFactorSetupModal.vue resources/js/composables/useTwoFactorAuth.ts resources/js/routes/two-factor; do
  if [ -e "$tmp/app-closed/$absent" ]; then
    echo "FAIL: $absent exists in the --noRegister --noTwoFactor app!" >&2
    exit 1
  fi
done
if grep -rnE '"/register"|RegisteredUserController|two-factor-challenge|/user/two-factor' "$tmp/app-closed/routes" "$tmp/app-closed/app" "$tmp/app-closed/resources/js"; then
  echo "FAIL: registration or two-factor code left in the --noRegister --noTwoFactor app!" >&2
  exit 1
fi

echo "== Frontend build (npm ci + vue-tsc + vite build)"
if [ -f "$tmp/app/package-lock.json" ]; then
  (cd "$tmp/app" && npm ci --no-audit --no-fund && npx vue-tsc --noEmit && npm run build)
  if grep -rnE '(<link[^>]+href="https?://|<script[^>]+src="https?://|@import\s+["\x27]https?://)' "$tmp/app/wwwroot/build" 2>/dev/null; then
    echo "FAIL: External CDN resource found in wwwroot/build/!" >&2
    exit 1
  fi
fi

echo "== Frontend type check and build of the --noRegister --noTwoFactor app"
(cd "$tmp/app-closed" && npm ci --no-audit --no-fund && npx vue-tsc --noEmit && npm run build)

echo "== Building SmokeApp (sqlite) in Release with -warnaserror"
${pin[@]+"${pin[@]}"} dotnet build "$tmp/app/SmokeApp.slnx" -c Release -warnaserror --nologo

echo "== Building SmokeAppPg (postgres) in Release with -warnaserror"
${pin[@]+"${pin[@]}"} dotnet build "$tmp/app-pg/SmokeAppPg.slnx" -c Release -warnaserror --nologo

echo "== Building SmokeAppClosed (sqlite, --noRegister --noTwoFactor) in Release with -warnaserror"
${pin[@]+"${pin[@]}"} dotnet build "$tmp/app-closed/SmokeAppClosed.slnx" -c Release -warnaserror --nologo

# make:test writes into the kit's own test project, and the generated feature test passes as generated.
make_test_passes() {
  local dir="$1" name="$2"
  echo "== make:test on $name: the generated feature test passes"
  (cd "$dir" && ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- make:test GeneratedExampleTest)
  if [ ! -f "$dir/tests/$name.Tests/Feature/GeneratedExampleTest.cs" ]; then
    echo "FAIL: make:test did not write into tests/$name.Tests/Feature!" >&2
    exit 1
  fi
  ${pin[@]+"${pin[@]}"} dotnet test "$dir/tests/$name.Tests/$name.Tests.csproj" -c Release --nologo --filter "FullyQualifiedName~GeneratedExampleTest" | tee "$tmp/make-test-$name.txt"
  if ! grep -q 'Passed!' "$tmp/make-test-$name.txt" || grep -qi 'aborted' "$tmp/make-test-$name.txt"; then
    echo "FAIL: the test generated by make:test did not pass in $name!" >&2
    exit 1
  fi
}

echo "== Running generated SmokeAppClosed tests (/register and the two-factor routes answer 404)"
closed_test_out="$tmp/closed-test-output.txt"
${pin[@]+"${pin[@]}"} dotnet test "$tmp/app-closed/tests/SmokeAppClosed.Tests/SmokeAppClosed.Tests.csproj" -c Release --no-build --nologo | tee "$closed_test_out"
if grep -qi 'aborted' "$closed_test_out"; then
  echo "FAIL: Test host aborted!" >&2
  exit 1
fi

make_test_passes "$tmp/app-closed" SmokeAppClosed

echo "== Running key:generate and migrate on SmokeApp"
cp "$tmp/app/.env.example" "$tmp/app/.env"
(cd "$tmp/app" && ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- key:generate)
if ! grep -q '^APP_KEY=base64:' "$tmp/app/.env"; then
  echo "FAIL: key:generate did not populate APP_KEY!" >&2
  exit 1
fi
(cd "$tmp/app" && ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- migrate)

echo "== Running generated SmokeApp tests"
test_out="$tmp/test-output.txt"
${pin[@]+"${pin[@]}"} dotnet test "$tmp/app/tests/SmokeApp.Tests/SmokeApp.Tests.csproj" -c Release --no-build --nologo | tee "$test_out"
if grep -qi 'aborted' "$test_out"; then
  echo "FAIL: Test host aborted!" >&2
  exit 1
fi
make_test_passes "$tmp/app" SmokeApp

echo "== Production boot check (missing APP_KEY must fail clearly)"
if (cd "$tmp/app" && APP_ENV=production APP_KEY="" ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- --port 0 >"$tmp/prod-fail.log" 2>&1); then
  echo "FAIL: Production boot succeeded without APP_KEY!" >&2
  exit 1
fi
if ! grep -qi 'encryption key' "$tmp/prod-fail.log"; then
  echo "FAIL: Production missing APP_KEY error message unclear:" >&2
  cat "$tmp/prod-fail.log" >&2
  exit 1
fi

pg_user="${PGUSER:-pedrocoutinho}"
pg_host="${PGHOST:-127.0.0.1}"
pg_port="${PGPORT:-5432}"
pg_pass="${PGPASSWORD:-}"
pg_cmd=""
if command -v docker >/dev/null 2>&1 && docker exec laranet-pg pg_isready -U "$pg_user" >/dev/null 2>&1; then
  pg_cmd="docker"
elif command -v psql >/dev/null 2>&1 && PGHOST="$pg_host" PGPORT="$pg_port" PGUSER="$pg_user" PGPASSWORD="$pg_pass" psql -d postgres -c "SELECT 1" >/dev/null 2>&1; then
  pg_cmd="psql"
fi

if [ -n "$pg_cmd" ]; then
  echo "== PostgreSQL E2E (migrate + tests + live requests on $pg_db)"
  if [ "$pg_cmd" = "docker" ]; then
    docker exec laranet-pg psql -U "$pg_user" -d postgres -c "CREATE DATABASE \"$pg_db\";" >/dev/null
  else
    PGHOST="$pg_host" PGPORT="$pg_port" PGUSER="$pg_user" PGPASSWORD="$pg_pass" \
      psql -d postgres -c "CREATE DATABASE \"$pg_db\";" >/dev/null
  fi
  pg_created=1

  cp "$tmp/app-pg/.env.example" "$tmp/app-pg/.env"
  (cd "$tmp/app-pg" && ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- key:generate)

  export DB_HOST="$pg_host"
  export DB_PORT="$pg_port"
  export DB_DATABASE="$pg_db"
  export DB_USERNAME="$pg_user"
  export DB_PASSWORD="$pg_pass"

  (cd "$tmp/app-pg" && ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- migrate)

  echo "== Running generated SmokeAppPg tests on PostgreSQL"
  pg_test_out="$tmp/pg-test-output.txt"
  ${pin[@]+"${pin[@]}"} dotnet test "$tmp/app-pg/tests/SmokeAppPg.Tests/SmokeAppPg.Tests.csproj" -c Release --no-build --nologo | tee "$pg_test_out"
  if grep -qi 'aborted' "$pg_test_out"; then
    echo "FAIL: PostgreSQL test host aborted!" >&2
    exit 1
  fi

  echo "== Running live HTTP checks against SmokeAppPg (register, logout, login, session reuse)"
  free_port="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"
  (cd "$tmp/app-pg" && \
    QUEUE_CONNECTION=sync \
    APP_URL="http://127.0.0.1:$free_port" \
    ${pin[@]+"${pin[@]}"} dotnet run --no-build -c Release -- --port "$free_port") >"$tmp/pg-app.log" 2>&1 &
  pg_app_pid=$!

  ready=0
  for _ in $(seq 1 40); do
    if curl -fsS -o /dev/null "http://127.0.0.1:$free_port/up"; then
      ready=1
      break
    fi
    sleep 0.5
  done
  if [ "$ready" -ne 1 ]; then
    echo "FAIL: SmokeAppPg did not become ready on port $free_port:" >&2
    cat "$tmp/pg-app.log" >&2
    exit 1
  fi

  xsrf_from() {
    awk '$6 == "XSRF-TOKEN" {print $7}' "$1" | tail -n 1 | python3 -c "import sys, urllib.parse; print(urllib.parse.unquote(sys.stdin.read().strip()))"
  }

  # 1. GET /login #1 (creates session) and #2 (loads session from PostgresSessionStore)
  st1="$(curl -sS -H "X-Inertia: true" -c "$tmp/pg-cookies.txt" -o /dev/null -w "%{http_code}" "http://127.0.0.1:$free_port/login")"
  st2="$(curl -sS -H "X-Inertia: true" -b "$tmp/pg-cookies.txt" -c "$tmp/pg-cookies.txt" -o /dev/null -w "%{http_code}" "http://127.0.0.1:$free_port/login")"
  if [ "$st1" != "200" ] || [ "$st2" != "200" ]; then
    echo "FAIL: PostgresSessionStore GET /login failed ($st1 / $st2):" >&2
    cat "$tmp/pg-app.log" >&2
    exit 1
  fi

  # 2. POST /register (identity PK insert + session regeneration)
  xsrf="$(xsrf_from "$tmp/pg-cookies.txt")"
  st_reg="$(curl -sS -H "X-Inertia: true" -H "Content-Type: application/json" -H "X-XSRF-TOKEN: $xsrf" \
    -b "$tmp/pg-cookies.txt" -c "$tmp/pg-cookies.txt" \
    -d '{"name":"Pg User","email":"pg@example.com","password":"password123","password_confirmation":"password123"}' \
    -o /dev/null -w "%{http_code}" "http://127.0.0.1:$free_port/register")"
  if [ "$st_reg" != "302" ] && [ "$st_reg" != "303" ]; then
    echo "FAIL: PostgreSQL POST /register returned $st_reg:" >&2
    cat "$tmp/pg-app.log" >&2
    exit 1
  fi

  # 3. GET /settings/profile (session reuse while authenticated)
  st_prof="$(curl -sS -H "X-Inertia: true" -b "$tmp/pg-cookies.txt" -c "$tmp/pg-cookies.txt" \
    -o /dev/null -w "%{http_code}" "http://127.0.0.1:$free_port/settings/profile")"
  if [ "$st_prof" != "200" ]; then
    echo "FAIL: PostgreSQL authenticated session reuse returned $st_prof:" >&2
    cat "$tmp/pg-app.log" >&2
    exit 1
  fi

  # 4. POST /logout then POST /login
  xsrf="$(xsrf_from "$tmp/pg-cookies.txt")"
  st_out="$(curl -sS -H "X-Inertia: true" -H "Content-Type: application/json" -H "X-XSRF-TOKEN: $xsrf" \
    -b "$tmp/pg-cookies.txt" -c "$tmp/pg-cookies.txt" -d '{}' \
    -o /dev/null -w "%{http_code}" "http://127.0.0.1:$free_port/logout")"
  curl -sS -H "X-Inertia: true" -b "$tmp/pg-cookies.txt" -c "$tmp/pg-cookies.txt" -o /dev/null "http://127.0.0.1:$free_port/login"
  xsrf="$(xsrf_from "$tmp/pg-cookies.txt")"
  st_in="$(curl -sS -H "X-Inertia: true" -H "Content-Type: application/json" -H "X-XSRF-TOKEN: $xsrf" \
    -b "$tmp/pg-cookies.txt" -c "$tmp/pg-cookies.txt" \
    -d '{"email":"pg@example.com","password":"password123"}' \
    -o /dev/null -w "%{http_code}" "http://127.0.0.1:$free_port/login")"
  st_prof2="$(curl -sS -H "X-Inertia: true" -b "$tmp/pg-cookies.txt" -c "$tmp/pg-cookies.txt" \
    -o /dev/null -w "%{http_code}" "http://127.0.0.1:$free_port/settings/profile")"
  if [ "$st_out" != "302" ] && [ "$st_out" != "303" ] || [ "$st_in" != "302" ] && [ "$st_in" != "303" ] || [ "$st_prof2" != "200" ]; then
    echo "FAIL: PostgreSQL logout/login/session-reuse failed (out=$st_out in=$st_in prof=$st_prof2):" >&2
    cat "$tmp/pg-app.log" >&2
    exit 1
  fi

  kill "$pg_app_pid" 2>/dev/null || true
  wait "$pg_app_pid" 2>/dev/null || true
  pg_app_pid=""
  echo "PASS: PostgreSQL E2E checks succeeded."
else
  echo "NOTE: PostgreSQL not reachable; skipping live PostgreSQL E2E."
fi

echo "PASS: laranet-vue template E2E succeeded."
