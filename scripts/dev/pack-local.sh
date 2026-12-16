#!/usr/bin/env bash
# Packs LaraNet.Core (with the bundled source generator), LaraNet.Data and the LaraNet.Templates
# project template into artifacts/packages.
# Usage: scripts/dev/pack-local.sh [version]   (default 0.4.0-local)
# NuGet caches packages by id and version, so repacking the same version clears the cached copies
# of it (samples/.packages and ~/.nuget/packages). Remove a consumer's obj/ to restore again.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd -P)"
version="${1:-0.4.0-local}"
template_json="$root/src/LaraNet.Templates/content/laranet-api/.template.config/template.json"
# The laranetVersion symbol's own defaultValue, not any symbol's.
template_default="$(grep -A6 '"laranetVersion"' "$template_json" | grep -m1 '"defaultValue"' | sed -E 's/.*"defaultValue": *"([^"]*)".*/\1/')"
if [[ "$template_default" != "$version" ]]; then
  echo "error: the laranetVersion default in $template_json is '$template_default'; it must be $version so new projects reference this build." >&2
  exit 1
fi
out="$root/artifacts/packages"
mkdir -p "$out"
dotnet build "$root/src/LaraNet.Generators/LaraNet.Generators.csproj" -c Release -nologo -v q
dotnet pack "$root/src/LaraNet.Core/LaraNet.Core.csproj" -c Release -nologo -v q -o "$out" -p:LaraNetPackageVersion="$version"
dotnet pack "$root/src/LaraNet.Data/LaraNet.Data.csproj" -c Release -nologo -v q -o "$out" -p:LaraNetPackageVersion="$version"
dotnet pack "$root/src/LaraNet.Templates/LaraNet.Templates.csproj" -c Release -nologo -v q -o "$out" -p:LaraNetPackageVersion="$version"
for id in laranet.core laranet.data laranet.templates; do
  rm -rf "$root/samples/.packages/$id/$version" "${NUGET_PACKAGES:-$HOME/.nuget/packages}/$id/$version"
done
echo "Packed LaraNet $version into $out (cleared cached copies of $version)"
