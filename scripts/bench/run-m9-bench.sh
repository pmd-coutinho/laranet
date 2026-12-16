#!/usr/bin/env bash
# M9 benchmarks (docs/evidence/m9-bench/README.md). Two parts, interleaved run by run:
#  1. Publishing API regression: the Publishing.App build before M9 (BASE_DLL, built from 5e348cb in a separate
#     worktree) against the current build, on the M3/M6 workloads: inmemory (64 workers), data through the
#     Data Package (32 workers, pool 32) and policy (16 workers, pool 32).
#  2. M9 web page cycle on the current build: cookie session store against the PostgreSQL store (32 workers, pool 32).
# Odd runs start with the current build (or PostgreSQL store), even runs are reversed. Every run gets a fresh schema,
# migrations and seed per host. Waits for a 1-minute load average of at most 2 before each run. Run nothing else
# CPU- or disk-heavy meanwhile, and no builds or tests.
set -uo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
out="${M9_BENCH_OUT:-$root/docs/evidence/m9-bench}"
runner="$root/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"
poc="$root/samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll"
base="${BASE_DLL:?set BASE_DLL to the 5e348cb Publishing.App.dll}"
conn="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test}"
warmup="${WARMUP:-5}" duration="${DURATION:-10}"
first="${FIRST_RUN:-1}" last="${LAST_RUN:-12}"
sets="${SETS:-inmemory data policy web}"
mkdir -p "$out"

for ((i=first; i<=last; i++)); do
  reverse=$(( (i - 1) % 2 ))
  for set in $sets; do
    case "$set" in
      inmemory) args=(64 "$warmup" "$duration" --suite inmemory --baseline-build "$base") ;;
      data)     args=(32 "$warmup" "$duration" --suite data --baseline-build "$base" --db-max-pool-size 32 --connection-string "$conn") ;;
      policy)   args=(16 "$warmup" "$duration" --suite policy --baseline-build "$base" --db-max-pool-size 32 --connection-string "$conn") ;;
      web)      args=(32 "$warmup" "$duration" --suite web --db-max-pool-size 32 --connection-string "$conn") ;;
      *) echo "unknown set $set" >&2; exit 2 ;;
    esac
    name=$(printf "%s-run%02d%s" "$set" "$i" "$( ((reverse)) && echo -rev )")
    [[ -e "$out/$name.txt" ]] && { echo "exists: $name (keep every run; choose FIRST_RUN)" >&2; exit 2; }
    until awk '{ exit !($1 <= 2) }' /proc/loadavg; do sleep 15; done
    echo ">> $name $(date -u +%FT%TZ)"
    { echo "# m9-bench $set | started $(date -u +%FT%TZ) rev $(git -C "$root" rev-parse --short HEAD) base $(git -C "$(dirname "$base")" rev-parse --short HEAD 2>/dev/null || echo ?) load $(cut -d' ' -f1-3 /proc/loadavg)"
      dotnet "$runner" "$poc" "${args[@]}" ${reverse:+$( ((reverse)) && echo --reverse-order )}
      echo "# exit $? finished $(date -u +%FT%TZ)"; } 2>&1 | tee "$out/$name.txt"
  done
done
