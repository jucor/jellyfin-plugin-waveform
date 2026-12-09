#!/usr/bin/env bash
# Run a step of this project on the MacBook (OrbStack Docker), from the optiplex clone.
#   tools/mac.sh test [filter]   unit tests in the .NET 10 SDK container
#   tools/mac.sh build           Release build -> dist/ (copied back here)
#   tools/mac.sh e2e [args]      end-to-end test against a scratch Jellyfin container
# The Mac is shared with Julien: containers are capped at 4 CPUs.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
remote=agent-clones/jellyfin-plugin-waveform
step=${1:?usage: tools/mac.sh test|build|e2e}
shift

echo "tree: $(git -C "$here" rev-parse --short HEAD)$(git -C "$here" diff --quiet HEAD -- . || echo ' + uncommitted changes')"
rsync -a --delete --exclude bin/ --exclude obj/ --exclude dist/ --exclude out/ --exclude .e2e/ --exclude .git/ \
  "$here/" "mbp:$remote/"

# OrbStack's docker and its credential helper live there, not on ssh's PATH.
pre='export PATH=$HOME/.orbstack/bin:/opt/homebrew/bin:$PATH;'
# The .NET 10 SDK image, pinned so that a rebuild at a release's tag gives the same DLL. To move
# it: docker pull mcr.microsoft.com/dotnet/sdk:10.0, then put the digest that
# docker image inspect --format '{{index .RepoDigests 0}}' mcr.microsoft.com/dotnet/sdk:10.0
# prints in tools/local.sh and tools/mac.sh, in a commit of its own.
sdk='mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff'
run_sdk="docker run --rm --cpus 4 -e DOTNET_ROLL_FORWARD=Major -v wf-nuget:/root/.nuget/packages -v \$HOME/$remote:/src -w /src $sdk"

case "$step" in
  test)
    filter=${1:+--filter $1}
    ssh mbp "$pre $run_sdk dotnet test Jellyfin.Plugin.Waveform.Tests --nologo -v q --logger 'console;verbosity=normal' $filter"
    ;;
  build)
    ssh mbp "$pre rm -rf $remote/dist && $run_sdk dotnet publish Jellyfin.Plugin.Waveform -c Release -o out --nologo -v q \
      && mkdir -p $remote/dist && cp $remote/out/Jellyfin.Plugin.Waveform.dll $remote/meta.json $remote/dist/"
    mkdir -p "$here/dist"
    rsync -a --delete "mbp:$remote/dist/" "$here/dist/"
    ;;
  e2e)
    ssh mbp "$pre cd $remote && DOCKER=docker uv run --no-project python e2e/run_e2e.py $*"
    ;;
  *) echo "unknown step: $step" >&2; exit 2 ;;
esac
