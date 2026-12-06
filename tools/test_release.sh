#!/usr/bin/env bash
# Test of tools/release.sh that never reaches the network nor builds: git, gh and curl are
# stand-ins first on PATH, tools/local.sh is a stand-in that writes dist/, and the repository is a
# temp copy of the files release.sh reads.
# Run from anywhere: tools/test_release.sh
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
t=$(mktemp -d)
trap 'rm -rf "$t"' EXIT
repo=$t/repo
version=9.8.7.6   # matches no real version
sha=0123456789abcdef0123456789abcdef01234567
url=https://github.com/jucor/jellyfin-plugin-waveform/releases/download/v$version/waveform_$version.zip
fails=0
check() { if eval "$2"; then echo "PASS $1"; else echo "FAIL $1"; fails=$((fails + 1)); fi; }

mkdir -p "$t/bin" "$repo/tools"
cp "$here/tools/release.sh" "$repo/tools/"
# What tools/local.sh build leaves: the DLL and meta.json in dist/ (out/ emptied first).
cat > "$repo/tools/local.sh" <<EOF
#!/usr/bin/env bash
[ "\$1" = build ] || exit 2
echo build >> "$t/build.log"
rm -rf "$repo/out" "$repo/dist"; mkdir -p "$repo/dist"
printf 'the plugin %s' "\$(cat "$t/dll")" > "$repo/dist/Jellyfin.Plugin.Waveform.dll"
cp "$repo/meta.json" "$repo/dist/"
EOF
chmod +x "$repo/tools/local.sh"

# git: a clean tree whose HEAD is on origin/main, unless $t/dirty or $t/unpushed say otherwise;
# fetch, add, commit and push are only logged.
cat > "$t/bin/git" <<EOF
#!/usr/bin/env bash
[ "\$1" = -C ] && shift 2
echo "\$*" >> "$t/git.log"
case "\$1" in
  status) [ -e "$t/dirty" ] && echo ' M README.md'; exit 0 ;;
  rev-parse) echo $sha ;;
  merge-base) [ -e "$t/unpushed" ] && exit 1; exit 0 ;;
  fetch|add|commit|push) exit 0 ;;
  *) echo "git \$*" >> "$t/refused.txt"; exit 99 ;;
esac
EOF
# gh: only release create, whose asset it "uploads" where the curl stand-in serves it.
cat > "$t/bin/gh" <<EOF
#!/usr/bin/env bash
echo "\$*" >> "$t/gh.log"
[ "\$1 \$2" = "release create" ] || { echo "gh \$*" >> "$t/refused.txt"; exit 99; }
cp "\$4" "$t/served"
[ -e "$t/tamper" ] && echo tampered >> "$t/served"
exit 0
EOF
# curl: only the release asset, as uploaded.
cat > "$t/bin/curl" <<EOF
#!/usr/bin/env bash
echo "\$*" >> "$t/curl.log"
[ "\${!#}" = "$url" ] || { echo "curl \$*" >> "$t/refused.txt"; exit 99; }
cat "$t/served"
EOF
chmod +x "$t/bin/"*

