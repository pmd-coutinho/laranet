#!/usr/bin/env bash
# The Native AOT proofs (tests/aot/*): publish each one for the host RID (linux-x64 on x86_64 Linux, osx-arm64 on
# Apple Silicon macOS; override with RID=...) with Native AOT, fail on any warning, run the binary and require exit
# code 0. Each proof is a small app that exercises one feature through Kestrel or in process and checks its own
# results; see the comment at the top of its .csproj.
#
#   scripts/dev/aot-proofs.sh                          # every proof
#   scripts/dev/aot-proofs.sh Mail Queue               # LaraNet.Mail.AotProof and LaraNet.Queue.AotProof
#
# Needs a native toolchain. On NixOS: nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib -c scripts/dev/aot-proofs.sh
# On Ubuntu: apt-get install clang zlib1g-dev. On macOS: Apple Command Line Tools and Microsoft's official .NET 10
# SDK (installed at /usr/local/share/dotnet or ~/.dotnet; override with DOTNET=/path/to/dotnet).
# Cache, Queue and the others that use PostgreSQL read LARANET_TEST_CONNECTION_STRING; Cache.Redis and RequestLayer read
# LARANET_REDIS (127.0.0.1:6379 by default); Storage reads LARANET_TEST_MINIO_ENDPOINT.
# OUT (default: a new temporary directory) keeps the published binaries and the logs. CPU_PIN= runs unpinned.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
out="${OUT:-$(mktemp -d)}"
mkdir -p "$out"

if [ -z "${RID:-}" ]; then
  case "$(uname -s):$(uname -m)" in
    Linux:x86_64)  RID=linux-x64 ;;
    Linux:aarch64) RID=linux-arm64 ;;
    Darwin:arm64)  RID=osx-arm64 ;;
    Darwin:x86_64) RID=osx-x64 ;;
    *) echo "unsupported host $(uname -s)/$(uname -m); set RID explicitly" >&2; exit 2 ;;
  esac
fi

if [ -z "${DOTNET:-}" ]; then
  if [ "$(uname -s)" = "Darwin" ]; then
    current_dotnet="$(command -v dotnet 2>/dev/null || true)"
    case "$current_dotnet:${DOTNET_ROOT:-}" in
      */homebrew/*|*/Cellar/*)
        if [ -x /usr/local/share/dotnet/dotnet ]; then
          DOTNET=/usr/local/share/dotnet/dotnet
          export DOTNET_ROOT=/usr/local/share/dotnet
        elif [ -x "$HOME/.dotnet/dotnet" ]; then
          DOTNET="$HOME/.dotnet/dotnet"
          export DOTNET_ROOT="$HOME/.dotnet"
        else
          DOTNET=dotnet
        fi
        ;;
      *)
        DOTNET=dotnet
        ;;
    esac
  else
    DOTNET=dotnet
  fi
fi

if [ "${CPU_PIN+set}" = "set" ]; then
  read -r -a pin <<<"$CPU_PIN"
elif command -v taskset >/dev/null 2>&1; then
  pin=(taskset -c 0-7,10-31)
else
  pin=()
fi

run_with_timeout() {
  local seconds="$1"
  shift
  if command -v timeout >/dev/null 2>&1; then
    timeout "$seconds" "$@"
  elif command -v gtimeout >/dev/null 2>&1; then
    gtimeout "$seconds" "$@"
  else
    perl -e 'alarm shift; exec @ARGV' "$seconds" "$@"
  fi
}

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
  echo "== $name: publish ($RID)"
  log="$out/$name.publish.log"
  if ! ${pin[@]+"${pin[@]}"} "$DOTNET" publish "$project" -c Release -r "$RID" -p:TrimmerSingleWarn=false -nologo \
      -o "$out/$name" >"$log" 2>&1; then
    tail -30 "$log"; failed+=("$name (publish)"); continue
  fi
  if grep -E -q ': warning [A-Z]+[0-9]+' "$log"; then
    grep -E ': warning [A-Z]+[0-9]+' "$log" | sort -u; failed+=("$name (warnings)"); continue
  fi
  echo "== $name: run"
  binary="$out/$name/$name"
  if run_with_timeout 300 ${pin[@]+"${pin[@]}"} "$binary" >"$out/$name.run.log" 2>&1; then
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
