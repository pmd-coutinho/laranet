#!/usr/bin/env bash
# M26 conformance: records Laravel 12's Str, Stringable, Arr, Collection, LazyCollection, Number,
# Lottery, Pipeline and Sleep outputs in recorded/laravel.json.
# Canonical environment: Linux with PHP 8.4.28 via `nix shell nixpkgs#php84 nixpkgs#php84Packages.composer`.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
[ -d vendor ] || composer install --no-interaction --no-progress
mkdir -p recorded
php -r 'echo "PHP ", PHP_VERSION, "\n";' >&2
php -d error_reporting='E_ALL & ~E_DEPRECATED' -d memory_limit=1G laravel.php > recorded/laravel.json.tmp
php -r 'json_decode(file_get_contents("recorded/laravel.json.tmp"), flags: JSON_THROW_ON_ERROR);'
mv recorded/laravel.json.tmp recorded/laravel.json
echo "recorded/laravel.json written" >&2
