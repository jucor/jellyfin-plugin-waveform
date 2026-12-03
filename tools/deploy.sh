#!/usr/bin/env bash
# Install dist/ as a plugin on the NAS's Jellyfin and restart it, or remove it (--remove).
# Run on the optiplex from this directory, after `tools/mac.sh build`. Refuses while someone is
# playing on Jellyfin or a scheduled task runs. Pauses the Plex<->Jellyfin sync timers around
# the restart, so a run that meets the server down does not send a Pushover.
# The computed waveforms stay in the data folder; --remove leaves them (delete by hand).
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
dir='/volume2/docker/jellyfin/config/plugins/Waveform_1.0.0.0'
id=6460bde7334e47fab25df5c662e0333a
base=http://192.168.1.61:8096
timers="playlist-sync.timer watched-sync.timer collection-sync.timer music-sync.timer"
env_file=${WAVEFORM_ENV:-$HOME/claude-sessions/nas-sysadmin/.env}
key=$(grep -E '^JELLYFIN_API_KEY=' "$env_file" | cut -d= -f2- | tr -d '"')
api() { curl -fsS --max-time 20 -H "Authorization: MediaBrowser Token=\"$key\"" "$base$1"; }

remove=false
[ "${1:-}" = --remove ] && remove=true

playing=$(api /Sessions | jq '[.[] | select(.NowPlayingItem)] | length')
[ "$playing" = 0 ] || { echo "REFUSED: $playing session(s) playing on Jellyfin" >&2; exit 1; }
running=$(api /ScheduledTasks | jq -r '[.[] | select(.State == "Running") | .Name] | join(", ")')
[ -z "$running" ] || { echo "REFUSED: tasks running: $running" >&2; exit 1; }

if $remove; then
  ssh nas_optiplex "sudo -n -u plex rm -rf '$dir'"
else
  [ -f "$here/dist/Jellyfin.Plugin.Waveform.dll" ] || { echo "no dist/: run tools/mac.sh build" >&2; exit 1; }
  ssh nas_optiplex "sudo -n -u plex mkdir -p '$dir'"
  for f in "$here"/dist/*; do
    ssh nas_optiplex "sudo -n -u plex tee '$dir/$(basename "$f")' >/dev/null" < "$f"
    there=$(ssh nas_optiplex "md5sum '$dir/$(basename "$f")'" | cut -d' ' -f1)
    [ "$there" = "$(md5sum < "$f" | cut -d' ' -f1)" ] || { echo "copy of $f differs" >&2; exit 1; }
  done
fi

systemctl --user stop $timers
trap 'systemctl --user start $timers' EXIT
# Stopping a timer does not stop a run already going: let it finish first.
for _ in $(seq 150); do
  busy=$(for t in $timers; do systemctl --user is-active "${t%.timer}.service" || true; done | grep -c -x -E 'active|activating' || true)
  [ "$busy" = 0 ] && break
  sleep 2
done
[ "$busy" = 0 ] || { echo "REFUSED: a sync run is still going after 5 min" >&2; exit 1; }
ssh nas_optiplex 'cd /volume2/docker && docker compose -f jellyfin.yml restart jellyfin'
for _ in $(seq 90); do
  api /System/Info/Public 2>/dev/null | jq -e .Version >/dev/null 2>&1 && break
  sleep 2
done
api /System/Info/Public | jq -r '"up: Jellyfin \(.Version)"'

status=$(api /Plugins | jq -r --arg id "$id" '[.[] | select(.Id == $id) | .Status][0] // "absent"')
echo "plugin: $status"
if $remove; then [ "$status" = absent ]; else [ "$status" = Active ]; fi
