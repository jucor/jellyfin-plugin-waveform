#!/usr/bin/env bash
# Check the plugin in dist/ against Jellyfin images' own assemblies with tools/refcheck:
#   tools/refcheck.sh IMAGE...
# Copies each image's /jellyfin out, then runs refcheck in the pinned .NET SDK image (the pin in
# tools/local.sh), 2 CPUs and 6 GB: every type, member and method instantiation the DLL references
# must resolve, GetTypes() must succeed, and every method body must compile against each server.
# Fails on any problem. CI runs it for every version of e2e/versions.json; tools/test_refcheck.sh
# tests refcheck itself.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
[ "$#" -gt 0 ] || { echo "usage: tools/refcheck.sh IMAGE..." >&2; exit 2; }
[ -f "$here/dist/Jellyfin.Plugin.Waveform.dll" ] || { echo "no dist/: run tools/local.sh build" >&2; exit 1; }
sdk=$(sed -n "s/^sdk='\(.*\)'$/\1/p" "$here/tools/local.sh")
nuget=${NUGET_DIR:-$HOME/.cache/wf-nuget}
servers=$(mktemp -d)
trap 'rm -rf "$servers"' EXIT
mkdir -p "$nuget"
dirs=()
n=0
for image in "$@"; do
  n=$((n + 1))
  id=$(docker create "$image")
  docker cp -q "$id:/jellyfin" "$servers/$n"
  docker rm -f "$id" >/dev/null
  echo "server $n: $image"
  dirs+=("/servers/$n")
done
chmod -R a+rX "$servers"
docker run --rm --cpus 2 --memory 6g --memory-swap 6g --user "$(id -u):$(id -g)" \
  -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e NUGET_PACKAGES=/nuget -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  -v "$nuget:/nuget" -v "$here:/src" -v "$servers:/servers:ro" -w /src "$sdk" \
  dotnet run --project tools/refcheck -c Release -- dist/Jellyfin.Plugin.Waveform.dll "${dirs[@]}"
