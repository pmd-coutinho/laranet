#!/usr/bin/env bash
# M25 conformance: records Laravel 12's request layer (TrimStrings, ConvertEmptyStringsToNull, TrustProxies, TrustHosts,
# ValidatePostSize, SetCacheHeaders, HandleCors over fruitcake/php-cors, middleware names, groups and priority,
# session flash data, Context and its job payload, Monolog's line format) in recorded/laravel.json.
# Tools (NixOS, temporary shell, no system change):
#   nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c ./run-laravel.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
[ -d vendor ] || composer install --no-interaction --no-progress
mkdir -p recorded storage/framework/views storage/framework/cache storage/framework/sessions storage/logs bootstrap/cache
php -r 'echo "PHP ", PHP_VERSION, "\n";' >&2
COLUMNS=80 LINES=50 php -d post_max_size=8M -d memory_limit=1G laravel.php > recorded/laravel.json.tmp
php -r 'json_decode(file_get_contents("recorded/laravel.json.tmp"), flags: JSON_THROW_ON_ERROR);'
mv recorded/laravel.json.tmp recorded/laravel.json
echo "recorded/laravel.json written" >&2
