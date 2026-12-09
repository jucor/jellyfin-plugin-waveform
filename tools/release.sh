#!/usr/bin/env bash
# Prepare a release of VERSION for Jellyfin's plugin repository, and print the public steps:
#   tools/release.sh VERSION             build, zip, list it in manifest.json, print the commands
#   tools/release.sh VERSION --publish   the same, then run them (they need Julien's yes)
# Only from branch main, clean (manifest.json aside), and at origin/main after a fetch. Builds
# with tools/local.sh build, checks that dist/meta.json is VERSION, zips the DLL and meta.json at
# the zip's root (Jellyfin unpacks it into plugins/<name>_<version>: InstallationManager at
# v12.3), and lists VERSION first in the committed manifest.json (a leftover in the working tree
# is ignored), with the zip's MD5, the checksum Jellyfin checks, and meta.json's changelog,
# targetAbi and timestamp.
# --publish, only once CI (.github/workflows/ci.yml) has passed on the built commit: the GitHub
# release vVERSION, tagged at the built commit, with the zip; a check that
# the asset URL serves the same bytes; the commit of manifest.json, pushed as that exact commit to
# origin's main, which Jellyfin reads at
# https://raw.githubusercontent.com/jucor/jellyfin-plugin-waveform/main/manifest.json.
# Rerunning is safe: a dry run starts again from the committed manifest.json; an interrupted
# --publish resumes where it stopped (a release already made is checked, not made again; a
# manifest commit not pushed yet is pushed); once published, a rerun only checks the asset. It
# refuses a tag vVERSION at another commit, a release asset with other bytes, and a manifest
# listing a version .NET's Version.Parse rejects, which would break Jellyfin's whole catalogue.
# The DLL embeds the commit it is built at, so VERSION is always built at its tag's commit.
# tools/test_release.sh tests it without the network.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
repo=jucor/jellyfin-plugin-waveform
refuse() { echo "REFUSED: $*" >&2; exit 1; }
git() { command git -C "$here" "$@"; }

version=${1:?usage: tools/release.sh VERSION [--publish]}
publish=false
case "${2:-}" in
  '') ;;
  --publish) publish=true ;;
  *) echo "usage: tools/release.sh VERSION [--publish]" >&2; exit 2 ;;
esac
[[ $version =~ ^[0-9]+(\.[0-9]+){3}$ ]] || refuse "a version has four numbers: $version"
zipname=waveform_$version.zip
zip=$here/out/$zipname
notes=$here/out/release-notes-$version.md
url=https://github.com/$repo/releases/download/v$version/$zipname

