#!/usr/bin/env bash
# Mutation self-test of the differential run (MIN-5 of the M12 review): each mutation in mutations/mutations.json is
# a bug the differential must catch. For each one, a scratch copy of the tree is mutated, the proof host is built
# and served, the mutation's scenarios are recorded, and compare.mjs must FAIL against the recorded Reverb
# transcript. The unmutated copy goes first and must pass (the control).
#   ./self-test.sh            (after ./run.sh has recorded recorded/reverb.json; Node 22+ and the .NET SDK)
# The scratch copy lives under $SELFTEST_DIR (default: a new temporary directory) and is removed at the end.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
port="${LARANET_PORT:-18082}"
work="${SELFTEST_DIR:-$(mktemp -d)}"
trap 'rm -rf "$work"' EXIT
mutations="$here/mutations/mutations.json"
reverb="$here/recorded/reverb.json"
[ -f "$reverb" ] || { echo "record recorded/reverb.json with ./run.sh first" >&2; exit 2; }

wait_for() {
  for _ in $(seq 1 200); do
    (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null && return 0
    sleep 0.1
  done
  echo "nothing listens on $1" >&2
  return 1
}

copy_tree() {
  rm -rf "$work/tree"
  mkdir -p "$work/tree/tests/aot"
  rsync -a --exclude node_modules --exclude bin --exclude obj "$root/src" "$work/tree/"
  rsync -a --exclude bin --exclude obj "$root/tests/aot/LaraNet.Broadcasting.AotProof" "$work/tree/tests/aot/"
  cp "$root"/*.props "$root"/global.json "$work/tree/" 2>/dev/null || true
}

# run <name> <scenarios>: builds the copy, records the scenarios, returns compare.mjs's exit code.
run() {
  local name="$1" scenarios="$2" proof="$work/tree/tests/aot/LaraNet.Broadcasting.AotProof"
  mkdir -p "$work/$name"
  dotnet build "$proof" -c Release -v quiet -nologo >"$work/$name/build.log" 2>&1 || { echo "$name: build failed"; cat "$work/$name/build.log"; exit 1; }
  dotnet run --project "$proof" -c Release --no-build -- serve "$port" >"$work/$name/serve.log" 2>&1 &
  local server=$!
  wait_for "$port"
  SCENARIOS="$scenarios" node "$here/differential.mjs" "127.0.0.1:$port" "$work/$name/laranet.json" >/dev/null
  kill $server; wait $server 2>/dev/null || true
  local code=0
  node "$here/compare.mjs" "$reverb" "$work/$name/laranet.json" "$here/expected-differences.json" --partial >"$work/$name/compare.txt" || code=$?
  return $code
}

all="$(node -e 'const m=JSON.parse(require("fs").readFileSync(process.argv[1]));console.log([...new Set(m.flatMap(x=>x.scenarios))].join(","))' "$mutations")"
copy_tree
if run control "$all"; then
  echo "control (unmutated): passes — $(tail -1 "$work/control/compare.txt")"
else
  echo "control (unmutated) FAILED: the differential does not pass before any mutation"; cat "$work/control/compare.txt"; exit 1
fi

missed=0
for id in $(node -e 'for (const m of JSON.parse(require("fs").readFileSync(process.argv[1]))) console.log(m.id)' "$mutations"); do
  copy_tree
  node "$here/mutations/apply.mjs" "$mutations" "$id" "$work/tree" >/dev/null
  scenarios="$(node -e 'const m=JSON.parse(require("fs").readFileSync(process.argv[1])).find(x=>x.id===process.argv[2]);console.log(m.scenarios.join(","))' "$mutations" "$id")"
  what="$(node -e 'console.log(JSON.parse(require("fs").readFileSync(process.argv[1])).find(x=>x.id===process.argv[2]).what)' "$mutations" "$id")"
  if run "$id" "$scenarios"; then
    echo "$id NOT CAUGHT: $what"
    missed=$((missed + 1))
  else
    echo "$id caught ($what) — $(tail -1 "$work/$id/compare.txt")"
  fi
done
[ "$missed" -eq 0 ] && echo "all mutations caught" || { echo "$missed mutation(s) not caught"; exit 1; }
