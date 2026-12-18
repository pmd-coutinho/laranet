#!/usr/bin/env bash
# M24 conformance: records Laravel 12's Crypt payloads (and its verdicts on LaraNet's), PHP serialize, the gate case table,
# the HTTP fake, retry and throw semantics, the exception handler's JSON, abort() and e() in recorded/laravel.json.
# Tools (NixOS, temporary shell, no system change):
#   nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c ./run-laravel.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
[ -d vendor ] || composer install --no-interaction --no-progress
mkdir -p recorded storage/framework/views storage/framework/cache storage/framework/sessions storage/logs bootstrap/cache
php -r 'echo "PHP ", PHP_VERSION, "\n";' >&2
COLUMNS=80 LINES=50 php laravel.php > recorded/laravel.json.tmp
mv recorded/laravel.json.tmp recorded/laravel.json
echo "recorded/laravel.json written" >&2
