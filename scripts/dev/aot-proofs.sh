#!/usr/bin/env bash
# The Native AOT proofs (tests/aot/*): publish each one for linux-x64 with Native AOT, fail on any warning, run the
# binary and require exit code 0. Each proof is a small app that exercises one feature through Kestrel or in process
# and checks its own results; see the comment at the top of its .csproj.
#
#   scripts/dev/aot-proofs.sh                          # every proof
#   scripts/dev/aot-proofs.sh Mail Queue               # LaraNet.Mail.AotProof and LaraNet.Queue.AotProof
#
# Needs a native toolchain. On NixOS: nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib -c scripts/dev/aot-proofs.sh
# On Ubuntu: apt-get install clang zlib1g-dev. Cache, Queue and the others that use PostgreSQL read
# LARANET_TEST_CONNECTION_STRING; Cache.Redis reads LARANET_REDIS (127.0.0.1:6379 by default).
# OUT (default: a new temporary directory) keeps the published binaries and the logs. CPU_PIN= runs unpinned.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
out="${OUT:-$(mktemp -d)}"
mkdir -p "$out"
read -r -a pin <<<"${CPU_PIN-taskset -c 0-7,10-31}"

if [ $# -eq 0 ]; then
  names=()
  for dir in "$root"/tests/aot/*AotProof; do names+=("$(basename "$dir")"); done
else
  names=()
  for name in "$@"; do
    case "$name" in *AotProof) names+=("$name") ;; Cache.Redis) names+=(LaraNet.Cache.RedisAotProof) ;; *) names+=("LaraNet.$name.AotProof") ;; esac
  done
fi

failed=()
for name in "${names[@]}"; do
  project="$root/tests/aot/$name"
  [ -d "$project" ] || { echo "no such proof: $project" >&2; exit 2; }
  echo "== $name: publish"
  log="$out/$name.publish.log"
  if ! "${pin[@]}" dotnet publish "$project" -c Release -r linux-x64 -p:TrimmerSingleWarn=false -nologo \
      -o "$out/$name" >"$log" 2>&1; then
    tail -30 "$log"; failed+=("$name (publish)"); continue
  fi
  if grep -E -q ': warning [A-Z]+[0-9]+' "$log"; then
    grep -E ': warning [A-Z]+[0-9]+' "$log" | sort -u; failed+=("$name (warnings)"); continue
  fi
  echo "== $name: run"
  binary="$out/$name/$name"
  if timeout 300 "${pin[@]}" "$binary" >"$out/$name.run.log" 2>&1; then
    tail -3 "$out/$name.run.log"
  else
    status=$?
    tail -30 "$out/$name.run.log"; failed+=("$name (exit $status)")
  fi
done

echo "Logs and binaries: $out"
if [ ${#failed[@]} -gt 0 ]; then
  printf 'FAILED: %s\n' "${failed[@]}" >&2
  exit 1
fi
echo "All ${#names[@]} AOT proofs passed."
