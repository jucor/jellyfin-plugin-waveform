"""Live check, on the NAS, that Audio Normalization started for new tracks changes nothing in
Jellyfin's database but the levels (LUFS), keeps an edit made while it runs, and that the plugin's
runs, cancels and the task's completions show in the log. Every command it sends the NAS only
reads (`sudo -n -u plex` cat, stat, test, grep); the steps that change anything are printed by
`plan` for a person to do.

Copies of the database hold device tokens and API keys: they go to /tmp/wf-live/<name>, outside
the repository and readable by you alone (WAVEFORM_LIVE_DIR moves it); delete them when done.

Run on the optiplex from the repository root:
  uv run --no-project python tools/live_check.py plan
  uv run --no-project python tools/live_check.py snapshot before            # -> /tmp/wf-live/before
  uv run --no-project python tools/live_check.py backlog before
  uv run --no-project python tools/live_check.py diff before after --album "Name" [--album ...]
        [--album-id ID] [--allow COLUMN ...] [--expect TRACK:COLUMN=VALUE ...] [--require-levels]
  uv run --no-project python tools/live_check.py log --since "2026-12-06 18:00" [--require-cancel]
A name with a slash is taken as a path. WAVEFORM_NAS (default nas_optiplex) and
WAVEFORM_JELLYFIN_CONFIG (default /volume2/docker/jellyfin/config) say where the NAS's files are.
tools/test_live_check.py tests it without the NAS.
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
LIVE = os.environ.get("WAVEFORM_LIVE_DIR", "/tmp/wf-live")
AUDIO = "MediaBrowser.Controller.Entities.Audio.Audio"
ALBUM = "MediaBrowser.Controller.Entities.Audio.MusicAlbum"
# What Audio Normalization writes (AudioNormalizationTask: a.LUFS, t.LUFS); nothing else may change.
ALWAYS_ALLOWED = {"LUFS"}
# The other tables a save of an item rewrites (ItemPersistenceService.UpdateOrInsertItems), with
# the columns not compared: an image's row id is new at each save.
ITEM_TABLES = {
    "BaseItemProviders": set(),
    "BaseItemImageInfos": {"Id"},
    "BaseItemMetadataFields": set(),
    "AncestorIds": set(),
}

PLAN = """\
Live check of Audio Normalization for new tracks (Waveform 0.4.4.0 or later). Steps marked ACTION
change something and are yours to do; the others only read. Copies go to /tmp/wf-live (yours
alone: they hold tokens and API keys).

 1.         how long would a run be? Copy the database and count what has neither level nor gain:
              tools/live_check.py snapshot pre
              tools/live_check.py backlog pre
            A big backlog means a long run: better to clear it first with a run by hand.
 2.         pick a single-disc album of at least two long tracks without ReplayGain tags (a track
            alone is measured, then dropped by a Jellyfin bug: Audio Normalization saves only
            when it measured more than one item in a library), and a time with no scan or
            import due.
 3. ACTION: Dashboard > Libraries: the music library has "Enable LUFS scan" ticked.
 4. ACTION: Dashboard > Plugins > Waveform: tick "Measure the volume level of new music tracks",
            Save. Note the time:  date -u '+%Y-%m-%d %H:%M'
 5. ACTION: move the album folder into the music library; wait until its tracks show in Jellyfin.
 6.         take the first copy at once (the plugin waits a quiet minute before queueing):
              tools/live_check.py snapshot before
 7.         watch the log until it says "queued Audio Normalization":
              tools/live_check.py log --since "<time of step 4>"
 8. ACTION (the race): while Audio Normalization still runs, open one of the album's tracks and
            edit its title in the dashboard (Edit metadata), then Save. Note the old and new title.
 9.         the log must show the plugin's "Cancelled Audio Normalization", then "queued Audio
            Normalization" again, then "Audio Normalization Completed"; without a cancel the
            trial proves nothing (edit sooner, or pick longer tracks):
              tools/live_check.py log --since "<time of step 4>" --require-cancel
10.         take the second copy and compare:
              tools/live_check.py snapshot after
              tools/live_check.py diff before after --album "<album name>" \\
                  --allow Name --allow SortName --allow CleanName --allow DateLastSaved \\
                  --allow DateModified --allow DateLastRefreshed \\
                  --expect "<old title>:Name=<new title>" --require-levels
11. ACTION: if anything failed, untick the option of step 4 and Save.
12.         delete the copies:  rm -rf /tmp/wf-live
"""


def read_on_nas(verb: str, *args: str, ok: tuple[int, ...] = (0,)) -> bytes:
    """Runs one read-only command on the NAS, as the user that owns Jellyfin's files."""
    command = " ".join(["sudo -n -u plex", verb, *map(shlex.quote, args)])
    r = subprocess.run(["ssh", HOST, command], capture_output=True)
    if r.returncode not in ok:
        sys.exit(f"on {HOST}: {command}\n{r.stderr.decode(errors='replace')}")
    return r.stdout


