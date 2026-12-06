"""Test of tools/live_check.py that never reaches the NAS: ssh is a stand-in first on PATH, which
serves a temp dir as the NAS's /volume2 and refuses any command that is not a read.

Run from the repository root: uv run --no-project python tools/test_live_check.py
"""

from __future__ import annotations

import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import textwrap
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
TOOL = os.path.join(HERE, "live_check.py")
AUDIO = "MediaBrowser.Controller.Entities.Audio.Audio"
ALBUM = "MediaBrowser.Controller.Entities.Audio.MusicAlbum"
# Ids as Entity Framework stores them in SQLite: upper-case text. None matches a real item.
ALBUM_ID = "0A0A0A0A-1111-4222-8333-444455556666"
TRACK_1 = "1B1B1B1B-1111-4222-8333-444455556666"
TRACK_2 = "2C2C2C2C-1111-4222-8333-444455556666"
OTHER = "3D3D3D3D-1111-4222-8333-444455556666"
ARTIST_VALUE = "4E4E4E4E-1111-4222-8333-444455556666"
LIBRARY = "6A6A6A6A-1111-4222-8333-444455556666"
GENRE_VALUE = "5F5F5F5F-1111-4222-8333-444455556666"


def make_db(path: str, lufs: tuple[float | None, float | None, float | None] = (None, None, None),
            track_name: str = "Premier", artists: tuple[str, ...] = ("Quatuor Test", "Jazz"),
            gain: float | None = None, musicbrainz: str = "9f0e5a7c-0000-4000-8000-00000000abcd",
            cover: str = "/media/music/Quatuor Test/Album d'essai/folder.jpg", cover_id: str = "7B7B7B7B-1111-4222-8333-444455556666",
            locked: bool = True, ancestor: bool = True,
            data: str = '{"HasLyrics":false,"DateLastSaved":"2026-12-06T22:55:59.3003166Z","Size":7340032}') -> None:
    """A jellyfin.db with the tables a save of an item rewrites: an album, its two tracks (the
    second may carry a gain from its tags), and another track elsewhere."""
    con = sqlite3.connect(path)
    con.executescript("""
        CREATE TABLE BaseItems (Id TEXT PRIMARY KEY, Type TEXT, Name TEXT, ParentId TEXT, Album TEXT,
                                Artists TEXT, LUFS REAL, NormalizationGain REAL, DateModified TEXT, Data TEXT);
        CREATE TABLE ItemValues (ItemValueId TEXT PRIMARY KEY, Type INTEGER, Value TEXT, CleanValue TEXT);
        CREATE TABLE ItemValuesMap (ItemValueId TEXT, ItemId TEXT);
        CREATE TABLE BaseItemProviders (ItemId TEXT, ProviderId TEXT, ProviderValue TEXT);
        CREATE TABLE BaseItemImageInfos (Id TEXT, Blurhash BLOB, DateModified TEXT, Height INTEGER, ImageType INTEGER,
                                         ItemId TEXT, Path TEXT, Width INTEGER);
        CREATE TABLE BaseItemMetadataFields (Id INTEGER, ItemId TEXT);
        CREATE TABLE AncestorIds (ItemId TEXT, ParentItemId TEXT);
    """)
    rows = [
        (ALBUM_ID, ALBUM, "Album d'essai", None, None, "Quatuor Test", lufs[0], None, "2026-12-01 10:00:00", None),
        (TRACK_1, AUDIO, track_name, ALBUM_ID, "Album d'essai", "Quatuor Test", lufs[1], None, "2026-12-01 10:00:00", data),
        (TRACK_2, AUDIO, "Second", ALBUM_ID, "Album d'essai", "Quatuor Test", lufs[2], gain, "2026-12-01 10:00:00", "not json"),
        (OTHER, AUDIO, "Elsewhere", OTHER, "Other", "Someone", None, None, "2026-12-01 10:00:00", None),
    ]
    con.executemany("INSERT INTO BaseItems VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)", rows)
    con.execute("INSERT INTO BaseItemProviders VALUES (?, 'MusicBrainzTrack', ?)", (TRACK_1, musicbrainz))
    con.execute("INSERT INTO BaseItemImageInfos VALUES (?, X'0102', '2026-12-01 10:00:00', 500, 0, ?, ?, 500)", (cover_id, ALBUM_ID, cover))
    if locked:
        con.execute("INSERT INTO BaseItemMetadataFields VALUES (1, ?)", (TRACK_1,))
    if ancestor:
        con.execute("INSERT INTO AncestorIds VALUES (?, ?)", (TRACK_1, LIBRARY))
    values = {"Quatuor Test": (ARTIST_VALUE, 0), "Jazz": (GENRE_VALUE, 2)}
    con.executemany("INSERT INTO ItemValues VALUES (?, ?, ?, ?)",
                    [(vid, kind, value, value.lower()) for value, (vid, kind) in values.items()])
    con.executemany("INSERT INTO ItemValuesMap VALUES (?, ?)",
                    [(values[a][0], item) for item in (TRACK_1, TRACK_2) for a in artists])
    con.commit()
    con.close()


class LiveCheckTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        t = self.tmp.name
        self.nas = os.path.join(t, "nas")
        self.config = os.path.join(self.nas, "volume2/docker/jellyfin/config")
        os.makedirs(os.path.join(self.config, "data"))
        os.makedirs(os.path.join(self.config, "log"))
        os.makedirs(os.path.join(t, "bin"))
        self.ssh_log = os.path.join(t, "ssh.log")
        self.refused = os.path.join(t, "refused.txt")
        # Only nas_optiplex; reads, and the online backup's temp file in the NAS's /tmp/wf-snap
        # only; run here on stand-in folders, without the sudo, the NAS's python3 being this one.
        with open(os.path.join(t, "bin", "ssh"), "w") as f:
            f.write(textwrap.dedent(f"""\
                #!/usr/bin/env bash
                echo "$*" >> "{self.ssh_log}"
                [ "$1" = nas_optiplex ] || {{ echo "host $1" >> "{self.refused}"; exit 99; }}
                cmd=${{2//\\/volume2\\//{self.nas}/volume2/}}
                cmd=${{cmd//\\/tmp\\/wf-snap/{self.nas}/tmp/wf-snap}}
                cmd=${{cmd#sudo -n -u plex }}
                snap="{self.nas}/tmp/wf-snap"
                case $cmd in
                  "mkdir -p $snap && chmod 1777 $snap") exec bash -c "$cmd" ;;
                  "rm -f $snap/"*) [[ $cmd != *..* && $cmd != *' '*' '*' '* ]] && exec bash -c "$cmd" ;;
                  "python3 - "*" $snap/"*) exec bash -c "{sys.executable} ${{cmd#python3 }}" ;;
                  *'>'*|*' rm '*|*' mv '*|*' cp '*|*'tee '*) echo "$2" >> "{self.refused}"; exit 99 ;;
                  cat\\ *|stat\\ *|test\\ *|grep\\ *) exec bash -c "$cmd" ;;
                  *) echo "$2" >> "{self.refused}"; exit 99 ;;
                esac
                """))
        os.chmod(os.path.join(t, "bin", "ssh"), 0o755)
        self.live = os.path.join(t, "wf-live")  # stands for /tmp/wf-live
        self.env = {**os.environ, "PATH": os.path.join(t, "bin") + os.pathsep + os.environ["PATH"], "WAVEFORM_LIVE_DIR": self.live}

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def run_tool(self, *args: str) -> subprocess.CompletedProcess:
        return subprocess.run([sys.executable, "-I", TOOL, *args], capture_output=True, text=True,
                              env=self.env, cwd=self.tmp.name)

    def no_writes_on_the_nas(self) -> None:
        self.assertFalse(os.path.exists(self.refused), "refused: " + (open(self.refused).read() if os.path.exists(self.refused) else ""))

    def snapshots(self, before: dict, after: dict) -> tuple[str, str]:
        """Two copies, named as the plan names them, in the stand-in /tmp/wf-live."""
        for name, kwargs in (("before", before), ("after", after)):
            d = os.path.join(self.live, name)
            os.makedirs(d)
            make_db(os.path.join(d, "jellyfin.db"), **kwargs)
        return "before", "after"

    def write_log(self, *lines: str) -> None:
        with open(os.path.join(self.config, "log", "log_20261206.log"), "w") as f:
            f.write("\n".join(lines) + "\n")

    def test_snapshot_copies_the_database_reading_only(self) -> None:
        make_db(os.path.join(self.config, "data", "jellyfin.db"), lufs=(-9.5, -10.25, -11.0))
        r = self.run_tool("snapshot", "before")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        # Outside the repository, for the user alone: the database holds tokens and API keys.
        copy = os.path.join(self.live, "before", "jellyfin.db")
        self.assertTrue(os.path.exists(copy), "no copy of the database in the live folder")
        self.assertEqual(os.stat(self.live).st_mode & 0o777, 0o700)
        self.assertEqual(os.stat(os.path.join(self.live, "before")).st_mode & 0o777, 0o700)
        con = sqlite3.connect(copy)
        self.assertEqual(con.execute("SELECT LUFS FROM BaseItems WHERE Id = ?", (TRACK_1,)).fetchone(), (-10.25,))
        con.close()
        self.no_writes_on_the_nas()
        # One consistent copy by SQLite's online backup on the NAS, not the files copied while
        # Jellyfin writes; its temp file is gone afterwards.
        with open(self.ssh_log) as f:
            sent = f.read()
        self.assertIn("sudo -n -u plex python3 - ", sent)
        self.assertNotIn("jellyfin.db-wal", sent)
        self.assertEqual(os.listdir(os.path.join(self.nas, "tmp", "wf-snap")), [])

    def test_a_snapshot_has_what_is_still_in_the_write_ahead_log(self) -> None:
        nas_db = os.path.join(self.config, "data", "jellyfin.db")
        make_db(nas_db)
        writer = sqlite3.connect(nas_db)
        writer.execute("PRAGMA journal_mode=WAL")
        writer.execute("PRAGMA wal_autocheckpoint=0")
        writer.execute("UPDATE BaseItems SET LUFS = -7.75 WHERE Id = ?", (TRACK_2,))
        writer.commit()  # in the WAL only, Jellyfin still running
        try:
            r = self.run_tool("snapshot", "during")
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            con = sqlite3.connect(os.path.join(self.live, "during", "jellyfin.db"))
            self.assertEqual(con.execute("SELECT LUFS FROM BaseItems WHERE Id = ?", (TRACK_2,)).fetchone(), (-7.75,))
            con.close()
        finally:
            writer.close()

    def test_only_levels_changed_passes(self) -> None:
        before, after = self.snapshots({}, {"lufs": (-8.5, -9.25, -10.75)})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai", "--require-levels")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("-9.25", r.stdout)
        self.assertIn("3 of 3 items have a level", r.stdout)

    def test_an_edit_undone_fails(self) -> None:
        # The plan's order: the first copy before the edit; Audio Normalization then writes back
        # its older copy, so the second copy reads as the first, with levels.
        before, after = self.snapshots({"track_name": "Premier"}, {"track_name": "Premier", "lufs": (-8.5, -9.25, -10.75)})
        r = self.run_tool("diff", before, after, "--album-id", ALBUM_ID.lower(), "--allow", "Name",
                          "--expect", "Premier:Name=Premier (corrigé)", "--require-levels")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("expected Name 'Premier (corrigé)', found 'Premier'", r.stdout)

    def test_an_edit_kept_passes(self) -> None:
        before, after = self.snapshots({"track_name": "Premier"}, {"track_name": "Premier (corrigé)", "lufs": (-8.5, -9.25, -10.75)})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai",
                          "--expect", "Premier:Name=Premier (corrigé)", "--require-levels")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_changes_in_the_other_tables_a_save_rewrites_fail(self) -> None:
        for table, change in (("BaseItemProviders", {"musicbrainz": "00000000-0000-4000-8000-000000000000"}),
                              ("BaseItemImageInfos", {"cover": "/config/metadata/elsewhere.jpg"}),
                              ("BaseItemMetadataFields", {"locked": False}),
                              ("AncestorIds", {"ancestor": False})):
            with self.subTest(table=table):
                for d in ("before", "after"):
                    shutil.rmtree(os.path.join(self.live, d), ignore_errors=True)
                before, after = self.snapshots({}, change)
                r = self.run_tool("diff", before, after, "--album", "Album d'essai")
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(table, r.stdout)

    def test_a_save_seen_only_in_the_data_blob_can_be_allowed(self) -> None:
        # BaseItems.Data is JSON that repeats DateLastSaved: each save changes it.
        saved = '{"HasLyrics":false,"DateLastSaved":"2026-12-06T22:57:19.6193188Z","Size":7340032}'
        before, after = self.snapshots({}, {"data": saved})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai", "--allow", "DateLastSaved")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("Data.DateLastSaved", r.stdout)

    def test_any_other_change_in_the_data_blob_fails(self) -> None:
        lost = '{"HasLyrics":true,"DateLastSaved":"2026-12-06T22:57:19.6193188Z","Size":7340032}'
        before, after = self.snapshots({}, {"data": lost})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai", "--allow", "DateLastSaved")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("Data.HasLyrics: False -> True", r.stdout)

    def test_an_image_saved_again_under_a_new_id_is_no_change(self) -> None:
        before, after = self.snapshots({}, {"cover_id": "8C8C8C8C-1111-4222-8333-444455556666"})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_track_with_a_gain_from_its_tags_needs_no_level(self) -> None:
        # Audio Normalization skips it by design (AudioNormalizationTask: no gain and no LUFS).
        before, after = self.snapshots({"gain": -2.5}, {"gain": -2.5, "lufs": (-8.5, -9.25, None)})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai", "--require-levels")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("2 of 3 items have a level; 1 has a gain from its tags instead", r.stdout)

    def test_an_expected_change_can_be_allowed(self) -> None:
        before, after = self.snapshots({"track_name": "Premier"}, {"track_name": "Premier (corrigé)"})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai", "--allow", "Name")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_lost_artist_or_genre_fails(self) -> None:
        before, after = self.snapshots({}, {"artists": ("Quatuor Test",)})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("lost item values: (2, 'Jazz')", r.stdout)

    def test_missing_levels_fail_when_required(self) -> None:
        before, after = self.snapshots({}, {"lufs": (-8.5, None, -10.75)})
        r = self.run_tool("diff", before, after, "--album", "Album d'essai", "--require-levels")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("2 of 3 items have a level; 0 has a gain from its tags instead", r.stdout)

    def test_backlog_counts_what_a_run_would_measure(self) -> None:
        before, _ = self.snapshots({"gain": -2.5}, {})
        r = self.run_tool("backlog", before)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("with neither level nor gain: 2 tracks, 1 albums", r.stdout)

    QUEUED = "[2026-12-06 {}.000 +00:00] [INF] [9] Jellyfin.Plugin.Waveform.NewTrackWatcher: {} music tracks added, then the library quiet for 60 s: queued Audio Normalization"
    CANCEL = "[2026-12-06 {}.000 +00:00] [INF] [9] Jellyfin.Plugin.Waveform.NewTrackWatcher: Cancelled Audio Normalization (cancel 1 since it last completed, the first at 2026-12-06 {}Z): Premier was saved while it ran"
    TASK = "[2026-12-06 {}.000 +00:00] [INF] [9] Emby.Server.Implementations.ScheduledTasks.TaskManager: Audio Normalization {} after 0 minute(s) and 30 seconds"

    def test_log_lists_the_plugins_and_the_tasks_lines_since_a_time(self) -> None:
        self.write_log(
            self.QUEUED.format("05:59:00", 2),
            "[2026-12-06 18:01:00.000 +00:00] [INF] [9] Emby.Server.Implementations.Library.LibraryManager: Something else",
            self.QUEUED.format("18:02:00", 25),
            self.CANCEL.format("18:02:30", "18:02:30"),
            self.TASK.format("18:02:31", "Cancelled"),
            "[2026-12-06 18:04:00.000 +00:00] [INF] [9] Jellyfin.Plugin.Waveform.NewTrackWatcher: Audio Normalization was cancelled while it ran, then the library quiet for 60 s: queued Audio Normalization again",
            self.TASK.format("18:05:00", "Completed"))
        r = self.run_tool("log", "--since", "2026-12-06 18:00", "--require-cancel")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("05:59", r.stdout)
        self.assertNotIn("Something else", r.stdout)
        self.assertIn("queued: 2, cancelled: 1, completed: 1", r.stdout)
        self.no_writes_on_the_nas()

    def test_the_log_files_quoted_names_count_too(self) -> None:
        # Jellyfin's log file quotes the names its console (docker logs) prints bare: real lines
        # of the 0.4.4.0 trial.
        self.write_log(
            '[2026-12-06 22:57:04.212 +00:00] [INF] [41] Jellyfin.Plugin.Waveform.NewTrackWatcher: 25 music tracks added, then the library quiet for 60 s: queued "Audio Normalization"',
            '[2026-12-06 22:57:19.665 +00:00] [INF] [62] Jellyfin.Plugin.Waveform.NewTrackWatcher: Cancelled "Audio Normalization" (cancel 1 since it last completed, the first at 2026-12-06 22:57:19Z): "Hall of the Mountain King (edited)" was saved while it ran, and could have been written back as it was before. It runs again once the library is quiet',
            '[2026-12-06 22:58:19.671 +00:00] [INF] [12] Jellyfin.Plugin.Waveform.NewTrackWatcher: 0 music tracks added, then the library quiet for 60 s: queued "Audio Normalization"',
            '[2026-12-06 22:59:11.004 +00:00] [INF] [12] Emby.Server.Implementations.ScheduledTasks.TaskManager: "Audio Normalization" Completed after 0 minute(s) and 51 seconds')
        r = self.run_tool("log", "--since", "2026-12-06 22:50", "--require-cancel")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("queued: 2, cancelled: 1, completed: 1", r.stdout)

    def test_a_trial_with_no_cancel_proves_nothing(self) -> None:
        self.write_log(self.QUEUED.format("18:02:00", 25), self.TASK.format("18:05:00", "Completed"))
        r = self.run_tool("log", "--since", "2026-12-06 18:00", "--require-cancel")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("no cancel", r.stdout)

    def test_a_cancel_never_run_again_fails(self) -> None:
        self.write_log(self.QUEUED.format("18:02:00", 25), self.CANCEL.format("18:02:30", "18:02:30"),
                       self.TASK.format("18:02:31", "Cancelled"))
        r = self.run_tool("log", "--since", "2026-12-06 18:00", "--require-cancel")
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("not queued again", r.stdout)

    def test_plan_marks_the_steps_that_need_an_action(self) -> None:
        r = self.run_tool("plan")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertGreaterEqual(r.stdout.count("ACTION"), 2)
        for step in ("snapshot pre", "backlog pre", "edit its title in the dashboard", "--require-cancel",
                     "--expect", "--require-levels", "rm -rf /tmp/wf-live", "refresh its parent folder", "as julien"):
            self.assertIn(step, r.stdout)

    def test_copies_stay_out_of_the_repository(self) -> None:
        with open(os.path.join(HERE, "..", ".gitignore")) as f:
            self.assertIn(".live/", f.read().split())


if __name__ == "__main__":
    unittest.main(verbosity=2)
