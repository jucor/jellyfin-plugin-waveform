#!/usr/bin/env bash
# Prepare a release of VERSION for Jellyfin's plugin repository, and print the public steps:
#   tools/release.sh VERSION             build, zip, list it in manifest.json, print the commands
#   tools/release.sh VERSION --publish   the same, then run them (they need Julien's yes)
# From a clean tree (manifest.json aside) whose HEAD is on origin/main. Builds with
# tools/local.sh build, checks that dist/meta.json is VERSION, zips the DLL and meta.json at the
# zip's root (Jellyfin unpacks the zip into plugins/Waveform_VERSION: InstallationManager at
# v12.3), and puts VERSION first in manifest.json with the zip's MD5 (the checksum Jellyfin
# checks), meta.json's changelog, targetAbi and timestamp. Run again, it changes nothing; it
# refuses a VERSION already listed with another checksum. The zip is reproducible: same DLL,
# same bytes. --publish creates the GitHub release with the zip, checks that the asset URL serves
# the same bytes, then commits and pushes manifest.json, which Jellyfin reads at
# https://raw.githubusercontent.com/jucor/jellyfin-plugin-waveform/main/manifest.json.
# tools/test_release.sh tests it without the network.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
repo=jucor/jellyfin-plugin-waveform
refuse() { echo "REFUSED: $*" >&2; exit 1; }

version=${1:?usage: tools/release.sh VERSION [--publish]}
publish=false
case "${2:-}" in
  '') ;;
  --publish) publish=true ;;
  *) echo "usage: tools/release.sh VERSION [--publish]" >&2; exit 2 ;;
esac
[[ $version =~ ^[0-9]+(\.[0-9]+){3}$ ]] || refuse "a version has four numbers: $version"

[ -z "$(git -C "$here" status --porcelain -- . ':!manifest.json')" ] || refuse "uncommitted changes besides manifest.json"
git -C "$here" fetch -q origin main
head=$(git -C "$here" rev-parse HEAD)
git -C "$here" merge-base --is-ancestor HEAD origin/main || refuse "HEAD $head is not on origin/main: push it first"

"$here/tools/local.sh" build
meta=$here/dist/meta.json
[ "$(jq -r .version "$meta")" = "$version" ] || refuse "dist/meta.json is version $(jq -r .version "$meta"), not $version"

zip=$here/out/waveform_$version.zip
notes=$here/out/release-notes-$version.md
mkdir -p "$here/out"
# Fixed dates and modes, so that the same DLL always gives the same zip, hence the same checksum.
uv run --no-project python - "$zip" "$here/dist/Jellyfin.Plugin.Waveform.dll" "$meta" <<'PY'
import os, sys, zipfile
target, *files = sys.argv[1:]
with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as z:
    for f in files:
        info = zipfile.ZipInfo(os.path.basename(f), date_time=(2026, 1, 1, 0, 0, 0))
        info.external_attr = 0o644 << 16
        info.compress_type = zipfile.ZIP_DEFLATED
        with open(f, "rb") as data:
            z.writestr(info, data.read())
PY
checksum=$(md5sum < "$zip" | cut -d' ' -f1)
jq -r .changelog "$meta" > "$notes"
url=https://github.com/$repo/releases/download/v$version/waveform_$version.zip

manifest=$here/manifest.json
[ -f "$manifest" ] || echo '[]' > "$manifest"
listed=$(jq -r --arg v "$version" '[.[0].versions[]? | select(.version == $v) | .checksum] | first // empty' "$manifest")
if [ -n "$listed" ]; then
  [ "$listed" = "$checksum" ] || refuse "$version is already listed with checksum $listed, this zip's is $checksum"
  echo "$version is already listed in manifest.json, with this zip's checksum"
else
  tmp=$(mktemp)
  jq --slurpfile meta "$meta" --arg url "$url" --arg sum "$checksum" '
    ($meta[0]) as $m
    | ({version: $m.version, changelog: $m.changelog, targetAbi: $m.targetAbi, sourceUrl: $url,
        checksum: $sum, timestamp: $m.timestamp}) as $entry
    | if length == 0 then [{versions: []}] else . end
    | .[0] |= ({guid: $m.guid, name: $m.name, description: $m.description, overview: $m.overview,
                owner: $m.owner, category: $m.category, versions: ([$entry] + (.versions // []))})' \
    "$manifest" > "$tmp"
  mv "$tmp" "$manifest"
  echo "listed $version in manifest.json, checksum $checksum"
fi

release=(gh release create "v$version" "$zip" -R "$repo" --target "$head" --title "Waveform $version" --notes-file "$notes")
commit=(git -C "$here" commit -m "List $version in the plugin repository" -- manifest.json)
push=(git -C "$here" push origin main)
echo
echo "The public steps (Julien's yes first):"
echo "  gh release create v$version $zip -R $repo --target $head --title \"Waveform $version\" --notes-file $notes"
echo "  curl -fsSL $url | md5sum   # must print $checksum"
echo "  git -C $here add manifest.json"
echo "  git -C $here commit -m \"List $version in the plugin repository\" -- manifest.json"
echo "  git -C $here push origin main"
$publish || exit 0

"${release[@]}"
served=$(curl -fsSL "$url" | md5sum | cut -d' ' -f1)
[ "$served" = "$checksum" ] || refuse "the release asset's checksum is $served, not $checksum: manifest.json not pushed"
git -C "$here" add manifest.json
"${commit[@]}"
"${push[@]}"
echo "published $version"
