#!/usr/bin/env bash
# Test of tools/release.sh that never reaches the network nor builds. git is the real one, on a
# temp repository whose origin is a temp bare repository (hooks make its push or a commit fail on
# demand); gh and curl are stand-ins that keep releases in a temp folder; tools/local.sh is a
# stand-in that writes a DLL naming the commit it was built at, as the real build embeds it.
# Run from anywhere: tools/test_release.sh
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
t=$(mktemp -d)
trap 'rm -rf "$t"' EXIT
repo=$t/repo
origin=$t/origin.git
version=9.8.7.6   # matches no real version
url=https://github.com/jucor/jellyfin-plugin-waveform/releases/download/v$version/waveform_$version.zip
fails=0
check() { if eval "$2"; then echo "PASS $1"; else echo "FAIL $1"; fails=$((fails + 1)); fi; }
g() { git -C "$repo" "$@"; }
export GIT_AUTHOR_NAME=test GIT_AUTHOR_EMAIL=test@example.invalid GIT_COMMITTER_NAME=test GIT_COMMITTER_EMAIL=test@example.invalid
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1

mkdir -p "$t/bin"
# gh: release view/create/upload on releases kept in $t/gh/<tag>/. create makes the tag in the
# bare origin at --target only if the tag is not there yet, as the real gh does. run list gives
# the latest CI run on a commit: a success, unless $t/ci-none, $t/ci-failure or $t/ci-running.
cat > "$t/bin/gh" <<EOF
#!/usr/bin/env bash
[ -e "$t/fail-gh" ] && { echo "gh: failed on purpose" >&2; exit 1; }
echo "\$*" >> "$t/gh.log"  # the calls that went through
tag=\$3
case "\$1 \$2" in
  "run list")
    [ "\$3 \$4 \$5" = "-R jucor/jellyfin-plugin-waveform --commit" ] && [ "\$7 \$8" = "--workflow ci.yml" ] || exit 98
    if [ -e "$t/ci-none" ]; then echo '[]'
    elif [ -e "$t/ci-failure" ]; then echo '[{"status": "completed", "conclusion": "failure"}]'
    elif [ -e "$t/ci-running" ]; then echo '[{"status": "in_progress", "conclusion": ""}]'
    else echo '[{"status": "completed", "conclusion": "success"}]'; fi ;;
  "release view")
    [ -d "$t/gh/\$tag" ] || { echo "release not found" >&2; exit 1; }
    [ "\$4 \$5" = "-R jucor/jellyfin-plugin-waveform" ] || exit 98
    ls "$t/gh/\$tag" ;;
  "release create")
    [ "\$5 \$6" = "-R jucor/jellyfin-plugin-waveform" ] || exit 98
    [ "\$7" = --target ] || exit 98
    git -C "$origin" rev-parse -q --verify "refs/tags/\$tag" >/dev/null || git -C "$origin" tag "\$tag" "\$8"
    mkdir -p "$t/gh/\$tag"; cp "\$4" "$t/gh/\$tag/" ;;
  "release upload")
    [ -d "$t/gh/\$tag" ] || exit 1
    cp "\$4" "$t/gh/\$tag/" ;;
  *) echo "gh \$*" >> "$t/refused.txt"; exit 99 ;;
esac
EOF
# curl: only the release asset, as uploaded.
cat > "$t/bin/curl" <<EOF
#!/usr/bin/env bash
echo "\$*" >> "$t/curl.log"
[ -e "$t/fail-curl" ] && exit 22
[ "\${!#}" = "$url" ] || { echo "curl \$*" >> "$t/refused.txt"; exit 99; }
f="$t/gh/v$version/waveform_$version.zip"
[ -f "\$f" ] || exit 22
cat "\$f"; [ -e "$t/tamper" ] && echo tampered
exit 0
EOF
chmod +x "$t/bin/"*

