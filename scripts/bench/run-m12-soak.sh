#!/usr/bin/env bash
# M12 soak (docs/evidence/m12-bench/README.md): the same scripted Pusher load against LaraNet's standalone websocket
# server (benchmarks/LaraNet.BroadcastSoak "host") and against Laravel Reverb (conformance/laravel-reverb,
# `php artisan reverb:start`), one after the other, each for MINUTES at a fixed number of open sockets.
#   TARGETS="laranet reverb laranet-wks" SOCKETS=900 CHANNELS=10 RATE=10 MINUTES=30 OUT=docs/evidence/m12-bench scripts/bench/run-m12-soak.sh
# Reverb needs PHP 8.4 and Composer on PATH (a temporary nix shell, or Homebrew on macOS). The server runs on SERVER_CPUS (0-7,10-15), the
# client and dotnet-counters on RUNNER_CPUS (16-31). DOTNET_COUNTERS names the dotnet-counters binary (GC and heap of
# the LaraNet host every 10 s). macOS cannot pin (scripts/bench/bench-platform.sh): there both run unpinned, and Reverb's
# PHP runs under exec (no wrapper process), so the soak samples PHP's own RSS.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
. "$root/scripts/bench/bench-platform.sh"
out="${OUT:?set OUT}"
soak="$root/benchmarks/LaraNet.BroadcastSoak/bin/Release/net10.0/LaraNet.BroadcastSoak.dll"
sockets="${SOCKETS:-1000}" channels="${CHANNELS:-10}" rate="${RATE:-10}" minutes="${MINUTES:-30}"
server_cpus="${SERVER_CPUS:-0-7,10-15}" runner_cpus="${RUNNER_CPUS:-16-31}"
pin_cmd=() runner_pin=()
if [[ $bench_pinning == yes ]]; then pin_cmd=(taskset -c "$server_cpus"); runner_pin=(taskset -c "$runner_cpus"); else server_cpus=unpinned; runner_cpus=unpinned; fi
mkdir -p "$out"
wait_port() { for _ in $(seq 1 200); do (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null && return 0; sleep 0.1; done; echo "nothing on $1" >&2; return 1; }

for target in ${TARGETS:-laranet reverb}; do
  until load_at_most "${MAX_LOAD:-4}"; do sleep 15; done
  stamp=$(date -u +%FT%TZ)
  echo ">> $target $stamp load $(load_avg)"
  case "$target" in
    laranet|laranet-wks)
      # laranet: Server GC, as Publishing.App runs. laranet-wks: workstation (concurrent) GC, the console default.
      port=18085
      gc=1; [[ "$target" == laranet-wks ]] && gc=0
      DOTNET_gcServer=$gc ${pin_cmd[@]+"${pin_cmd[@]}"} dotnet "$soak" host "$port" > "$out/$target-server.log" 2>&1 &
      pid=$!
      ;;
    reverb)
      port=18086
      ( cd "$root/conformance/laravel-reverb"
        [ -d vendor ] || composer install --no-interaction --no-progress
        [ -f .env ] || { cp .env.example .env; php artisan key:generate --force --no-interaction >/dev/null; }
        php artisan config:clear >/dev/null )
      # Production settings; the array cache store, because the skeleton's sqlite file does not exist and Reverb checks
      # the cache for a restart signal.
      ( cd "$root/conformance/laravel-reverb" && APP_ENV=production APP_DEBUG=false CACHE_STORE=array \
          exec ${pin_cmd[@]+"${pin_cmd[@]}"} php artisan reverb:start --host=127.0.0.1 --port="$port" ) > "$out/$target-server.log" 2>&1 &
      pid=$!
      ;;
  esac
  wait_port "$port"
  counters=""
  if [[ "$target" == laranet* && -n "${DOTNET_COUNTERS:-}" ]]; then
    ${runner_pin[@]+"${runner_pin[@]}"} "$DOTNET_COUNTERS" collect -p "$pid" --refresh-interval 10 --format csv -o "$out/$target-counters.csv" \
      --counters System.Runtime > /dev/null 2>&1 &
    counters=$!
  fi
  { echo "# m12-soak $target | started $stamp load $(load_avg) rev $(git -C "$root" rev-parse --short HEAD) server pid $pid cpus $server_cpus client cpus $runner_cpus"
    pin "$runner_cpus" dotnet "$soak" soak --target "127.0.0.1:$port" --pid "$pid" --sockets "$sockets" --channels "$channels" \
      --rate "$rate" --minutes "$minutes" --out "$out/$target-soak.jsonl" --label "$target"
    echo "# exit $? finished $(date -u +%FT%TZ)"; } 2>&1 | tee "$out/$target-soak.txt"
  [[ -n "$counters" ]] && kill "$counters" 2>/dev/null || true
  kill -TERM "$pid" 2>/dev/null || true
  wait "$pid" 2>/dev/null || true
done
