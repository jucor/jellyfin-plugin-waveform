#!/usr/bin/env bash
# Test of tools/deploy.sh that never reaches the NAS: ssh, curl and systemctl are stand-ins
# first on PATH, the NAS's /volume2 is a temp dir, and the user's systemd is out of reach.
# Run from anywhere: tools/test_deploy.sh
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
t=$(mktemp -d)
trap 'rm -rf "$t"' EXIT
plugins=$t/nas/volume2/docker/jellyfin/config/plugins
version=9.8.7.6   # matches no real version
fails=0
check() { if eval "$2"; then echo "PASS $1"; else echo "FAIL $1"; fails=$((fails + 1)); fi; }

mkdir -p "$t/bin" "$t/run" "$t/repo/tools" "$t/repo/dist"
cp "$here/tools/deploy.sh" "$t/repo/tools/"
printf 'new dll' > "$t/repo/dist/Jellyfin.Plugin.Waveform.dll"
printf '{"name": "Waveform", "version": "%s"}\n' "$version" > "$t/repo/dist/meta.json"
echo 'JELLYFIN_API_KEY="not-a-key"' > "$t/env"

# ssh: only to nas_optiplex, and only commands on the stand-in /volume2, run here without the
# sudo; the Jellyfin restart is only logged. With $t/corrupt, every copy arrives damaged.
cat > "$t/bin/ssh" <<EOF
#!/usr/bin/env bash
echo "\$*" >> "$t/ssh.log"
[ "\$1" = nas_optiplex ] || { echo "ssh to \$1" >> "$t/refused.txt"; exit 99; }
cmd=\${2//\/volume2\//$t/nas/volume2/}
cmd=\${cmd//sudo -n -u plex /}
case \$cmd in
  "cd $t/nas/volume2/docker && docker compose -f jellyfin.yml restart jellyfin") echo RESTART >> "$t/ssh.log"; exit 0 ;;
  *"$t/nas/"*) ;;
  *) echo "ssh: \$2" >> "$t/refused.txt"; exit 99 ;;
esac
[ -e "$t/corrupt" ] && [[ \$cmd == tee* ]] && cmd="sed s/^/damaged/ | \$cmd"
exec bash -c "\$cmd"
EOF
# curl: Jellyfin as the stand-in NAS shows it. /Sessions plays something when $t/playing exists,
# or from its second call on when $t/playing-later exists; /Plugins lists one Waveform per
# Waveform_* folder, with the version in its name.
cat > "$t/bin/curl" <<EOF
#!/usr/bin/env bash
url=\${!#}
case \$url in
  http://192.168.1.61:8096/Sessions)
    echo x >> "$t/sessions.calls"
    if [ -e "$t/playing" ] || { [ -e "$t/playing-later" ] && [ "\$(wc -l < "$t/sessions.calls")" -ge 2 ]; }; then
      echo '[{"NowPlayingItem": {}}]'
    else
      echo '[]'
    fi ;;
  http://192.168.1.61:8096/ScheduledTasks) echo '[]' ;;
  http://192.168.1.61:8096/System/Info/Public) echo '{"Version": "12.3.0"}' ;;
  http://192.168.1.61:8096/Plugins)
    for d in "$plugins"/Waveform_*; do [ -d "\$d" ] && echo "\${d##*_}"; done \
      | jq -R '{Id: "6460bde7334e47fab25df5c662e0333a", Status: "Active", Version: .}' | jq -s . ;;
  *) echo "curl \$url" >> "$t/refused.txt"; exit 99 ;;
esac
EOF
cat > "$t/bin/systemctl" <<EOF
#!/usr/bin/env bash
echo "\$*" >> "$t/systemctl.log"
[ "\$2" = is-active ] && { echo inactive; exit 3; }
exit 0
EOF
chmod +x "$t/bin/"*

