#!/usr/bin/env bash
# Benchmark backlog: one load-runner suite on this tree's Publishing.App build (or CURRENT_DLL), paired and interleaved like
# scripts/bench/run-m10-bench.sh: odd runs start with the suite's candidate host, even runs (-rev) with its reference.
#   SUITE=cache   (M13: null cache store against the array store, the post lists)
#   SUITE=inertia (M11: Inertia first visit, JSON visit and partial reload, A/A)
#   SUITE=pages BASE_DLL=... (M14/M17: the M10 pages of two builds; set LARANET_BENCH_CACHE_STORE=null, because
#     the runner reseeds between scenarios and an M13+ build would serve its cached post list)
#   SUITE=data|policy|web BASE_DLL=... (two builds)
# CPU pinning (Linux only; macOS cannot pin, see scripts/bench/bench-platform.sh) as scripts/bench/run-backlog-ab.sh: runner on RUNNER_CPUS (16-31), hosts on SERVER_CPUS (0-7,10-15).
set -uo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
. "$root/scripts/bench/bench-platform.sh"
out="${OUT:?set OUT to the evidence folder}"
suite="${SUITE:?set SUITE}"
runner="$root/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"
poc="${CURRENT_DLL:-$root/samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll}"
conn="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test}"
warmup="${WARMUP:-5}" duration="${DURATION:-10}" workers="${WORKERS:-32}"
first="${FIRST_RUN:-1}" last="${LAST_RUN:-12}"
prefix="${PREFIX:-$suite}"
if [[ $bench_pinning == yes ]]; then
  runner_cpus="${RUNNER_CPUS:-16-31}"
  export LARANET_BENCH_SERVER_CPUS="${SERVER_CPUS:-0-7,10-15}"
else
  runner_cpus=unpinned
  unset LARANET_BENCH_SERVER_CPUS
fi
max_load="${MAX_LOAD:-4}"
mkdir -p "$out"
for ((i=first; i<=last; i++)); do
  reverse=$(( (i - 1) % 2 ))
  args=("$workers" "$warmup" "$duration" --suite "$suite" --db-max-pool-size 32 --connection-string "$conn")
  [[ -n "${BASE_DLL:-}" ]] && args+=(--baseline-build "$BASE_DLL")
  ((reverse)) && args+=(--reverse-order)
  name=$(printf "%s-run%02d%s" "$prefix" "$i" "$( ((reverse)) && echo -rev )")
  [[ -e "$out/$name.txt" ]] && { echo "exists: $name (keep every run; choose FIRST_RUN)" >&2; exit 2; }
  until load_at_most "$max_load"; do sleep 15; done
  echo ">> $name $(date -u +%FT%TZ)"
  { echo "# backlog-suite $suite | started $(date -u +%FT%TZ) runner-rev $(git -C "$root" rev-parse --short HEAD) current $(git -C "$(dirname "$poc")" rev-parse --short HEAD 2>/dev/null || echo ?) base $( [[ -n "${BASE_DLL:-}" ]] && (git -C "$(dirname "$BASE_DLL")" rev-parse --short HEAD 2>/dev/null || echo ?) || echo - ) load $(load_avg) runner-cpus $runner_cpus server-cpus ${LARANET_BENCH_SERVER_CPUS:-unpinned}"
    pin "$runner_cpus" dotnet "$runner" "$poc" "${args[@]}"
    echo "# exit $? finished $(date -u +%FT%TZ)"; } 2>&1 | tee "$out/$name.txt"
done
