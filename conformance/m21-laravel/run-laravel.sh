#!/usr/bin/env bash
# M21 conformance: records Laravel 12's routing, resource, JsonResource, JSON options and SSE answers in recorded/laravel.json.
# Tools (NixOS, temporary shell, no system change):
#   nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c ./run-laravel.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
[ -d vendor ] || composer install --no-interaction --no-progress
mkdir -p recorded
php -r 'echo "PHP ", PHP_VERSION, "\n";' >&2
php laravel.php > recorded/laravel.json.tmp
mv recorded/laravel.json.tmp recorded/laravel.json
echo "recorded/laravel.json written" >&2
