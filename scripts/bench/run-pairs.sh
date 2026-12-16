#!/usr/bin/env bash
# Run paired Release workloads in alternating host order. Optional suite selects one workload group.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
out="$root/docs/evidence/${1:-m62-correction}"
policy_pairs="${2:-3}"
first_pair="${FIRST_PAIR:-1}"
if ! [[ "$first_pair" =~ ^[1-9][0-9]*$ && "$policy_pairs" =~ ^[1-9][0-9]*$ ]]; then
  echo "Pair numbers must be positive integers" >&2
  exit 2
fi
suite="${3:-all}"
runner="$root/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"
lara_issues="$root/samples/IssueTracker.LaraNet/bin/Release/net10.0/IssueTracker.LaraNet.dll"
minimal_issues="$root/samples/IssueTracker.MinimalApi/bin/Release/net10.0/IssueTracker.MinimalApi.dll"
poc="$root/samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll"
baseline="$root/benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll"
conn="${LARANET_TEST_CONNECTION_STRING:-Host=127.0.0.1;Port=5432;Database=laranet_test}"
mkdir -p "$out"

run() { local file=$1; shift; echo ">> $file"; dotnet "$runner" "$@" | tee "$out/$file"; }

pairs() {
  local name=$1 count=$2 i suffix
  shift 2
  for ((i=first_pair; i<=count; i++)); do
    suffix=""
    if (( i % 2 == 0 )); then suffix="-rev"; fi
    run "$name-run$i$suffix.txt" "$@" ${suffix:+--reverse-order}
  done
}

case "$suite" in all|issues|inmemory|policy) ;; *) echo "Unknown suite: $suite" >&2; exit 2 ;; esac
if [[ $suite == all || $suite == issues ]]; then
  pairs issues-c64 6 "$lara_issues" "$minimal_issues" 64 3 8 --suite issues
fi
if [[ $suite == all || $suite == inmemory ]]; then
  pairs inmemory-c64 6 "$poc" "$baseline" 64 3 8 --suite inmemory
fi
if [[ $suite == all || $suite == policy ]]; then
  pairs policy-c16-pool32 "$policy_pairs" "$poc" "$baseline" 16 3 8 --suite policy --db-max-pool-size 32 --connection-string "$conn"
fi
