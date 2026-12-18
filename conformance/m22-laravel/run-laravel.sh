#!/usr/bin/env bash
# M22 conformance: records Laravel 12's .env, env(), config, console, scheduler, cron and maintenance answers in
# recorded/laravel.json (see laravel.php).
# Tools (NixOS, temporary shell, no system change):
#   nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c ./run-laravel.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
# Laravel's writable folders (ignored by git, so a fresh clone has none).
mkdir -p storage/framework/views storage/framework/cache storage/framework/sessions storage/logs bootstrap/cache
[ -d vendor ] || composer install --no-interaction --no-progress
composer dump-autoload -q
mkdir -p recorded
php -r 'echo "PHP ", PHP_VERSION, "\n";' >&2
php -d memory_limit=1G laravel.php > recorded/laravel.json.tmp
mv recorded/laravel.json.tmp recorded/laravel.json
echo "recorded/laravel.json written" >&2
