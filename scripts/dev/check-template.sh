#!/usr/bin/env bash
# Install and run the real package from a symlinked checkout in an isolated CLI hive.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
work="$(mktemp -d)"
trap 'python3 -c "import shutil, sys; shutil.rmtree(sys.argv[1])" "$work"' EXIT
export DOTNET_CLI_HOME="$work/home" NUGET_PACKAGES="$work/packages" DOTNET_NOLOGO=1
ln -s "$root" "$work/project"
"$work/project/scripts/dev/pack-local.sh"
feed="$root/artifacts/packages"
cd "$work"
dotnet new install "$feed/LaraNet.Templates.0.4.0-local.nupkg" --debug:custom-hive "$work/hive"
dotnet new laranet-api -n CheckApi --feed "$feed" --debug:custom-hive "$work/hive"
cd CheckApi
dotnet run -c Release -- --routes | tee "$work/routes"
grep -q 'GET /health' "$work/routes"
