#!/usr/bin/env bash
# M16 benchmark (benchmark backlog): the queue harness of benchmarks/LaraNet.Backlog.Benchmarks, interleaved over the
# drivers, RUNS times each (default 3):
#   throughput: JOBS jobs queued with no worker running, then WORKERS workers drain them (jobs per second);
#   latency: RATE jobs per second for SECONDS with WORKERS workers running (dispatch-to-start P50/P90/P99).
# Drivers: LaraNet database (PostgreSQL), LaraNet redis, Hangfire on the same PostgreSQL (Hangfire.PostgreSql).
#   OUT=docs/evidence/m16-bench/macos scripts/bench/run-m16-queue.sh
set -uo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
. "$root/scripts/bench/bench-platform.sh"
out="${OUT:?set OUT}"
dll="$root/benchmarks/LaraNet.Backlog.Benchmarks/bin/Release/net10.0/LaraNet.Backlog.Benchmarks.dll"
runs="${RUNS:-3}" jobs="${JOBS:-5000}" workers="${WORKERS:-8}" rate="${RATE:-100}" seconds="${SECONDS_PER_RUN:-20}"
drivers="${DRIVERS:-database redis hangfire}"
mkdir -p "$out"
for ((i=1; i<=runs; i++)); do
  # Rotate the driver order each run, so no driver always goes first.
  set -- $drivers; order=("$@"); n=${#order[@]}
  rotated=(); for ((k=0; k<n; k++)); do rotated+=("${order[$(( (k + i - 1) % n ))]}"); done
  for mode in throughput latency; do
    for driver in "${rotated[@]}"; do
      until load_at_most "${MAX_LOAD:-4}"; do sleep 10; done
      if [[ $mode == throughput ]]; then args=(queue throughput "$driver" "$jobs" "$workers")
      else args=(queue latency "$driver" "$rate" "$seconds" "$workers"); fi
      echo "# m16 $mode $driver run $i | $(date -u +%FT%TZ) load $(load_avg) rev $(git -C "$root" rev-parse --short HEAD)" | tee -a "$out/queue-$mode.txt"
      dotnet "$dll" "${args[@]}" 2>&1 | tee -a "$out/queue-$mode.txt" | grep RESULT
    done
  done
done