# Versions .NET's Version.Parse rejects: Jellyfin parses each one in the manifest
# (VersionInfo.Version) and the error escapes InstallationManager.GetPackages.
bad_versions() {
  jq -r '[.[]?.versions[]?.version // ""] | map(select(
           (test("^[0-9]+(\\.[0-9]+){1,3}$") and (split(".") | all(length <= 10 and tonumber <= 2147483647))) | not))
         | join(", ")'
}
# The 10.11 line is frozen below the 12.x one (docs/DESIGN.md, Versions): Jellyfin offers the
# versions whose targetAbi is no higher than its own and installs the highest
# (InstallationManager.GetCompatibleVersions at v10.11.11 and v12.3), and a 12.x server can run a
# 10.11 build too, so an entry of an older line above the newest of a newer line would downgrade
# the newer servers. Prints each such pair of lines.
bad_lines() {
  jq -r 'def num: split(".") | map(tonumber) | . + [0, 0, 0, 0] | .[:4];
         [.[0].versions[]? | {line: ((.targetAbi // "0") | split(".")[0] | tonumber), version}]
         | group_by(.line)
         | map({line: .[0].line, newest: (map(.version) | max_by(num))})
         | . as $lines
         | [range(length) as $i | range($i + 1; length) as $j
            | select(($lines[$i].newest | num) >= ($lines[$j].newest | num))
            | "\($lines[$i].newest) for \($lines[$i].line).x is not below \($lines[$j].newest) for \($lines[$j].line).x"]
         | join("; ")'
}
listed_at() {  # the checksum VERSION has in manifest.json at a commit, or nothing
  { git show "$1:manifest.json" 2>/dev/null || echo '[]'; } \
    | jq -r --arg v "$version" '[.[0].versions[]? | select(.version == $v) | .checksum] | first // empty'
}
ci_run() {  # the latest CI run on a commit, as "status conclusion"; nothing if none
  command gh run list -R "$repo" --commit "$1" --workflow ci.yml --json status,conclusion --limit 1 \
    | jq -r '.[0] // empty | "\(.status) \(.conclusion)"'
}
tag_commit() {  # the commit tag vVERSION names on origin, or nothing
  git ls-remote origin "refs/tags/v$version" "refs/tags/v$version^{}" | sort -k2 | tail -1 | cut -f1
}

[ -z "$(git status --porcelain -- . ':!manifest.json')" ] || refuse "uncommitted changes besides manifest.json"
branch=$(git symbolic-ref -q --short HEAD) || refuse "HEAD is detached: check out main"
[ "$branch" = main ] || refuse "on branch $branch: releases are made from main"
git fetch -q origin main
head=$(git rev-parse HEAD)
upstream=$(git rev-parse origin/main)
committed=$({ git show HEAD:manifest.json 2>/dev/null || echo '[]'; })
bad=$(bad_versions <<<"$committed")
[ -z "$bad" ] || refuse "manifest.json lists versions .NET cannot parse ($bad): one breaks Jellyfin's whole catalogue"

if [ "$head" = "$upstream" ] && [ -z "$(listed_at HEAD)" ]; then
  state=new
  built=$head
elif [ "$head" = "$upstream" ]; then
  state=published
  checksum=$(listed_at HEAD)
  built=$(tag_commit)
  [ -n "$built" ] || refuse "manifest.json lists $version, but origin has no tag v$version"
elif [ "$(git rev-parse -q --verify HEAD~1 || true)" = "$upstream" ] && [ "$(git diff --name-only HEAD~1 HEAD)" = manifest.json ] \
    && [ -n "$(listed_at HEAD)" ] && [ -z "$(listed_at HEAD~1)" ]; then
  state=pending  # the manifest's commit of an interrupted --publish, not pushed yet
  checksum=$(listed_at HEAD)
  built=$upstream
else
  refuse "main ($head) is not origin/main ($upstream): pull, or push your work, first"
fi
tagged=$(tag_commit)
[ -z "$tagged" ] || [ "$tagged" = "$built" ] || refuse "tag v$version names $tagged on origin, not the built commit $built"

if [ "$state" = new ]; then
  "$here/tools/local.sh" build
  meta=$here/dist/meta.json
  [ "$(jq -r .version "$meta")" = "$version" ] || refuse "dist/meta.json is version $(jq -r .version "$meta"), not $version"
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
  jq --slurpfile meta "$meta" --arg url "$url" --arg sum "$checksum" '
    ($meta[0]) as $m
    | ({version: $m.version, changelog: $m.changelog, targetAbi: $m.targetAbi, sourceUrl: $url,
        checksum: $sum, timestamp: $m.timestamp}) as $entry
    | if length == 0 then [{versions: []}] else . end
    | .[0] |= ({guid: $m.guid, name: $m.name, description: $m.description, overview: $m.overview,
                owner: $m.owner, category: $m.category, versions: ([$entry] + (.versions // []))})' \
    <<<"$committed" > "$here/manifest.json"
  [ -z "$(bad_versions < "$here/manifest.json")" ] || refuse "the new manifest.json lists a version .NET cannot parse"
  lines=$(bad_lines < "$here/manifest.json")
  if [ -n "$lines" ]; then
    git checkout -q -- manifest.json 2>/dev/null || rm -f "$here/manifest.json"
    refuse "a server of the newer line would install the older line's build: $lines (Jellyfin 10.11 is frozen below 12.x)"
  fi
  echo "listed $version in manifest.json, checksum $checksum"
  echo
  echo "The public steps (Julien's yes first), once CI has passed on $built:"
  echo "  gh run list -R $repo --commit $built --workflow ci.yml --json status,conclusion --limit 1   # completed, success"
  echo "  gh release create v$version $zip -R $repo --target $built --title \"Waveform $version\" --notes-file $notes"
  echo "  curl -fsSL $url | md5sum   # must print $checksum"
  echo "  git -C $here add manifest.json"
  echo "  git -C $here commit -m \"List $version in the plugin repository\" -- manifest.json"
  echo "  git -C $here push origin HEAD:refs/heads/main"
elif [ "$state" = pending ]; then
  echo "$version is listed in the manifest commit $head, not pushed yet: the release is checked, then that commit pushed"
  echo "  curl -fsSL $url | md5sum   # must print $checksum"
  echo "  git -C $here push origin $head:refs/heads/main"
else
  echo "$version is already published at $built: only its asset is checked"
  echo "  curl -fsSL $url | md5sum   # must print $checksum"
fi
$publish || exit 0

ci=$(ci_run "$built") || refuse "could not ask GitHub for CI's runs on $built"
[ "$ci" = "completed success" ] || refuse "CI has not passed on the built commit $built (latest run: ${ci:-none})"

if [ "$state" = new ]; then
  # A release left by an interrupted run is checked, not made again (gh would ignore --target for
  # a tag that exists).
  if assets=$(command gh release view "v$version" -R "$repo" --json assets --jq '.assets[].name' 2>/dev/null); then
    grep -qxF "$zipname" <<<"$assets" || command gh release upload "v$version" "$zip" -R "$repo"
  else
    command gh release create "v$version" "$zip" -R "$repo" --target "$built" --title "Waveform $version" --notes-file "$notes"
  fi
  [ "$(tag_commit)" = "$built" ] || refuse "tag v$version does not name the built commit $built"
fi
served=$(curl -fsSL "$url" | md5sum | cut -d' ' -f1) || refuse "could not download $url"
[ "$served" = "$checksum" ] || refuse "the release asset's MD5 is $served, not $checksum: manifest.json not pushed"
case "$state" in
  new)
    git add manifest.json
    git commit -q -m "List $version in the plugin repository" -- manifest.json
    git push -q origin "$(git rev-parse HEAD):refs/heads/main"
    echo "published $version" ;;
  pending)
    git push -q origin "$head:refs/heads/main"
    echo "published $version" ;;
  published)
    echo "$version is published, and its asset is the one listed" ;;
esac
