#!/usr/bin/env bash
# Benchmark backlog (M11-M18): publishing API regression, a base Publishing.App build (BASE_DLL) against a later build
# (CURRENT_DLL, default this tree's Release build),
# on the M9 sets: inmemory (64 workers), data through the Data Package (32 workers, pool 32) and policy (16 workers,
# pool 32). Same protocol as scripts/bench/run-m9-bench.sh, plus CPU pinning for the failing core (CPUs 8 and 9):
# the runner runs on SERVER-free CPUs (RUNNER_CPUS, default 16-31, the E-cores) and every host on SERVER_CPUS
# (default 0-7,10-15, the P-cores without core 4). Odd runs start with the current build, even runs (-rev) reversed.
# Waits for a 1-minute load average of at most MAX_LOAD (default 2) before each run.
set -uo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
. "$root/scripts/bench/bench-platform.sh"
out="${OUT:?set OUT to the evidence folder}"
runner="$root/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"
poc="${CURRENT_DLL:-$root/samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll}"
base="${BASE_DLL:?set BASE_DLL to the base Publishing.App.dll}"
conn="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test}"
warmup="${WARMUP:-5}" duration="${DURATION:-10}"
first="${FIRST_RUN:-1}" last="${LAST_RUN:-12}"
sets="${SETS:-inmemory data policy}"
if [[ $bench_pinning == yes ]]; then
  runner_cpus="${RUNNER_CPUS:-16-31}"
  export LARANET_BENCH_SERVER_CPUS="${SERVER_CPUS:-0-7,10-15}"
else
  runner_cpus=unpinned
  unset LARANET_BENCH_SERVER_CPUS
fi
max_load="${MAX_LOAD:-2}"
mkdir -p "$out"

for ((i=first; i<=last; i++)); do
  reverse=$(( (i - 1) % 2 ))
  for set in $sets; do
    case "$set" in
      inmemory) args=(64 "$warmup" "$duration" --suite inmemory --baseline-build "$base") ;;
      data)     args=(32 "$warmup" "$duration" --suite data --baseline-build "$base" --db-max-pool-size 32 --connection-string "$conn") ;;
      policy)   args=(16 "$warmup" "$duration" --suite policy --baseline-build "$base" --db-max-pool-size 32 --connection-string "$conn") ;;
      *) echo "unknown set $set" >&2; exit 2 ;;
    esac
    ((reverse)) && args+=(--reverse-order)
    name=$(printf "%s-run%02d%s" "$set" "$i" "$( ((reverse)) && echo -rev )")
    [[ -e "$out/$name.txt" ]] && { echo "exists: $name (keep every run; choose FIRST_RUN)" >&2; exit 2; }
    until load_at_most "$max_load"; do sleep 15; done
    echo ">> $name $(date -u +%FT%TZ)"
    { echo "# backlog-ab $set | started $(date -u +%FT%TZ) runner-rev $(git -C "$root" rev-parse --short HEAD) current $(git -C "$(dirname "$poc")" rev-parse --short HEAD 2>/dev/null || echo ?) base $(git -C "$(dirname "$base")" rev-parse --short HEAD 2>/dev/null || echo ?) load $(load_avg) runner-cpus $runner_cpus server-cpus ${LARANET_BENCH_SERVER_CPUS:-unpinned}"
      pin "$runner_cpus" dotnet "$runner" "$poc" "${args[@]}"
      echo "# exit $? finished $(date -u +%FT%TZ)"; } 2>&1 | tee "$out/$name.txt"
  done
done
