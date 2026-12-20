#!/usr/bin/env bash
set -euo pipefail

# Publish Publishing.App as a self-contained ReadyToRun linux-x64 release bundle.
# Native AOT is not used for Publishing.App because EF Core + Npgsql emit 788 trim/AOT warnings
# and EF Core MigrateAsync is unsupported under Native AOT (see docs/decisions/2026-12-20-m8-pilot.md).

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OUT_DIR="${1:-$ROOT/artifacts/pilot-release}"
TASKSET_PREFIX="${LARANET_TASKSET:-taskset -c 0-7,10-31}"

mkdir -p "$OUT_DIR"

echo "Publishing Publishing.App (linux-x64 self-contained ReadyToRun) to $OUT_DIR ..."
$TASKSET_PREFIX dotnet publish "$ROOT/samples/Publishing/Publishing.App/Publishing.App.csproj" \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:PublishReadyToRun=true \
  -p:UseAppHost=true \
  -p:DebugType=None \
  -p:DebugSymbols=false \
  -o "$OUT_DIR"

chmod +x "$OUT_DIR/Publishing.App"
echo "Published: $OUT_DIR/Publishing.App ($(du -sh "$OUT_DIR" | awk '{print $1}'))"
