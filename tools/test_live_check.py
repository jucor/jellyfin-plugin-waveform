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
            locked: bool = True, ancestor: bool = True) -> None:
    """A jellyfin.db with the tables a save of an item rewrites: an album, its two tracks (the
    second may carry a gain from its tags), and another track elsewhere."""
    con = sqlite3.connect(path)
    con.executescript("""
        CREATE TABLE BaseItems (Id TEXT PRIMARY KEY, Type TEXT, Name TEXT, ParentId TEXT, Album TEXT,
                                Artists TEXT, LUFS REAL, NormalizationGain REAL, DateModified TEXT);
        CREATE TABLE ItemValues (ItemValueId TEXT PRIMARY KEY, Type INTEGER, Value TEXT, CleanValue TEXT);
        CREATE TABLE ItemValuesMap (ItemValueId TEXT, ItemId TEXT);
        CREATE TABLE BaseItemProviders (ItemId TEXT, ProviderId TEXT, ProviderValue TEXT);
        CREATE TABLE BaseItemImageInfos (Id TEXT, Blurhash BLOB, DateModified TEXT, Height INTEGER, ImageType INTEGER,
                                         ItemId TEXT, Path TEXT, Width INTEGER);
        CREATE TABLE BaseItemMetadataFields (Id INTEGER, ItemId TEXT);
        CREATE TABLE AncestorIds (ItemId TEXT, ParentItemId TEXT);
    """)
    rows = [
        (ALBUM_ID, ALBUM, "Album d'essai", None, None, "Quatuor Test", lufs[0], None, "2026-12-01 10:00:00"),
        (TRACK_1, AUDIO, track_name, ALBUM_ID, "Album d'essai", "Quatuor Test", lufs[1], None, "2026-12-01 10:00:00"),
        (TRACK_2, AUDIO, "Second", ALBUM_ID, "Album d'essai", "Quatuor Test", lufs[2], gain, "2026-12-01 10:00:00"),
        (OTHER, AUDIO, "Elsewhere", OTHER, "Other", "Someone", None, None, "2026-12-01 10:00:00"),
    ]
    con.executemany("INSERT INTO BaseItems VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)", rows)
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
        # Only nas_optiplex, only reads, run here on the stand-in /volume2 without the sudo.
        with open(os.path.join(t, "bin", "ssh"), "w") as f:
            f.write(textwrap.dedent(f"""\
                #!/usr/bin/env bash
                echo "$*" >> "{self.ssh_log}"
                [ "$1" = nas_optiplex ] || {{ echo "host $1" >> "{self.refused}"; exit 99; }}
                cmd=${{2//\\/volume2\\//{self.nas}/volume2/}}
                cmd=${{cmd#sudo -n -u plex }}
                case $cmd in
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
        with open(self.ssh_log) as f:
            self.assertIn("sudo -n -u plex cat", f.read())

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
            self.QUEUED.format("18:04:00", 0),
            self.TASK.format("18:05:00", "Completed"))
        r = self.run_tool("log", "--since", "2026-12-06 18:00", "--require-cancel")
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("05:59", r.stdout)
        self.assertNotIn("Something else", r.stdout)
        self.assertIn("queued: 2, cancelled: 1, completed: 1", r.stdout)
        self.no_writes_on_the_nas()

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
                     "--expect", "--require-levels", "rm -rf /tmp/wf-live"):
            self.assertIn(step, r.stdout)

    def test_copies_stay_out_of_the_repository(self) -> None:
        with open(os.path.join(HERE, "..", ".gitignore")) as f:
            self.assertIn(".live/", f.read().split())


if __name__ == "__main__":
    unittest.main(verbosity=2)
