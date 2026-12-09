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


if __name__ == "__main__":
    unittest.main()
