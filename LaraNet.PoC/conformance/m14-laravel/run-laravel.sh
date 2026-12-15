#!/usr/bin/env bash
# M14 conformance: records Laravel's answers to cases.json in recorded/laravel.json.
# Tools (NixOS, temporary shell, no system change): PHP with intl, and Composer.
#   nix shell nixpkgs#php nixpkgs#phpPackages.composer -c ./run-laravel.sh
# Recorded with PHP 8.5.13 and ICU 73.2. Pinned in composer.lock: illuminate/* v12.77.0, nesbot/carbon 3,
# symfony/http-foundation. The ICU version decides currency symbols and percent spacing: record with the same one.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
[ -d vendor ] || composer install --no-interaction --no-progress
php -r 'echo "PHP ", PHP_VERSION, ", ICU ", INTL_ICU_VERSION, "\n";' >&2
php laravel.php > recorded/laravel.json
php currency-symbols.php > recorded/currency-symbols.txt
echo "recorded/laravel.json: $(grep -c '^    "' recorded/laravel.json) cases" >&2
