"""The Jellyfin versions the end-to-end test runs against, from e2e/versions.json, the one list.

  versions.py matrix               the versions the build supports, as GitHub Actions matrices:
                                   {"docker": [...], "windows": [...]}
  versions.py fetch-windows DEST   downloads the Windows server zip of the entry that has one,
                                   checks its sha256, unpacks it into DEST and prints
                                   {"jellyfin": ..., "ffmpeg": ..., "webdir": ...}

A version is supported when it is at least meta.json's targetAbi: Jellyfin marks a plugin whose
targetAbi is above its own version NotSupported and does not load it (PluginManager at v12.3).
--versions and --meta point elsewhere (the tests). e2e/test_versions.py tests it.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import sys
import urllib.request
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))


def as_tuple(version: str) -> tuple[int, ...]:
    parts = [int(p) for p in version.split(".")]
    return tuple(parts + [0] * (4 - len(parts)))


def supported(versions: list[dict], target_abi: str) -> list[dict]:
    return [v for v in versions if as_tuple(v["jellyfin"]) >= as_tuple(target_abi)]


def matrix(versions: list[dict], target_abi: str) -> dict:
    ok = supported(versions, target_abi)
    return {
        "docker": [{"jellyfin": v["jellyfin"], "image": v["image"]} for v in ok],
        "windows": [{"jellyfin": v["jellyfin"]} for v in ok if "windows" in v],
    }


def fetch_windows(versions: list[dict], dest: str) -> dict:
    entry = next(v for v in versions if "windows" in v)["windows"]
    os.makedirs(dest, exist_ok=True)
    archive = os.path.join(dest, "server.zip")
    with urllib.request.urlopen(entry["url"], timeout=600) as response, open(archive, "wb") as out:
        shutil.copyfileobj(response, out)
    digest = hashlib.sha256()
    with open(archive, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            digest.update(block)
    if digest.hexdigest() != entry["sha256"]:
        os.remove(archive)
        sys.exit(f"{entry['url']}: sha256 {digest.hexdigest()}, not {entry['sha256']} as e2e/versions.json says")
    with zipfile.ZipFile(archive) as z:
        z.extractall(dest)
    os.remove(archive)
    # The zip holds jellyfin/ with the server, its web client and jellyfin-ffmpeg.
    root = os.path.join(dest, "jellyfin")
    return {"jellyfin": os.path.join(root, "jellyfin.exe"), "ffmpeg": os.path.join(root, "ffmpeg.exe"),
            "webdir": os.path.join(root, "jellyfin-web")}


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--versions", default=os.path.join(HERE, "versions.json"))
    ap.add_argument("--meta", default=os.path.join(HERE, "..", "meta.json"))
    sub = ap.add_subparsers(dest="command", required=True)
    sub.add_parser("matrix")
    f = sub.add_parser("fetch-windows")
    f.add_argument("dest")
    args = ap.parse_args()
    with open(args.versions) as fv:
        versions = json.load(fv)["versions"]
    if args.command == "matrix":
        with open(args.meta) as fm:
            target_abi = json.load(fm)["targetAbi"]
        print(json.dumps(matrix(versions, target_abi)))
    else:
        print(json.dumps(fetch_windows(versions, args.dest)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