def exists(path: str) -> bool:
    return subprocess.run(["ssh", HOST, f"sudo -n -u plex test -f {shlex.quote(path)}"], capture_output=True).returncode == 0


def place(name: str) -> str:
    """Where a copy named so lives: under the live folder, unless the name is a path."""
    return name if "/" in name else os.path.join(LIVE, name)


def snapshot(name: str) -> None:
    """Copies jellyfin.db and its write-ahead log; again if either changed during the copy."""
    dest = place(name)
    if os.path.exists(dest) and os.listdir(dest):
        sys.exit(f"{dest} is not empty: use another name")
    os.makedirs(os.path.dirname(dest) or ".", mode=0o700, exist_ok=True)
    if "/" not in name:
        os.chmod(LIVE, 0o700)
    os.makedirs(dest, mode=0o700, exist_ok=True)
    os.chmod(dest, 0o700)
    files = [DB, DB + "-wal", DB + "-shm"]
    for attempt in range(1, 6):
        present = [f for f in files if exists(f)]
        stamp = read_on_nas("stat", "-c", "%n %s %y", *present)
        for f in present:
            target = os.path.join(dest, os.path.basename(f))
            with open(os.open(target, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "wb") as out:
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


def table_rows(con: sqlite3.Connection, table: str, ids: list[str]) -> dict[str, set]:
    """Each item's rows in one of the other tables a save rewrites, as sets of (column, value)."""
    found: dict[str, set] = {i: set() for i in ids}
    if not con.execute("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = ?", (table,)).fetchone():
        print(f"(no table {table} in this copy)")
        return found
    con.row_factory = sqlite3.Row
    marks = ",".join("?" * len(ids))
    for r in con.execute(f"SELECT * FROM {table} WHERE upper(ItemId) IN ({marks})", ids):
        row = dict(r)
        item = row.pop("ItemId").upper()
        found[item].add(tuple(sorted((k, v) for k, v in row.items() if k not in ITEM_TABLES[table])))
    return found


def parse_expect(spec: str) -> tuple[str, str, str]:
    """TRACK:COLUMN=VALUE, the track by its id or its name in the first copy."""
    left, sep, value = spec.partition("=")
    track, colon, column = left.rpartition(":")
    if not sep or not colon or not track or not column:
        sys.exit(f"--expect {spec!r}: write TRACK:COLUMN=VALUE")
    return track, column, value


def diff(before_name: str, after_name: str, album_names: list[str], album_ids: list[str], allow: list[str],
         expect: list[str], require_levels: bool) -> int:
    allowed = ALWAYS_ALLOWED | set(allow)
    with sqlite3.connect(os.path.join(place(before_name), "jellyfin.db")) as b, \
            sqlite3.connect(os.path.join(place(after_name), "jellyfin.db")) as a:
        before, after = items(b, album_names, album_ids), items(a, album_names, album_ids)
        if not before:
            sys.exit("no such album in the first copy")
        ids = sorted(before.keys() | after.keys())
        vb, va = values(b, ids), values(a, ids)
        tb = {t: table_rows(b, t, ids) for t in ITEM_TABLES}
        ta = {t: table_rows(a, t, ids) for t in ITEM_TABLES}

    expected: dict[str, dict[str, str]] = {}
    problems = 0
    for spec in expect:
        track, column, value = parse_expect(spec)
        matches = [i for i in ids if i == track.upper() or (before.get(i) or {}).get("Name") == track]
        if len(matches) != 1:
            print(f"--expect {spec!r}: {len(matches)} tracks named {track!r} in the first copy")
            problems += 1
            continue
        expected.setdefault(matches[0], {})[column] = value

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
                ok = column in allowed or column in expected.get(i, {})
                print(f"    {column}: {old.get(column)!r} -> {new.get(column)!r}{'  (allowed)' if ok else ''}")
                problems += not ok
        for column, value in expected.get(i, {}).items():
            found = new.get(column)
            if str(found) != value:
                print(f"    expected {column} {value!r}, found {found!r}: the edit was undone")
                problems += 1
        lost, gained = sorted(vb[i] - va[i]), sorted(va[i] - vb[i])
        if lost:
            print(f"    lost item values: {', '.join(map(repr, lost))}")
        if gained:
            print(f"    new item values: {', '.join(map(repr, gained))}")
        problems += bool(lost or gained)
        for table in ITEM_TABLES:
            if tb[table][i] != ta[table][i]:
                print(f"    {table}: {sorted(tb[table][i])!r} -> {sorted(ta[table][i])!r}")
                problems += 1

    levelled = sum(1 for i in ids if after.get(i, {}).get("LUFS") is not None)
    # Audio Normalization skips what has a gain from its tags (AudioNormalizationTask: no gain, no LUFS).
    gained_only = sum(1 for i in ids if after.get(i, {}).get("LUFS") is None and after.get(i, {}).get("NormalizationGain") is not None)
    print(f"{levelled} of {len(ids)} items have a level; {gained_only} has a gain from its tags instead")
    if require_levels and levelled + gained_only < len(ids):
        print("    some items have neither level nor gain")
        problems += 1
    print("OK: nothing changed but what is allowed" if problems == 0 else f"FAILED: {problems} unexpected change(s)")
    return 0 if problems == 0 else 1


def backlog(name: str) -> None:
    """What a run of Audio Normalization would measure: tracks and albums with neither level nor
    gain, in every library (whether a library is measured is in its options, not in the database)."""
    with sqlite3.connect(os.path.join(place(name), "jellyfin.db")) as con:
        counts = dict(con.execute(
            "SELECT Type, count(*) FROM BaseItems WHERE Type IN (?, ?) AND LUFS IS NULL AND NormalizationGain IS NULL GROUP BY Type",
            (AUDIO, ALBUM)).fetchall())
    print(f"with neither level nor gain: {counts.get(AUDIO, 0)} tracks, {counts.get(ALBUM, 0)} albums")


LOG_LINES = re.compile(
    r"Jellyfin\.Plugin\.Waveform|Audio Normalization (Completed|Cancelled|Failed) after|Calculating LUFS for album|Failed to find LUFS value")


def log(since: str, require_cancel: bool) -> int:
    """The plugin's lines and Audio Normalization's runs since a time (UTC, as Jellyfin logs)."""
    out = read_on_nas("grep", "-h", "-E", LOG_LINES.pattern, "-r", LOGS, ok=(0, 1)).decode(errors="replace")
    lines = sorted(line for line in out.splitlines() if line[1:17] >= since[:16])
    print("\n".join(lines))
    kinds = ["queued" if "queued Audio Normalization" in line
             else "cancelled" if "Cancelled Audio Normalization" in line
             else "completed" if "Audio Normalization Completed after" in line
             else "" for line in lines]
    print(f"\nqueued: {kinds.count('queued')}, cancelled: {kinds.count('cancelled')}, completed: {kinds.count('completed')}")
    if not require_cancel:
        return 0
    # A cancel, then a queue after it, then a completed run after that.
    if "cancelled" not in kinds:
        print("FAILED: no cancel: the edit did not race Audio Normalization, so this proves nothing")
        return 1
    after_cancel = kinds[kinds.index("cancelled") + 1:]
    if "queued" not in after_cancel:
        print("FAILED: cancelled, then not queued again")
        return 1
    if "completed" not in after_cancel[after_cancel.index("queued") + 1:]:
        print("FAILED: queued again after the cancel, but no completed run yet")
        return 1
    print("OK: cancelled, queued again, completed")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="command", required=True)
    sub.add_parser("plan")
    s = sub.add_parser("snapshot")
    s.add_argument("name")
    bl = sub.add_parser("backlog")
    bl.add_argument("name")
    d = sub.add_parser("diff")
    d.add_argument("before")
    d.add_argument("after")
    d.add_argument("--album", action="append", default=[], help="album name (repeatable)")
    d.add_argument("--album-id", action="append", default=[], help="album id (repeatable)")
    d.add_argument("--allow", action="append", default=[], help="a column that may change besides LUFS")
    d.add_argument("--expect", action="append", default=[], help="TRACK:COLUMN=VALUE the second copy must hold")
    d.add_argument("--require-levels", action="store_true", help="fail if an item has neither level nor gain in the second copy")
    lg = sub.add_parser("log")
    lg.add_argument("--since", required=True, help="UTC, 'YYYY-MM-DD HH:MM'")
    lg.add_argument("--require-cancel", action="store_true", help="fail unless a cancel, a new queue, then a completed run show")
    args = ap.parse_args()
    if args.command == "plan":
        print(PLAN)
    elif args.command == "snapshot":
        snapshot(args.name)
    elif args.command == "backlog":
        backlog(args.name)
    elif args.command == "diff":
        if not args.album and not args.album_id:
            ap.error("diff needs --album or --album-id")
        return diff(args.before, args.after, args.album, args.album_id, args.allow, args.expect, args.require_levels)
    elif args.command == "log":
        return log(args.since, args.require_cancel)
    return 0


if __name__ == "__main__":
    sys.exit(main())