nas() {  # a fresh stand-in NAS: two old versions, the data folder, another plugin
  rm -rf "$t/nas" "$t"/*.log "$t/playing" "$t/playing-later" "$t/corrupt" "$t/sessions.calls"
  mkdir -p "$plugins/Waveform_1.0.0.0" "$plugins/Waveform_1.1.0.0" "$plugins/Jellyfin.Plugin.Waveform" "$plugins/Next Up Cutoff_1.0.0.0"
  echo old > "$plugins/Waveform_1.0.0.0/Jellyfin.Plugin.Waveform.dll"
  echo old > "$plugins/Waveform_1.1.0.0/Jellyfin.Plugin.Waveform.dll"
  touch "$plugins/Jellyfin.Plugin.Waveform/.nobackup" "$plugins/Next Up Cutoff_1.0.0.0/meta.json"
  echo '{}' > "$plugins/Jellyfin.Plugin.Waveform/0123456789abcdef0123456789abcdef.json"
}
# No session bus and a runtime dir of its own: a real `systemctl --user` could not reach the
# user's timers even if the stand-in were bypassed.
deploy() {
  env -u DBUS_SESSION_BUS_ADDRESS XDG_RUNTIME_DIR="$t/run" PATH="$t/bin:$PATH" WAVEFORM_ENV="$t/env" \
    "$t/repo/tools/deploy.sh" "$@" > "$t/out" 2>&1
}
waveform_folders() { (cd "$plugins" && ls -d Waveform_* 2>/dev/null | tr '\n' ' '); }
data_kept() { [ -e "$plugins/Jellyfin.Plugin.Waveform/.nobackup" ] && [ -e "$plugins/Jellyfin.Plugin.Waveform/0123456789abcdef0123456789abcdef.json" ] && [ -e "$plugins/Next Up Cutoff_1.0.0.0/meta.json" ]; }
olds_kept() { [ "$(waveform_folders)" = "Waveform_1.0.0.0 Waveform_1.1.0.0 " ] || [ "$(waveform_folders)" = "Waveform_1.0.0.0 Waveform_1.1.0.0 Waveform_$version " ]; }
restarted() { grep -q RESTART "$t/ssh.log" 2>/dev/null; }
timers_back() { ! grep -q "^--user stop" "$t/systemctl.log" 2>/dev/null || grep -q "^--user start" "$t/systemctl.log"; }

nas
deploy && rc=0 || rc=$?
check "deploy succeeds (rc $rc: $(tail -1 "$t/out"))" '[ "$rc" = 0 ]'
check "installs dist/ into Waveform_$version" 'cmp -s "$t/repo/dist/Jellyfin.Plugin.Waveform.dll" "$plugins/Waveform_$version/Jellyfin.Plugin.Waveform.dll" && cmp -s "$t/repo/dist/meta.json" "$plugins/Waveform_$version/meta.json"'
check "leaves only the two files there ($(ls -A "$plugins/Waveform_$version" 2>/dev/null | tr '\n' ' '))" '[ "$(ls -A "$plugins/Waveform_$version" | tr "\n" " ")" = "Jellyfin.Plugin.Waveform.dll meta.json " ]'
check "removes every older Waveform folder (left: $(waveform_folders))" '[ "$(waveform_folders)" = "Waveform_$version " ]'
check "removes them before the restart, so Jellyfin never loads two" 'grep -n -e "rm -rf" -e RESTART "$t/ssh.log" | tail -1 | grep -q RESTART && grep -q "rm -rf" "$t/ssh.log"'
check "keeps the waveforms, .nobackup and other plugins" data_kept
check "stops the sync timers, then starts them again" 'grep -q "^--user stop" "$t/systemctl.log" && grep -q "^--user start" "$t/systemctl.log"'
check "reports the installed version" 'grep -q "plugin: Active $version" "$t/out"'

nas
touch "$t/playing"
deploy && rc=0 || rc=$?
check "refuses while something plays, changing nothing (rc $rc, left: $(waveform_folders))" \
  '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && [ "$(waveform_folders)" = "Waveform_1.0.0.0 Waveform_1.1.0.0 " ] && ! [ -e "$t/ssh.log" ]'

nas
touch "$t/playing-later"
deploy && rc=0 || rc=$?
check "refuses when playback starts while it waits for the sync runs (rc $rc, left: $(waveform_folders))" \
  '[ "$rc" != 0 ] && grep -q "^REFUSED" "$t/out" && [ "$(waveform_folders)" = "Waveform_1.0.0.0 Waveform_1.1.0.0 " ] && ! restarted && timers_back'

nas
touch "$t/corrupt"
deploy && rc=0 || rc=$?
check "a damaged copy stops it before any old version is removed (rc $rc, left: $(waveform_folders))" \
  '[ "$rc" != 0 ] && olds_kept && ! restarted && timers_back'

nas
deploy --rmove && rc=0 || rc=$?
check "refuses an unknown argument, changing nothing (rc $rc)" \
  '[ "$rc" != 0 ] && [ "$(waveform_folders)" = "Waveform_1.0.0.0 Waveform_1.1.0.0 " ] && ! [ -e "$t/ssh.log" ] && ! [ -e "$t/systemctl.log" ]'

nas
deploy --remove && rc=0 || rc=$?
check "--remove removes every Waveform folder (rc $rc, left: $(waveform_folders))" '[ "$rc" = 0 ] && [ -z "$(waveform_folders)" ]'
check "--remove keeps the waveforms, .nobackup and other plugins" data_kept

check "ssh and curl went to the stand-in NAS only" '! [ -e "$t/refused.txt" ]'
echo
[ "$fails" = 0 ] && echo "OK" || { echo "FAILED: $fails check(s)"; echo "--- last deploy output:"; cat "$t/out"; exit 1; }