meta() {  # meta.json of a version [and targetAbi]
  cat <<EOF
{
  "category": "General",
  "changelog": "Test changelog: \"quoted\" and accented, é.",
  "description": "Alpha: test description.",
  "guid": "6460bde7-334e-47fa-b25d-f5c662e0333a",
  "name": "Waveform",
  "overview": "Alpha: test overview",
  "owner": "jucor",
  "targetAbi": "${2:-12.3.0.0}",
  "timestamp": "2026-12-06T23:05:00.0000000Z",
  "version": "$1",
  "status": "Active",
  "autoUpdate": false,
  "imagePath": "",
  "assemblies": ["Jellyfin.Plugin.Waveform.dll"]
}
EOF
}

fresh() {  # a fresh origin and clone on main, in step, with meta.json of $version
  rm -rf "$repo" "$origin" "$t/gh" "$t"/*.log "$t"/fail-* "$t"/ci-* "$t/tamper" "$t/refused.txt"
  git init -q --bare -b main "$origin"
  cat > "$origin/hooks/pre-receive" <<EOF
#!/usr/bin/env bash
[ -e "$t/fail-push" ] && { echo "push refused on purpose" >&2; exit 1; }
exit 0
EOF
  chmod +x "$origin/hooks/pre-receive"
  git init -q -b main "$repo"
  mkdir -p "$repo/tools"
  cp "$here/tools/release.sh" "$repo/tools/"
  cat > "$repo/tools/local.sh" <<EOF
#!/usr/bin/env bash
[ "\$1" = build ] || exit 2
echo build >> "$t/build.log"
rm -rf "$repo/out" "$repo/dist"; mkdir -p "$repo/dist"
printf 'the plugin, built at %s' "\$(git -C "$repo" rev-parse HEAD)" > "$repo/dist/Jellyfin.Plugin.Waveform.dll"
cp "$repo/meta.json" "$repo/dist/"
EOF
  chmod +x "$repo/tools/local.sh"
  printf 'out/\ndist/\n' > "$repo/.gitignore"
  meta "$version" > "$repo/meta.json"
  cat > "$repo/.git/hooks/pre-commit" <<EOF
#!/usr/bin/env bash
[ -e "$t/fail-commit" ] && { echo "commit refused on purpose" >&2; exit 1; }
exit 0
EOF
  chmod +x "$repo/.git/hooks/pre-commit"
  g add -A && g commit -q -m start && g remote add origin "$origin" && g push -q origin main 2>/dev/null
}
release() { PATH="$t/bin:$PATH" "$repo/tools/release.sh" "$@" > "$t/out" 2>&1; }
builds() { [ -e "$t/build.log" ] && wc -l < "$t/build.log" || echo 0; }
creates() { if [ -e "$t/gh.log" ]; then grep -c "^release create" "$t/gh.log" || true; else echo 0; fi; }
zip_md5() { md5sum < "$repo/out/waveform_$version.zip" | cut -d' ' -f1; }
zip_names() {
  uv run --no-project python -c 'import sys, zipfile; print(" ".join(sorted(zipfile.ZipFile(sys.argv[1]).namelist())))' "$repo/out/waveform_$version.zip"
}
origin_lists() { git -C "$origin" show main:manifest.json 2>/dev/null | jq -r --arg v "$1" '[.[0].versions[] | select(.version == $v)] | length' 2>/dev/null || echo 0; }
in_step() { [ "$(g rev-parse HEAD)" = "$(git -C "$origin" rev-parse main)" ]; }
nothing_made() { ! [ -d "$t/gh" ] && ! git -C "$origin" rev-parse -q --verify "refs/tags/v$version" >/dev/null; }

# --- a dry run
fresh
built_at=$(g rev-parse HEAD)
release "$version" && rc=0 || rc=$?
check "a dry run succeeds (rc $rc: $(tail -1 "$t/out"))" '[ "$rc" = 0 ]'
check "the zip holds the DLL and meta.json at its root, nothing else ($(zip_names 2>&1))" \
  '[ "$(zip_names)" = "Jellyfin.Plugin.Waveform.dll meta.json" ]'
check "manifest.json: one package with Jellyfin's fields, from meta.json" \
  '[ "$(jq -c ".[0] | {guid, name, description, overview, owner, category}" "$repo/manifest.json")" = "$(jq -c "{guid, name, description, overview, owner, category}" "$repo/meta.json")" ] && [ "$(jq length "$repo/manifest.json")" = 1 ]'
# Jellyfin 12.3 reads these names (JsonPropertyName in MediaBrowser.Model/Updates/PackageInfo.cs
# and VersionInfo.cs at v12.3); imageUrl is optional and left out.
check "manifest.json has exactly the keys Jellyfin 12.3 reads" \
  '[ "$(jq -c ".[0] | keys" "$repo/manifest.json")" = "[\"category\",\"description\",\"guid\",\"name\",\"overview\",\"owner\",\"versions\"]" ] && [ "$(jq -c ".[0].versions[0] | keys" "$repo/manifest.json")" = "[\"changelog\",\"checksum\",\"sourceUrl\",\"targetAbi\",\"timestamp\",\"version\"]" ]'
check "the version lists the zip's MD5, the asset URL, meta.json's changelog, targetAbi and timestamp" \
  '[ "$(jq -c ".[0].versions[0]" "$repo/manifest.json")" = "$(jq -c --arg c "$(zip_md5)" --arg u "$url" "{version, changelog, targetAbi, sourceUrl: \$u, checksum: \$c, timestamp}" "$repo/meta.json")" ]'
check "prints the release at the built commit, with notes from the changelog" \
  'grep -qF "gh release create v$version $repo/out/waveform_$version.zip -R jucor/jellyfin-plugin-waveform --target $built_at --title \"Waveform $version\" --notes-file $repo/out/release-notes-$version.md" "$t/out" && grep -qF "Test changelog: \"quoted\" and accented, é." "$repo/out/release-notes-$version.md"'
check "prints the asset check, the manifest's commit and the push of that commit" \
  'grep -qF "curl -fsSL $url | md5sum" "$t/out" && grep -qF "git -C $repo commit -m \"List $version in the plugin repository\" -- manifest.json" "$t/out" && grep -qF "git -C $repo push origin HEAD:refs/heads/main" "$t/out"'
check "prints the check that CI passed on the built commit" \
  'grep -qF "gh run list -R jucor/jellyfin-plugin-waveform --commit $built_at --workflow ci.yml --json status,conclusion --limit 1" "$t/out"'
check "runs none of them" 'nothing_made && in_step && ! [ -e "$t/curl.log" ] && ! [ -e "$t/gh.log" ]'

release "$version" && rc=0 || rc=$?
check "again: the same manifest.json, still one entry (rc $rc)" '[ "$rc" = 0 ] && [ "$(jq "[.[0].versions[]] | length" "$repo/manifest.json")" = 1 ]'

# --- what it starts from
fresh
printf '%s\n' '[{"guid": "6460bde7-334e-47fa-b25d-f5c662e0333a", "name": "Waveform", "versions": [{"version": "0.0.0.9", "checksum": "abandoned"}]}]' > "$repo/manifest.json"
release "$version" && rc=0 || rc=$?
check "starts from the committed manifest.json, not a leftover in the tree (rc $rc)" \
  '[ "$rc" = 0 ] && [ "$(jq -r "[.[0].versions[].version] | join(\" \")" "$repo/manifest.json")" = "$version" ]'

fresh
printf '%s\n' '[{"guid": "6460bde7-334e-47fa-b25d-f5c662e0333a", "name": "Waveform", "versions": [{"version": "0.0.0.1", "checksum": "00"}]}]' > "$repo/manifest.json"
g add manifest.json && g commit -q -m "list 0.0.0.1" && g push -q origin main 2>/dev/null
release "$version" && rc=0 || rc=$?
check "puts the new version first, keeping the committed ones (rc $rc)" \
  '[ "$(jq -r "[.[0].versions[].version] | join(\" \")" "$repo/manifest.json")" = "$version 0.0.0.1" ]'

fresh
printf '%s\n' '[{"guid": "6460bde7-334e-47fa-b25d-f5c662e0333a", "name": "Waveform", "versions": [{"version": "1.2.3.4.5", "checksum": "00"}]}]' > "$repo/manifest.json"
g add manifest.json && g commit -q -m "a bad version" && g push -q origin main 2>/dev/null
release "$version" && rc=0 || rc=$?
check "refuses a listed version .NET's Version.Parse rejects, which would break the whole catalogue (rc $rc)" \
  '[ "$rc" != 0 ] && grep -q "^REFUSED.*1.2.3.4.5" "$t/out"'

# --- where it may run from
fresh
echo change >> "$repo/meta.json"
release "$version" && rc=0 || rc=$?
check "refuses uncommitted changes, before building (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && [ "$(builds)" = 0 ]'

fresh
g checkout -q --detach
release "$version" --publish && rc=0 || rc=$?
check "refuses a detached HEAD, before building or releasing (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && [ "$(builds)" = 0 ] && nothing_made'

fresh
g checkout -q -b side
release "$version" --publish && rc=0 || rc=$?
check "refuses a branch other than main (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && [ "$(builds)" = 0 ] && nothing_made'

fresh
echo more > "$repo/more" && g add more && g commit -q -m more && g push -q origin main 2>/dev/null && g reset -q --hard HEAD~1
release "$version" --publish && rc=0 || rc=$?
check "refuses main behind origin/main (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && [ "$(builds)" = 0 ] && nothing_made'

fresh
echo more > "$repo/more" && g add more && g commit -q -m "not pushed"
release "$version" --publish && rc=0 || rc=$?
check "refuses main ahead of origin/main with work not pushed (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && [ "$(builds)" = 0 ] && nothing_made'

fresh
release 9.8.7.5 && rc=0 || rc=$?
check "refuses a version that is not the build's (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && ! [ -e "$repo/manifest.json" ]'

fresh
git -C "$origin" tag "v$version" "$(g rev-parse HEAD)"
echo more > "$repo/more" && g add more && g commit -q -m more && g push -q origin main 2>/dev/null
release "$version" --publish && rc=0 || rc=$?
check "refuses a tag v$version at another commit, before releasing (rc $rc)" '[ "$rc" != 0 ] && grep -q "^REFUSED.*tag" "$t/out" && [ "$(creates)" = 0 ]'

# --- publishing
fresh
built_at=$(g rev-parse HEAD)
release "$version" --publish && rc=0 || rc=$?
check "--publish succeeds (rc $rc: $(tail -1 "$t/out"))" '[ "$rc" = 0 ]'
check "the release's tag names the built commit" '[ "$(git -C "$origin" rev-parse "v$version")" = "$built_at" ]'
check "--publish asked CI about the built commit" 'grep -q "^run list -R jucor/jellyfin-plugin-waveform --commit $built_at --workflow ci.yml" "$t/gh.log"'
check "origin's main lists $version, and is the manifest's commit on top of the built one" \
  '[ "$(origin_lists $version)" = 1 ] && in_step && [ "$(g rev-parse HEAD~1)" = "$built_at" ] && [ "$(g diff --name-only HEAD~1 HEAD)" = manifest.json ]'
release "$version" --publish && rc=0 || rc=$?
check "run again once published: checks the asset, builds and releases nothing more (rc $rc)" \
  '[ "$rc" = 0 ] && [ "$(builds)" = 1 ] && [ "$(creates)" = 1 ] && in_step'

for step in gh curl commit push; do
  fresh
  built_at=$(g rev-parse HEAD)
  touch "$t/fail-$step"
  release "$version" --publish && rc=0 || rc=$?
  check "a failing $step stops --publish with an error, origin's main untouched (rc $rc)" \
    '[ "$rc" != 0 ] && [ "$(origin_lists $version)" = 0 ] && [ "$(git -C "$origin" rev-parse main)" = "$built_at" ]'
  rm "$t/fail-$step"
  release "$version" --publish && rc=0 || rc=$?
  check "  then a rerun finishes it: one release, tagged at the built commit, listed on origin (rc $rc: $(tail -1 "$t/out"))" \
    '[ "$rc" = 0 ] && [ "$(creates)" = 1 ] && [ "$(git -C "$origin" rev-parse "v$version")" = "$built_at" ] && [ "$(origin_lists $version)" = 1 ] && in_step'
done

# --- the 10.11 line frozen below the 12.x one: a 12.x server can run a 10.11 build too, and
# installs the highest version it may run, so a 10.11 entry above the newest 12.x one would
# downgrade it.
listing() {  # listing VERSION:TARGETABI...: a committed manifest.json of those entries
  local entries=""
  for e in "$@"; do entries+="${entries:+,}{\"version\": \"${e%%:*}\", \"targetAbi\": \"${e#*:}\", \"checksum\": \"00\"}"; done
  printf '[{"guid": "6460bde7-334e-47fa-b25d-f5c662e0333a", "name": "Waveform", "versions": [%s]}]\n' "$entries" > "$repo/manifest.json"
  g add manifest.json && g commit -q -m listing && g push -q origin main 2>/dev/null
}
fresh
meta "$version" 10.11.0.0 > "$repo/meta.json" && g commit -q -am "a 10.11 build" && g push -q origin main 2>/dev/null
listing 9.8.7.1:12.0.0.0 9.8.7.0:10.11.0.0
release "$version" && rc=0 || rc=$?
check "refuses to list a 10.11 build above the newest 12.x one (rc $rc)" \
  '[ "$rc" != 0 ] && grep -q "^REFUSED.*10.11" "$t/out" && [ "$(git -C "$repo" status --porcelain manifest.json)" = "" ]'

fresh
meta "$version" 10.11.0.0 > "$repo/meta.json" && g commit -q -am "a 10.11 build" && g push -q origin main 2>/dev/null
listing 9.8.7.5:10.11.0.0 9.8.7.4:10.11.0.0
release "$version" && rc=0 || rc=$?
check "lists a 10.11 build when there is no 12.x one, as at 0.5.0.0 (rc $rc)" '[ "$rc" = 0 ]'

fresh
meta "$version" 10.11.0.0 > "$repo/meta.json" && g commit -q -am "a 10.11 build" && g push -q origin main 2>/dev/null
listing 9.9.0.0:12.0.0.0 9.8.0.0:10.11.0.0
release "$version" && rc=0 || rc=$?
check "lists a 10.11 build below the newest 12.x one (rc $rc)" '[ "$rc" = 0 ]'

fresh
listing 9.8.7.9:10.11.0.0 9.8.7.0:12.0.0.0
release "$version" --publish && rc=0 || rc=$?
check "refuses to publish a 12.x build that would still sit below a 10.11 one (rc $rc)" \
  '[ "$rc" != 0 ] && grep -q "^REFUSED.*10.11" "$t/out" && nothing_made'

for ci in none failure running; do
  fresh
  touch "$t/ci-$ci"
  release "$version" --publish && rc=0 || rc=$?
  check "--publish refuses when CI on the built commit is $ci, before releasing (rc $rc)" \
    '[ "$rc" != 0 ] && grep -q "^REFUSED.*CI" "$t/out" && [ "$(creates)" = 0 ] && nothing_made && in_step'
done

fresh
touch "$t/tamper"
release "$version" --publish && rc=0 || rc=$?
check "--publish stops if the served asset differs, before committing anything (rc $rc)" \
  '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && in_step && [ "$(origin_lists $version)" = 0 ]'

check "gh and curl went to the stand-ins' allowed commands only" '! [ -e "$t/refused.txt" ]'
echo
[ "$fails" = 0 ] && echo "OK" || { echo "FAILED: $fails check(s)"; echo "--- last release output:"; cat "$t/out"; exit 1; }
