"""Live check, on the NAS, that Audio Normalization started for new tracks changes nothing in
Jellyfin's database but the levels (LUFS), and that the plugin's runs, cancels and the task's
completions show in the log. Every command it sends the NAS only reads (`sudo -n -u plex` cat,
stat, test, grep); the steps that change anything are printed by `plan` for a person to do.

Run on the optiplex from the repository root:
  uv run --no-project python tools/live_check.py plan
  uv run --no-project python tools/live_check.py snapshot .live/before
  uv run --no-project python tools/live_check.py snapshot .live/after
  uv run --no-project python tools/live_check.py diff .live/before .live/after --album "Name" [--album ...]
        [--album-id ID] [--allow COLUMN ...] [--require-levels]
  uv run --no-project python tools/live_check.py log --since "2026-12-06 18:00"
WAVEFORM_NAS (default nas_optiplex) and WAVEFORM_JELLYFIN_CONFIG (default
/volume2/docker/jellyfin/config) say where. tools/test_live_check.py tests it without the NAS.
"""

from __future__ import annotations

import argparse
import os
import re
import shlex
import sqlite3
import subprocess
import sys
import time

HOST = os.environ.get("WAVEFORM_NAS", "nas_optiplex")
CONFIG = os.environ.get("WAVEFORM_JELLYFIN_CONFIG", "/volume2/docker/jellyfin/config")
DB = f"{CONFIG}/data/jellyfin.db"  # the official image's data folder (/config/data)
LOGS = f"{CONFIG}/log"
AUDIO = "MediaBrowser.Controller.Entities.Audio.Audio"
ALBUM = "MediaBrowser.Controller.Entities.Audio.MusicAlbum"
# What Audio Normalization writes (AudioNormalizationTask: a.LUFS, t.LUFS); nothing else may change.
ALWAYS_ALLOWED = {"LUFS"}

PLAN = """\
Live check of Audio Normalization for new tracks (Waveform 1.4.3.0 or later). Steps marked ACTION
change something and are yours to do; the others only read.

 1. ACTION: in Dashboard > Libraries, check that the music library has "Enable LUFS scan" ticked.
 2. ACTION: on Dashboard > Plugins > Waveform, tick "Measure the volume level of new music
    tracks" and Save.
 3.         note the time:  date -u '+%Y-%m-%d %H:%M'
 4. ACTION: move a test album folder with at least two tracks into the music library (one track
    alone is measured, then dropped by a Jellyfin bug: AudioNormalizationTask saves only when it
    measured more than one item in a library). Wait until its tracks show in Jellyfin.
 5.         within the minute the plugin waits, take the first copy:
              tools/live_check.py snapshot .live/before
            (if the log already says "queued Audio Normalization", the copy may hold some
            levels already; that is fine: only LUFS may differ.)
 6. ACTION (the race): right away, fix a tag in one of its track files (or write its lyrics into
    it), so that Jellyfin saves that track while Audio Normalization may run. Note which column
    you changed (Name for a title, Album, Artists, ...).
 7.         wait for "Audio Normalization Completed" after the cancel, if any:
              tools/live_check.py log --since "<time of step 3>"
 8.         take the second copy, then compare:
              tools/live_check.py snapshot .live/after
              tools/live_check.py diff .live/before .live/after --album "<album name>" \\
                  --allow <the column of step 6> --allow DateModified --allow DateLastSaved \\
                  --allow DateLastRefreshed --allow Size --require-levels
            then check by eye that the fix of step 6 is in the "after" values it prints.
            Without step 6, drop the --allow options: only LUFS may change.
 9. ACTION: if anything failed, untick the option of step 2 and Save.
"""


def read_on_nas(verb: str, *args: str, ok: tuple[int, ...] = (0,)) -> bytes:
    """Runs one read-only command on the NAS, as the user that owns Jellyfin's files."""
    command = " ".join(["sudo -n -u plex", verb, *map(shlex.quote, args)])
    r = subprocess.run(["ssh", HOST, command], capture_output=True)
    if r.returncode not in ok:
        sys.exit(f"on {HOST}: {command}\n{r.stderr.decode(errors='replace')}")
    return r.stdout


def snapshot(dest: str) -> None:
    """Copies jellyfin.db and its write-ahead log; again if either changed during the copy."""
    if os.path.exists(dest) and os.listdir(dest):
        sys.exit(f"{dest} is not empty: use a new folder")
    os.makedirs(dest, exist_ok=True)
    files = [DB, DB + "-wal", DB + "-shm"]
    for attempt in range(1, 6):
        present = [f for f in files if exists(f)]
        stamp = read_on_nas("stat", "-c", "%n %s %y", *present)
        for f in present:
            with open(os.path.join(dest, os.path.basename(f)), "wb") as out:
                out.write(read_on_nas("cat", f))
        if read_on_nas("stat", "-c", "%n %s %y", *present) == stamp:
            break
        print(f"the database changed during copy {attempt}; copying again", file=sys.stderr)
        time.sleep(2)
    else:
        sys.exit("the database kept changing while copied: try again when Jellyfin is quieter")
    with sqlite3.connect(os.path.join(dest, "jellyfin.db")) as con:
        check = con.execute("PRAGMA quick_check").fetchone()[0]
    if check != "ok":
        sys.exit(f"the copy is damaged ({check}): take it again")
    print(f"copied {', '.join(os.path.basename(f) for f in present)} to {dest}")


def exists(path: str) -> bool:
    return subprocess.run(["ssh", HOST, f"sudo -n -u plex test -f {shlex.quote(path)}"], capture_output=True).returncode == 0


