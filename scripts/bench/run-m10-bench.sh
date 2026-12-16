#!/usr/bin/env bash
# M10 page benchmark (docs/evidence/m10-bench/README.md): Publishing.App's Blade views with the cookie session store against
# the Razor Pages baseline (benchmarks/RazorPages.Baseline), same pages, data and SQL. 32 workers, pool 32.
# Odd runs start with LaraNet, even runs (-rev) with Razor Pages. Every run gets a fresh schema, migrations and seed per
# host, and a reseed before each scenario. Waits for a 1-minute load average of at most 2 before each run. Run nothing
# else CPU- or disk-heavy meanwhile, and no builds or tests.
set -uo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
out="${M10_BENCH_OUT:-$root/docs/evidence/m10-bench}"
runner="$root/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"
poc="$root/samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll"
razor="$root/benchmarks/RazorPages.Baseline/bin/Release/net10.0/RazorPages.Baseline.dll"
conn="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test}"
warmup="${WARMUP:-5}" duration="${DURATION:-10}"
first="${FIRST_RUN:-1}" last="${LAST_RUN:-12}"
prefix="${PREFIX:-pages}"
mkdir -p "$out"

for ((i=first; i<=last; i++)); do
  reverse=$(( (i - 1) % 2 ))
  name=$(printf "%s-run%02d%s" "$prefix" "$i" "$( ((reverse)) && echo -rev )")
  [[ -e "$out/$name.txt" ]] && { echo "exists: $name (keep every run; choose FIRST_RUN)" >&2; exit 2; }
  until awk '{ exit !($1 <= 2) }' /proc/loadavg; do sleep 15; done
  echo ">> $name $(date -u +%FT%TZ)"
  { echo "# m10-bench pages | started $(date -u +%FT%TZ) rev $(git -C "$root" rev-parse --short HEAD) code $(git -C "$root" diff HEAD -- src benchmarks ':!*.md' | sha256sum | cut -c1-12) load $(cut -d' ' -f1-3 /proc/loadavg)"
    dotnet "$runner" "$poc" "$razor" 32 "$warmup" "$duration" --suite pages --db-max-pool-size 32 --connection-string "$conn" \
      ${reverse:+$( ((reverse)) && echo --reverse-order )}
    echo "# exit $? finished $(date -u +%FT%TZ)"; } 2>&1 | tee "$out/$name.txt"
done
