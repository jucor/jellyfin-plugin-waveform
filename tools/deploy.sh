#!/usr/bin/env bash
# Install dist/ as a plugin on the NAS's Jellyfin and restart it, or remove it (--remove).
# Run on the optiplex from this directory, after `tools/mac.sh build` (or tools/local.sh build).
# Refuses while someone is playing on Jellyfin or a scheduled task runs; every refusal leaves the
# NAS untouched. Pauses the Plex<->Jellyfin sync timers around the restart, so a run that meets
# the server down does not send a Pushover. Installs into Waveform_<version of dist/meta.json>
# (each file copied beside, checked, then renamed into place) and deletes every other
# Waveform_* folder before the restart, so Jellyfin never loads two versions.
# The computed waveforms stay in the data folder (Jellyfin.Plugin.Waveform); --remove leaves
# them (delete by hand). tools/test_deploy.sh tests this script without touching the NAS.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
plugins=/volume2/docker/jellyfin/config/plugins
id=6460bde7334e47fab25df5c662e0333a
base=http://192.168.1.61:8096
timers="playlist-sync.timer watched-sync.timer collection-sync.timer music-sync.timer"
env_file=${WAVEFORM_ENV:-$HOME/claude-sessions/nas-sysadmin/.env}
key=$(grep -E '^JELLYFIN_API_KEY=' "$env_file" | cut -d= -f2- | tr -d '"')
api() { curl -fsS --max-time 20 -H "Authorization: MediaBrowser Token=\"$key\"" "$base$1"; }

remove=false
case "$*" in
  '') ;;
  --remove) remove=true ;;
  *) echo "usage: tools/deploy.sh [--remove]" >&2; exit 2 ;;
esac
folder=none
if ! $remove; then
  [ -f "$here/dist/Jellyfin.Plugin.Waveform.dll" ] || { echo "no dist/: run tools/mac.sh build" >&2; exit 1; }
  version=$(jq -r .version "$here/dist/meta.json")
  [[ $version =~ ^[0-9]+(\.[0-9]+){3}$ ]] || { echo "bad version in dist/meta.json: $version" >&2; exit 1; }
  folder=Waveform_$version
fi
dir=$plugins/$folder

idle() {
  playing=$(api /Sessions | jq '[.[] | select(.NowPlayingItem)] | length')
  [ "$playing" = 0 ] || { echo "REFUSED: $playing session(s) playing on Jellyfin" >&2; exit 1; }
  running=$(api /ScheduledTasks | jq -r '[.[] | select(.State == "Running") | .Name] | join(", ")')
  [ -z "$running" ] || { echo "REFUSED: tasks running: $running" >&2; exit 1; }
}
idle

systemctl --user stop $timers
trap 'systemctl --user start $timers' EXIT
# Stopping a timer does not stop a run already going: let it finish first.
for _ in $(seq 150); do
  busy=$(for t in $timers; do systemctl --user is-active "${t%.timer}.service" || true; done | grep -c -x -E 'active|activating' || true)
  [ "$busy" = 0 ] && break
  sleep 2
done
[ "$busy" = 0 ] || { echo "REFUSED: a sync run is still going after 5 min" >&2; exit 1; }
idle  # again: that wait can take minutes

if ! $remove; then
  ssh nas_optiplex "sudo -n -u plex mkdir -p '$dir'"
  for f in "$here"/dist/*; do
    # Beside, then renamed: a DLL the server has loaded is never rewritten in place.
    to=$dir/$(basename "$f")
    ssh nas_optiplex "sudo -n -u plex tee '$to.new' >/dev/null" < "$f"
    there=$(ssh nas_optiplex "md5sum '$to.new'" | cut -d' ' -f1)
    [ "$there" = "$(md5sum < "$f" | cut -d' ' -f1)" ] || { echo "copy of $f differs" >&2; exit 1; }
    ssh nas_optiplex "sudo -n -u plex mv -f '$to.new' '$to'"
  done
fi
# Every other version (all of them with --remove). Never the data folder: it has no "_".
olds=$(ssh nas_optiplex "cd '$plugins' && { ls -1d Waveform_* 2>/dev/null || true; }")
while IFS= read -r old; do
  [[ $old == Waveform_?* && $old != "$folder" ]] || continue
  ssh nas_optiplex "sudo -n -u plex rm -rf '$plugins/$old'" </dev/null
  echo "removed $plugins/$old"
done <<<"$olds"

ssh nas_optiplex 'cd /volume2/docker && docker compose -f jellyfin.yml restart jellyfin'
for _ in $(seq 90); do
  api /System/Info/Public 2>/dev/null | jq -e .Version >/dev/null 2>&1 && break
  sleep 2
done
api /System/Info/Public | jq -r '"up: Jellyfin \(.Version)"'

status=$(api /Plugins | jq -r --arg id "$id" '[.[] | select(.Id == $id) | "\(.Status) \(.Version)"] | if length == 0 then "absent" else join(", ") end')
echo "plugin: $status"
if $remove; then [ "$status" = absent ]; else [ "$status" = "Active $version" ]; fi
