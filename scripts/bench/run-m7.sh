#!/usr/bin/env bash
# Run only with local, trusted test infrastructure. Requires a Release solution build.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
out="${M7_OUTPUT:-$root/docs/evidence/m7}"
runner="$root/benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll"
poc="$root/samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll"
baseline="$root/benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll"
mkdir -p "$out"

measure() {
  local name=$1 mode=$2 seconds=$3 host=$4 dll=$poc flag=""
  if [[ $host == minimal ]]; then dll=$baseline; fi
  if [[ $host == adapter ]]; then flag="--aspnet-host"; fi
  echo "Running $name ($seconds s)" >&2
  dotnet "$runner" --mixed "$dll" "$mode" "$seconds" ${flag:+"$flag"} | tee "$out/$name.jsonl"
}

case "${1:-all}" in
  pairs|all)
    # Rotate first, middle and last place. Keep each trio together when comparing results.
    i=0
    for order in "raw adapter minimal" "adapter minimal raw" "minimal raw adapter"; do
      i=$((i + 1))
      for host in $order; do measure "pair-$i-$host" pair "${M7_PAIR_SECONDS:-30}" "$host"; done
    done ;;
  smoke) measure smoke soak 12 raw ;;
  soak|adapter) ;;
  *) echo 'Usage: run-m7.sh [pairs|soak|adapter|smoke|all]' >&2; exit 2 ;;
esac
if [[ ${1:-all} == all || ${1:-all} == soak ]]; then measure soak-raw soak 1800 raw; fi
if [[ ${1:-all} == adapter ]]; then measure soak-adapter soak 1800 adapter; fi