fresh() {  # a fresh repository: meta.json of $version, no manifest.json unless asked
  rm -rf "$repo/out" "$repo/dist" "$repo/manifest.json" "$t"/*.log "$t/dirty" "$t/unpushed" "$t/tamper" "$t/served"
  echo one > "$t/dll"
  cat > "$repo/meta.json" <<EOF2
{
  "category": "General",
  "changelog": "Test changelog: \"quoted\" and accented, é.",
  "description": "Alpha: test description.",
  "guid": "6460bde7-334e-47fa-b25d-f5c662e0333a",
  "name": "Waveform",
  "overview": "Alpha: test overview",
  "owner": "jucor",
  "targetAbi": "12.3.0.0",
  "timestamp": "2026-12-06T23:05:00.0000000Z",
  "version": "$version",
  "status": "Active",
  "autoUpdate": false,
  "imagePath": "",
  "assemblies": ["Jellyfin.Plugin.Waveform.dll"]
}
EOF2
}
release() { PATH="$t/bin:$PATH" "$repo/tools/release.sh" "$@" > "$t/out" 2>&1; }
zip_md5() { md5sum < "$repo/out/waveform_$version.zip" | cut -d' ' -f1; }
listed() { jq -r --arg v "$1" '[.[0].versions[] | select(.version == $v)] | length' "$repo/manifest.json"; }
zip_names() {
  uv run --no-project python -c 'import sys, zipfile; print(" ".join(sorted(zipfile.ZipFile(sys.argv[1]).namelist())))' "$repo/out/waveform_$version.zip"
}

fresh
release "$version" && rc=0 || rc=$?
check "a dry run succeeds (rc $rc: $(tail -1 "$t/out"))" '[ "$rc" = 0 ]'
check "builds with tools/local.sh" 'grep -q build "$t/build.log"'
check "the zip holds the DLL and meta.json at its root, nothing else ($(zip_names 2>&1))" \
  '[ "$(zip_names)" = "Jellyfin.Plugin.Waveform.dll meta.json" ]'
check "manifest.json: one package, Jellyfin's fields, from meta.json" \
  '[ "$(jq -c ".[0] | {guid, name, description, overview, owner, category}" "$repo/manifest.json")" = "$(jq -c "{guid, name, description, overview, owner, category}" "$repo/meta.json")" ] && [ "$(jq length "$repo/manifest.json")" = 1 ]'
check "the version lists the zip's MD5, the asset URL, meta.json's changelog, targetAbi and timestamp" \
  '[ "$(jq -c ".[0].versions[0]" "$repo/manifest.json")" = "$(jq -c --arg c "$(zip_md5)" --arg u "$url" "{version, changelog, targetAbi, sourceUrl: \$u, checksum: \$c, timestamp}" "$repo/meta.json")" ]'
# Jellyfin 12.3 reads these names (JsonPropertyName in MediaBrowser.Model/Updates/PackageInfo.cs
# and VersionInfo.cs at v12.3); imageUrl is optional and left out.
check "manifest.json has exactly the keys Jellyfin 12.3 reads" \
  '[ "$(jq -c ".[0] | keys" "$repo/manifest.json")" = "[\"category\",\"description\",\"guid\",\"name\",\"overview\",\"owner\",\"versions\"]" ] && [ "$(jq -c ".[0].versions[0] | keys" "$repo/manifest.json")" = "[\"changelog\",\"checksum\",\"sourceUrl\",\"targetAbi\",\"timestamp\",\"version\"]" ]'
check "prints the release command, tagged at HEAD, with notes from the changelog" \
  'grep -qF "gh release create v$version $repo/out/waveform_$version.zip -R jucor/jellyfin-plugin-waveform --target $sha --title \"Waveform $version\" --notes-file $repo/out/release-notes-$version.md" "$t/out" && grep -qF "Test changelog: \"quoted\" and accented, é." "$repo/out/release-notes-$version.md"'
check "prints the check of the served asset, then the manifest's commit and push" \
  'grep -qF "curl -fsSL $url | md5sum" "$t/out" && grep -qF "git -C $repo commit -m \"List $version in the plugin repository\" -- manifest.json" "$t/out" && grep -qF "git -C $repo push origin main" "$t/out"'
check "runs none of them" '! [ -e "$t/gh.log" ] && ! [ -e "$t/curl.log" ] && ! grep -qE "^(add|commit|push)" "$t/git.log"'

release "$version" && rc=0 || rc=$?
check "again, with manifest.json as the one change: no second entry (rc $rc)" '[ "$rc" = 0 ] && [ "$(listed $version)" = 1 ]'

echo two > "$t/dll"
cp "$repo/manifest.json" "$t/manifest.before" 2>/dev/null || : > "$t/manifest.before"
release "$version" && rc=0 || rc=$?
check "refuses a version listed with another checksum, leaving manifest.json (rc $rc)" \
  '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && cmp -s "$repo/manifest.json" "$t/manifest.before"'

fresh
echo '[{"guid": "6460bde7-334e-47fa-b25d-f5c662e0333a", "name": "Waveform", "versions": [{"version": "0.0.0.1", "checksum": "00"}]}]' > "$repo/manifest.json"
release "$version" && rc=0 || rc=$?
check "puts the new version first, keeping the older ones (rc $rc)" \
  '[ "$(jq -r "[.[0].versions[].version] | join(\" \")" "$repo/manifest.json")" = "$version 0.0.0.1" ]'

fresh
touch "$t/dirty"
release "$version" && rc=0 || rc=$?
check "refuses uncommitted changes, before building (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && ! [ -e "$t/build.log" ]'

fresh
touch "$t/unpushed"
release "$version" && rc=0 || rc=$?
check "refuses a HEAD not on origin/main, before building (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && ! [ -e "$t/build.log" ]'

fresh
release 9.8.7.5 && rc=0 || rc=$?
check "refuses a version that is not the build's (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && ! [ -e "$repo/manifest.json" ]'

fresh
release "$version" --publish && rc=0 || rc=$?
check "--publish succeeds (rc $rc: $(tail -1 "$t/out"))" '[ "$rc" = 0 ]'
check "--publish creates the release as printed" \
  'grep -qF "release create v$version $repo/out/waveform_$version.zip -R jucor/jellyfin-plugin-waveform --target $sha --title Waveform $version --notes-file $repo/out/release-notes-$version.md" "$t/gh.log"'
check "--publish checks the served asset, then commits and pushes manifest.json" \
  'grep -qF "$url" "$t/curl.log" && grep -q "^commit -m List $version in the plugin repository -- manifest.json" "$t/git.log" && grep -q "^push origin main" "$t/git.log"'

fresh
touch "$t/tamper"
release "$version" --publish && rc=0 || rc=$?
check "--publish stops if the served asset differs, before committing anything (rc $rc)" \
  '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && ! grep -qE "^(commit|push)" "$t/git.log"'

check "git, gh and curl went to the stand-ins' allowed commands only" '! [ -e "$t/refused.txt" ]'
echo
[ "$fails" = 0 ] && echo "OK" || { echo "FAILED: $fails check(s)"; echo "--- last release output:"; cat "$t/out"; exit 1; }
