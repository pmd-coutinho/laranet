#!/usr/bin/env bash
# M17 conformance: records Laravel's answers in recorded/laravel.json (see laravel.php).
# Tools (NixOS, temporary shell, no system change):
#   nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c ./run-laravel.sh
# Pinned in composer.lock: laravel/framework v12.77.0, laravel/sanctum v4.5.0. Recorded with PHP 8.4.
# Order for a full refresh: run this once (Laravel's hashes), then the .NET test with LARANET_RECORD_M17=1
# (writes recorded/laranet.json), then this again (Laravel checks LaraNet's output).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here"
[ -d vendor ] || composer install --no-interaction --no-progress
php -r 'echo "PHP ", PHP_VERSION, "\n";' >&2
php laravel.php > recorded/laravel.json.tmp
mv recorded/laravel.json.tmp recorded/laravel.json
echo "recorded/laravel.json written" >&2
# Phase 2: password reset and email verification (passwords.php).
php passwords.php > recorded/passwords.json.tmp
mv recorded/passwords.json.tmp recorded/passwords.json
echo "recorded/passwords.json written" >&2
