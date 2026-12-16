#!/usr/bin/env bash
# M3 retest: 32-worker publishing only, three hosts, 10 s warmup + 30 s measurement per host,
# 12 runs interleaving forward and reversed orders over all three rotations. See
# docs/evidence/m3-retest/PROTOCOL.md. Run nothing else CPU- or disk-heavy meanwhile.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
medium="${M3_RETEST_MEDIUM:-btrfs}"  # label only: btrfs (laranet-pg) or tmpfs (laranet-pg-ram)
out="$root/docs/evidence/m3-retest/$medium"
traces="${M3_RETEST_TRACES:-$root/BenchmarkDotNet.Artifacts/m3-retest-traces/$medium}"
runner="$root/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"
poc="$root/samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll"
baseline="$root/benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll"
conn="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test}"
first="${FIRST_RUN:-1}"
mkdir -p "$out" "$traces"

# run index -> rotation and direction: r0, r0-rev, r1, r1-rev, r2, r2-rev, then repeat.
for ((i=first; i<=12; i++)); do
  rotation=$(( ((i - 1) / 2) % 3 ))
  reverse=$(( (i - 1) % 2 ))
  name=$(printf "publish-c32-run%02d-r%d%s" "$i" "$rotation" "$( ((reverse)) && echo -rev )")
  [[ -e "$out/$name.txt" ]] && { echo "exists: $name (keep every run; choose FIRST_RUN)" >&2; exit 2; }
  # Quiet machine: wait until the 1-minute load average is at most 2.
  until awk '{ exit !($1 <= 2) }' /proc/loadavg; do sleep 15; done
  echo ">> $name $(date -u +%FT%TZ)"
  { echo "# medium $medium | started $(date -u +%FT%TZ) rev $(git -C "$root" rev-parse --short HEAD) load $(cut -d' ' -f1-3 /proc/loadavg)"
    dotnet "$runner" "$poc" "$baseline" 32 10 30 --suite comparison --rotation "$rotation" \
      --db-max-pool-size 32 --connection-string "$conn" --only-publish --trace-dir "$traces/$name" \
      ${reverse:+$( ((reverse)) && echo --reverse-order )}
    echo "# finished $(date -u +%FT%TZ)"; } 2>&1 | tee "$out/$name.txt"
done
