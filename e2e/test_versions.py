"""Test of e2e/versions.py, with no network: downloads are file:// URLs to temp files.

Run from the repository root: uv run --no-project python e2e/test_versions.py
"""

from __future__ import annotations

import hashlib
import json
import os
import subprocess
import sys
import tempfile
import unittest
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
TOOL = os.path.join(HERE, "versions.py")


class VersionsTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        t = self.tmp.name
        # A server zip laid out like Jellyfin's Windows one: jellyfin/ with the server, its web
        # client and its ffmpeg.
        self.server = os.path.join(t, "server.zip")
        with zipfile.ZipFile(self.server, "w") as z:
            z.writestr("jellyfin/jellyfin.exe", b"server")
            z.writestr("jellyfin/ffmpeg.exe", b"ffmpeg")
            z.writestr("jellyfin/jellyfin-web/index.html", b"<html>")
        with open(self.server, "rb") as f:
            self.sha = hashlib.sha256(f.read()).hexdigest()
        self.versions = os.path.join(t, "versions.json")
        self.meta = os.path.join(t, "meta.json")
        self.write_versions(self.sha)
        self.write_meta("12.1.0.0")

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def write_versions(self, sha: str) -> None:
        with open(self.versions, "w") as f:
            json.dump({"versions": [
                {"jellyfin": "10.11.0", "image": "jellyfin/jellyfin:10.11.0@sha256:aa"},
                {"jellyfin": "12.0", "image": "jellyfin/jellyfin:12.0@sha256:bb"},
                {"jellyfin": "12.1", "image": "jellyfin/jellyfin:12.1@sha256:cc"},
                {"jellyfin": "12.2", "image": "jellyfin/jellyfin:12.2@sha256:dd",
                 "windows": {"url": "file://" + self.server, "sha256": sha}},
            ]}, f)

    def write_meta(self, target_abi: str) -> None:
        with open(self.meta, "w") as f:
            json.dump({"version": "9.8.7.6", "targetAbi": target_abi}, f)

    def run_tool(self, *args: str) -> subprocess.CompletedProcess:
        return subprocess.run([sys.executable, "-I", TOOL, "--versions", self.versions, "--meta", self.meta, *args],
                              capture_output=True, text=True)

    def test_the_matrix_holds_the_versions_the_build_supports(self) -> None:
        # Jellyfin loads a plugin only where its own version is at least the plugin's targetAbi.
        r = self.run_tool("matrix")
        self.assertEqual(r.returncode, 0, r.stderr)
        matrix = json.loads(r.stdout)
        self.assertEqual(sorted(matrix), ["docker", "windows"])
        self.assertEqual([v["jellyfin"] for v in matrix["docker"]], ["12.1", "12.2"])
        self.assertEqual(matrix["docker"][0]["image"], "jellyfin/jellyfin:12.1@sha256:cc")
        self.assertEqual([v["jellyfin"] for v in matrix["windows"]], ["12.2"])

    def test_an_older_target_takes_in_the_older_versions(self) -> None:
        self.write_meta("10.11.0.0")
        matrix = json.loads(self.run_tool("matrix").stdout)
        self.assertEqual([v["jellyfin"] for v in matrix.get("docker", [])], ["10.11.0", "12.0", "12.1", "12.2"])

    def test_fetch_windows_checks_the_download_and_unpacks_it(self) -> None:
        dest = os.path.join(self.tmp.name, "win")
        r = self.run_tool("fetch-windows", dest)
        self.assertEqual(r.returncode, 0, r.stderr)
        paths = json.loads(r.stdout)
        self.assertEqual(sorted(paths), ["ffmpeg", "jellyfin", "webdir"])
        self.assertEqual(paths["jellyfin"], os.path.join(dest, "jellyfin", "jellyfin.exe"))
        self.assertEqual(paths["ffmpeg"], os.path.join(dest, "jellyfin", "ffmpeg.exe"))
        self.assertEqual(paths["webdir"], os.path.join(dest, "jellyfin", "jellyfin-web"))
        with open(paths["jellyfin"], "rb") as f:
            self.assertEqual(f.read(), b"server")

    def test_fetch_windows_refuses_a_download_with_another_checksum(self) -> None:
        self.write_versions("0" * 64)
        dest = os.path.join(self.tmp.name, "win")
        r = self.run_tool("fetch-windows", dest)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("sha256", r.stderr)
        self.assertFalse(os.path.exists(os.path.join(dest, "jellyfin", "jellyfin.exe")))

    def test_the_repositorys_list_is_well_formed(self) -> None:
        # Every entry names a version and an image pinned by digest; one has the Windows zip.
        with open(os.path.join(HERE, "versions.json")) as f:
            entries = json.load(f)["versions"]
        self.assertTrue(entries)
        for e in entries:
            self.assertRegex(e["jellyfin"], r"^\d+\.\d+(\.\d+)?$")
            self.assertRegex(e["image"], r"^jellyfin/jellyfin:[\w.-]+@sha256:[0-9a-f]{64}$")
        windows = [e["windows"] for e in entries if "windows" in e]
        self.assertEqual(len(windows), 1)
        self.assertRegex(windows[0]["url"], r"^https://repo\.jellyfin\.org/files/server/windows/stable/.+\.zip$")
        self.assertRegex(windows[0]["sha256"], r"^[0-9a-f]{64}$")


if __name__ == "__main__":
    unittest.main(verbosity=2)
