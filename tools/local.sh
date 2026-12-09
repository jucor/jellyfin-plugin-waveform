#!/usr/bin/env bash
# Run a step of this project on the optiplex itself, in Docker, when the MacBook is away
# (same steps as tools/mac.sh):
#   tools/local.sh test [filter]   unit tests in the .NET 10 SDK container
#   tools/local.sh build           Release build -> dist/
#   tools/local.sh e2e [args]      end-to-end test against a scratch Jellyfin container
#   tools/local.sh refcheck IMAGE...   dist/ against each image's own assemblies (tools/refcheck.sh)
#   tools/local.sh test-refcheck   tools/refcheck's own test
# The optiplex runs hot and is shared with other agents: every container gets 2 CPUs and at most
# 6 GB of memory (3 GB in the e2e), no swap, and each whole step holds /tmp/wf-heavy.lock, so it
# waits for any other heavy job that takes the same lock. Containers run as you, so bin/ obj/
# out/ stay yours; NuGet packages are cached in ~/.cache/wf-nuget (delete it to free the space).
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
step=${1:?usage: tools/local.sh test|build|e2e}
shift
exec 9>>/tmp/wf-heavy.lock
flock 9
nuget=$HOME/.cache/wf-nuget
# The .NET 10 SDK image, pinned so that a rebuild at a release's tag gives the same DLL. To move
# it: docker pull mcr.microsoft.com/dotnet/sdk:10.0, then put the digest that
# docker image inspect --format '{{index .RepoDigests 0}}' mcr.microsoft.com/dotnet/sdk:10.0
# prints in tools/local.sh and tools/mac.sh, in a commit of its own.
sdk='mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff'

echo "tree: $(git -C "$here" rev-parse --short HEAD)$([ -z "$(git -C "$here" status --porcelain)" ] || echo ' + uncommitted changes')"
mkdir -p "$nuget"
sdk_run() {
  docker run --rm --cpus 2 --memory 6g --memory-swap 6g --user "$(id -u):$(id -g)" \
    -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e NUGET_PACKAGES=/nuget -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    -e DOTNET_ROLL_FORWARD=Major \
    -v "$nuget:/nuget" -v "$here:/src" -w /src "$sdk" "$@"
}

case "$step" in
  test)
    sdk_run dotnet test Jellyfin.Plugin.Waveform.Tests --nologo -v q --logger 'console;verbosity=normal' ${1:+--filter "$1"}
    ;;
  build)
    rm -rf "$here/out" "$here/dist"
    sdk_run dotnet publish Jellyfin.Plugin.Waveform -c Release -o out --nologo -v q
    mkdir -p "$here/dist"
    cp "$here/out/Jellyfin.Plugin.Waveform.dll" "$here/meta.json" "$here/dist/"
    ;;
  refcheck)
    NUGET_DIR=$nuget "$here/tools/refcheck.sh" "$@"
    ;;
  test-refcheck)
    sdk_run tools/test_refcheck.sh
    ;;
  e2e)
    cd "$here"
    E2E_CPUS=2 uv run --no-project python e2e/run_e2e.py "$@"
    ;;
  *) echo "unknown step: $step" >&2; exit 2 ;;
esac
