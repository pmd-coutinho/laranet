#!/usr/bin/env bash
# M6.2 benchmark set (same workloads as M6 and M6.1). Writes raw runner output to docs/evidence/m6.2/.
#   issues    : IssueTracker.LaraNet (from packages) vs IssueTracker.MinimalApi, 64 workers, 3 + 3 reversed pairs
#   inmemory  : PoC controls (health, user read, 3-middleware create), 64 workers, 3 + 3 reversed pairs
#   policy    : M4 PostgreSQL policy routes (explicit maps + string route model binding), 16 workers, 3 pairs (M6.1 ran 2)
# Requires a Release build of the solution and both samples, and PostgreSQL for the policy suite.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/docs/evidence/m6.2"
runner="$root/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"
lara_issues="$root/samples/IssueTracker.LaraNet/bin/Release/net10.0/IssueTracker.LaraNet.dll"
minimal_issues="$root/samples/IssueTracker.MinimalApi/bin/Release/net10.0/IssueTracker.MinimalApi.dll"
poc="$root/src/PoC.App/bin/Release/net10.0/PoC.App.dll"
baseline="$root/benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll"
conn="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test}"
mkdir -p "$out"

run() { local file=$1; shift; echo ">> $file"; dotnet "$runner" "$@" | tee "$out/$file"; }

for i in 1 2 3 4 5 6; do
  if (( i % 2 == 0 )); then rev=(--reverse-order); suffix="-rev"; else rev=(); suffix=""; fi
  run "issues-c64-run$i$suffix.txt" "$lara_issues" "$minimal_issues" 64 3 8 --suite issues "${rev[@]}"
done
for i in 1 2 3 4 5 6; do
  if (( i % 2 == 0 )); then rev=(--reverse-order); suffix="-rev"; else rev=(); suffix=""; fi
  run "inmemory-c64-run$i$suffix.txt" "$poc" "$baseline" 64 3 8 --suite inmemory "${rev[@]}"
done
for i in 1 2 3; do
  if (( i % 2 == 0 )); then rev=(--reverse-order); suffix="-rev"; else rev=(); suffix=""; fi
  run "policy-c16-pool32-run$i$suffix.txt" "$poc" "$baseline" 16 3 8 --suite policy --db-max-pool-size 32 --connection-string "$conn" "${rev[@]}"
done