def items(con: sqlite3.Connection, album_names: list[str], album_ids: list[str]) -> dict[str, dict]:
    """The albums named and their tracks, by upper-case id, each row as a dict of its columns."""
    con.row_factory = sqlite3.Row
    ids = [i.upper() for i in album_ids]
    for name in album_names:
        found = [r["Id"].upper() for r in con.execute("SELECT Id FROM BaseItems WHERE Type = ? AND Name = ?", (ALBUM, name))]
        if len(found) != 1:
            sys.exit(f"{len(found)} albums named {name!r}: use --album-id")
        ids += found
    rows = {}
    for album in ids:
        for r in con.execute("SELECT * FROM BaseItems WHERE (upper(Id) = ? AND Type = ?) OR (upper(ParentId) = ? AND Type = ?)",
                             (album, ALBUM, album, AUDIO)):
            rows[r["Id"].upper()] = dict(r)
    return rows


def values(con: sqlite3.Connection, ids: list[str]) -> dict[str, set]:
    """Each item's artists, genres and other values (ItemValuesMap joined to ItemValues)."""
    found: dict[str, set] = {i: set() for i in ids}
    marks = ",".join("?" * len(ids))
    for item, kind, value in con.execute(
            f"SELECT upper(m.ItemId), v.Type, v.Value FROM ItemValuesMap m JOIN ItemValues v ON v.ItemValueId = m.ItemValueId "
            f"WHERE upper(m.ItemId) IN ({marks})", ids):
        found[item].add((kind, value))
    return found


def diff(before_dir: str, after_dir: str, album_names: list[str], album_ids: list[str], allow: list[str], require_levels: bool) -> int:
    allowed = ALWAYS_ALLOWED | set(allow)
    with sqlite3.connect(os.path.join(before_dir, "jellyfin.db")) as b, sqlite3.connect(os.path.join(after_dir, "jellyfin.db")) as a:
        before, after = items(b, album_names, album_ids), items(a, album_names, album_ids)
        if not before:
            sys.exit("no such album in the first copy")
        ids = sorted(before.keys() | after.keys())
        vb, va = values(b, ids), values(a, ids)
    problems = 0
    for i in ids:
        old, new = before.get(i), after.get(i)
        label = (new or old)["Name"]
        if old is None or new is None:
            print(f"{label} [{i}]: only in the {'second' if old is None else 'first'} copy")
            problems += 1
            continue
        print(f"{label} [{i}]: LUFS {old['LUFS']} -> {new['LUFS']}")
        for column in sorted(old.keys() | new.keys()):
            if old.get(column) != new.get(column):
                mark = "  (allowed)" if column in allowed else ""
                print(f"    {column}: {old.get(column)!r} -> {new.get(column)!r}{mark}")
                problems += column not in allowed
        lost, gained = sorted(vb[i] - va[i]), sorted(va[i] - vb[i])
        if lost:
            print(f"    lost item values: {', '.join(map(repr, lost))}")
        if gained:
            print(f"    new item values: {', '.join(map(repr, gained))}")
        problems += bool(lost or gained)
    levelled = sum(1 for i in ids if after.get(i, {}).get("LUFS") is not None)
    print(f"{levelled} of {len(ids)} items have a level in the second copy")
    if require_levels and levelled < len(ids):
        problems += 1
    print("OK: nothing changed but what is allowed" if problems == 0 else f"FAILED: {problems} unexpected change(s)")
    return 0 if problems == 0 else 1


LOG_LINES = re.compile(
    r"Jellyfin\.Plugin\.Waveform|Audio Normalization (Completed|Cancelled|Failed) after|Calculating LUFS for album|Failed to find LUFS value")


def log(since: str) -> None:
    """The plugin's lines and Audio Normalization's runs since a time (UTC, as Jellyfin logs)."""
    out = read_on_nas("grep", "-h", "-E", LOG_LINES.pattern, "-r", LOGS, ok=(0, 1)).decode(errors="replace")
    lines = sorted(line for line in out.splitlines() if line[1:17] >= since[:16])
    print("\n".join(lines))
    queued = sum("queued Audio Normalization" in line for line in lines)
    cancelled = sum("Cancelled Audio Normalization" in line for line in lines)
    completed = sum("Audio Normalization Completed after" in line for line in lines)
    print(f"\nqueued: {queued}, cancelled: {cancelled}, completed: {completed}")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="command", required=True)
    sub.add_parser("plan")
    s = sub.add_parser("snapshot")
    s.add_argument("dest")
    d = sub.add_parser("diff")
    d.add_argument("before")
    d.add_argument("after")
    d.add_argument("--album", action="append", default=[], help="album name (repeatable)")
    d.add_argument("--album-id", action="append", default=[], help="album id (repeatable)")
    d.add_argument("--allow", action="append", default=[], help="a column that may change besides LUFS")
    d.add_argument("--require-levels", action="store_true", help="fail if an item has no level in the second copy")
    lg = sub.add_parser("log")
    lg.add_argument("--since", required=True, help="UTC, 'YYYY-MM-DD HH:MM'")
    args = ap.parse_args()
    if args.command == "plan":
        print(PLAN)
    elif args.command == "snapshot":
        snapshot(args.dest)
    elif args.command == "diff":
        if not args.album and not args.album_id:
            ap.error("diff needs --album or --album-id")
        return diff(args.before, args.after, args.album, args.album_id, args.allow, args.require_levels)
    elif args.command == "log":
        log(args.since)
    return 0


if __name__ == "__main__":
    sys.exit(main())
