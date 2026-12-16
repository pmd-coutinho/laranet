#!/usr/bin/env bash
# M12 differential run: the scripted client (differential.mjs) against Laravel Reverb 1.15.0 and against LaraNet,
# then compare.mjs diffs the transcripts and fails on any difference expected-differences.json does not list.
# Tools (NixOS, temporary shells, no system change): PHP 8.4 + Composer for Reverb, Node 22+ for the client.
#   nix shell nixpkgs#php84 nixpkgs#php84Packages.composer -c ./run.sh
# Reverb runs as a foreground process of this script and is stopped when it exits. LaraNet runs from the M12 AOT
# proof app in "serve" mode (LARANET_HOST=<path to a published binary> to use a Native AOT build).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
reverb_app="$here/../laravel-reverb"
proof="$here/../../tests/aot/LaraNet.Broadcasting.AotProof"
reverb_port="${REVERB_PORT:-18080}"
laranet_port="${LARANET_PORT:-18081}"

wait_for() {
  for _ in $(seq 1 100); do
    (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null && return 0
    sleep 0.1
  done
  echo "nothing listens on $1" >&2
  return 1
}

cd "$reverb_app"
[ -d vendor ] || composer install --no-interaction --no-progress
[ -f .env ] || { cp .env.example .env; php artisan key:generate --force --no-interaction >/dev/null; }
php artisan config:clear >/dev/null
php artisan reverb:start --host=127.0.0.1 --port="$reverb_port" >"$here/recorded/reverb-serve.log" 2>&1 &
reverb=$!
trap 'kill $reverb 2>/dev/null || true' EXIT
wait_for "$reverb_port"
node "$here/differential.mjs" "127.0.0.1:$reverb_port" "$here/recorded/reverb.json"
kill $reverb; wait $reverb 2>/dev/null || true

if [ -n "${LARANET_HOST:-}" ]; then
  "$LARANET_HOST" serve "$laranet_port" >"$here/recorded/laranet-serve.log" 2>&1 &
else
  dotnet build "$proof" -c Release -v quiet -nologo >/dev/null
  dotnet run --project "$proof" -c Release --no-build -- serve "$laranet_port" >"$here/recorded/laranet-serve.log" 2>&1 &
fi
laranet=$!
trap 'kill $laranet 2>/dev/null || true' EXIT
wait_for "$laranet_port"
node "$here/differential.mjs" "127.0.0.1:$laranet_port" "$here/recorded/laranet.json"
kill $laranet; wait $laranet 2>/dev/null || true

node "$here/compare.mjs" "$here/recorded/reverb.json" "$here/recorded/laranet.json" "$here/expected-differences.json"
