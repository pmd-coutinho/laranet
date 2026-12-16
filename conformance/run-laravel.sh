#!/usr/bin/env bash
# M11 conformance: records the Laravel app's answers to scenarios.json in recorded/laravel.json.
# Tools (NixOS, temporary shells, no system change): PHP 8.4 + Composer, Node 22.
#   nix shell nixpkgs#php84 nixpkgs#php84Packages.composer nixpkgs#nodejs_22 -c ./run-laravel.sh
# Pinned: laravel/laravel v13.11.0 skeleton, laravel/framework v13.46.0, inertiajs/inertia-laravel 3.8.0 (composer.lock).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
app="$here/laravel-inertia"
port="${LARAVEL_PORT:-19150}"

cd "$app"
[ -d vendor ] || composer install --no-interaction --no-progress
if [ ! -f .env ]; then
  cp .env.example .env
fi
# Sessions in files and no database: the scenarios need neither migrations nor SQLite.
sed -i -e 's/^SESSION_DRIVER=.*/SESSION_DRIVER=file/' -e 's/^CACHE_STORE=.*/CACHE_STORE=file/' -e 's/^APP_DEBUG=.*/APP_DEBUG=false/' .env
grep -q "^INERTIA_DEVTOOLS_ENABLED=" .env || echo "INERTIA_DEVTOOLS_ENABLED=false" >> .env
grep -q '^APP_KEY=base64' .env || php artisan key:generate --force --no-interaction >/dev/null
php artisan config:clear >/dev/null

php artisan serve --host=127.0.0.1 --port="$port" --no-reload >"$here/recorded/laravel-serve.log" 2>&1 &
server=$!
trap 'kill $server 2>/dev/null || true' EXIT
for _ in $(seq 1 50); do
  curl -sf -o /dev/null "http://127.0.0.1:$port/up" && break
  sleep 0.2
done

node "$here/record-laravel.mjs" "http://127.0.0.1:$port" "$here/recorded/laravel.json"
