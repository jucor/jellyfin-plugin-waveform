"""Tests of e2e/run_e2e.py's helpers that need no server.

Run from the repository root: uv run --no-project python e2e/test_run_e2e.py
"""

from __future__ import annotations

import os
import sqlite3
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import run_e2e  # noqa: E402


class StoredIdsTest(unittest.TestCase):
    def test_reads_the_copy_and_closes_it(self) -> None:
        # Windows cannot delete a file that is still open, so the copy's connection must be
        # closed before its temporary folder goes.
        with tempfile.TemporaryDirectory() as data:
            with sqlite3.connect(os.path.join(data, "waveforms.db")) as con:
                con.execute("CREATE TABLE Waveforms (ItemId TEXT)")
                con.execute("INSERT INTO Waveforms VALUES ('item-in-the-copy')")
            con.close()
            opened: list[sqlite3.Connection] = []
            connect = run_e2e.sqlite3.connect

            def recording_connect(*args, **kwargs):
                opened.append(connect(*args, **kwargs))
                return opened[-1]

            saved = run_e2e.NATIVE, run_e2e.DATA_DIR, run_e2e.sqlite3.connect
            run_e2e.NATIVE, run_e2e.DATA_DIR, run_e2e.sqlite3.connect = "jellyfin", data, recording_connect
            try:
                self.assertEqual(run_e2e.stored_ids(), {"item-in-the-copy"})
            finally:
                run_e2e.NATIVE, run_e2e.DATA_DIR, run_e2e.sqlite3.connect = saved
            self.assertEqual(len(opened), 1)
            with self.assertRaises(sqlite3.ProgrammingError):
                opened[0].execute("SELECT 1")


class SetupServerTest(unittest.TestCase):
    def test_adds_the_library_once_the_startup_scan_is_over(self) -> None:
        # A library added while the startup scan runs may never be scanned (seen on 12.1 in CI),
        # so the library is added only once Jellyfin reports the scan idle.
        calls: list[tuple[str, str]] = []
        scan_polls = iter(["Running", "Running", "Idle"])

        def fake_api(method, path, token=None, body=None, query=None):
            calls.append((method, path))
            if path == "/System/Info/Public":
                return {"StartupWizardCompleted": False}
            if path == "/Users/AuthenticateByName":
                return {"AccessToken": "token-from-the-fake"}
            if path == "/Users/New":
                return {"Id": "second-user"}
            if path == "/Users/second-user":
                return {"Policy": {}}
            if path == "/ScheduledTasks":
                return [{"Key": "RefreshLibrary", "State": next(scan_polls, "Idle")}]
            return {}

        saved = run_e2e.api, run_e2e.time.sleep
        run_e2e.api, run_e2e.time.sleep = fake_api, lambda _: None
        try:
            run_e2e.setup_server(lufs=False)
        finally:
            run_e2e.api, run_e2e.time.sleep = saved
        added = calls.index(("POST", "/Library/VirtualFolders"))
        self.assertEqual(calls[:added].count(("GET", "/ScheduledTasks")), 3)


if __name__ == "__main__":
    unittest.main()
