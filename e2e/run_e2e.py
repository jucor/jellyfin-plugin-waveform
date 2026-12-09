"""End-to-end test of the Waveform plugin on a scratch Jellyfin: a container, or a native server.

Builds a small music library of generated tracks with known loud and quiet sections (one
named with spaces, both quotes and a colon, one mono, one stereo with a louder right
channel, one that is not audio at all), installs the plugin, runs its scheduled task through
the API, and checks GET /Waveform/Info, GET /Waveform/{itemId} and GET /Waveform/{itemId}/Loudness:
  - the library scan runs the task by itself;
  - Info answers 200 {SampleDuration: 0.1, LoudnessWindowDuration: 0.4} to any signed-in user
    (a server without the plugin answers 404: that is how a client tells);
  - the loudness equals what the image's own ffmpeg ebur128 filter reports as momentary
    loudness (M) for the same 0.4 s, on every track, real music included with --extra-track;
    it is K-weighted (sections at 440 Hz, 6 kHz and 25 Hz) and weighs 5.1 channels as ffmpeg does;
  - 200 with about one sample per 0.1 s;
  - loud sections high and quiet ones low; the louder channel wins; mono is not attenuated;
  - PascalCase by default, camelCase when asked with Jellyfin's profile header;
  - 404 for an unknown id, for an album, and for a user who cannot see the library;
    401 without a token;
  - the broken file is skipped and the task still completes;
  - a file changed on disk reads 404 until the task runs again, then the new waveform;
  - a track removed from the library loses its waveform;
  - everything is kept in one SQLite database;
  - a track added to the library gets its waveform after the scan, with no run by hand;
  - the plugin is loaded (listed Active, and /Waveform/Info answers: the listing alone can say
    Active for a plugin that did not load), and its settings page is served and saves.
With --watcher (CI runs it), an album under a new artist, reported as the realtime monitor
reports it (a refresh of the library's folder, no scan), gets its waveforms; both tasks are
queued; Audio Normalization stores the tracks' levels and they keep their tags.

Run from the project root (tools/local.sh e2e here, tools/mac.sh e2e on the author's Mac):
  uv run --no-project python e2e/run_e2e.py [--no-plugin] [--keep] [--extra-track FILE] [--watcher]
      [--image IMAGE] [--native ROOT --jellyfin EXE --ffmpeg EXE [--webdir DIR]]
--no-plugin runs the same checks without installing the plugin: they must fail (RED).
--extra-track adds a real file to the library, checks its loudness against ffmpeg and reports
how long the task took.
--image picks the Jellyfin image (default: the author's server's); e2e/versions.json lists CI's.
--native runs a Jellyfin installed on this machine instead of a container (CI does on Windows):
the harness starts it with its data, config, cache, log and media under ROOT, which it empties.
Needs dist/ from `tools/local.sh build` unless --no-plugin.
E2E_CPUS sets the CPUs given to each container (default 4); each has 3 GB of memory and no swap.
"""

from __future__ import annotations

import argparse
import contextlib
import json
import math
import os
import posixpath
import re
import sqlite3
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

IMAGE = "jellyfin/jellyfin:12.3.20261023-013714"  # the author's server's pinned image; --image
NAME = "wf-e2e"
PORT = 18097
BASE = f"http://127.0.0.1:{PORT}"
PLUGIN_ID = "6460bde7-334e-47fa-b25d-f5c662e0333a"
DATA_DIR = "/config/plugins/Jellyfin.Plugin.Waveform"  # BasePlugin.DataFolderPath
TASK_KEY = "WaveformPeaks"
AN_KEY = "AudioNormalization"
FFMPEG = "/usr/lib/jellyfin-ffmpeg/ffmpeg"
# --native: the root of the scratch server's folders, its jellyfin and web client; None for Docker.
NATIVE: str | None = None
JELLYFIN: str | None = None
WEBDIR: str | None = None
_server: subprocess.Popen | None = None
DOCKER = os.environ.get("DOCKER", "docker")
CPUS = os.environ.get("E2E_CPUS", "4")
CLIENT = 'MediaBrowser Client="wf-e2e", Device="e2e", DeviceId="wf-e2e", Version="1.0"'
CAMEL = 'application/json; profile="CamelCase"'

MEDIA = "/media"
ALBUM = "/media/music/E2E Artist/E2E Album"
LOUD = "01 Loud quiet loud.mp3"
# Windows forbids double quotes and colons in file names: an apostrophe and a comma there.
QUOTED = "02 The 'Quoted' Track, it's here.flac" if os.name == "nt" else "02 The \"Quoted\" Track: it's here.flac"
MONO = "03 Mono.flac"
CHANGING = "04 Changing.flac"
BROKEN = "05 Broken.mp3"
REMOVED = "06 To be removed.flac"
WEIGHTING = "08 Weighting.flac"
SURROUND = "09 Surround 5.1.flac"
ADDED = "10 Added later.flac"
EXTRA = "11 Extra"


def tone(seconds: float, *channels: str) -> list[str]:
    """ffmpeg input: a 440 Hz sine per channel, each scaled by an expression of t."""
    exprs = "|".join(f"({c})*sin(2*PI*440*t)" for c in channels)
    # Quoted: the filter graph would otherwise split the expressions at their commas.
    return ["-f", "lavfi", "-i", f"aevalsrc=exprs='{exprs}':s=44100:d={seconds}"]


TRACKS = {
    # 6 s: 0.8 for 2 s, 0.05 for 2 s, 0.8 for 2 s; stereo MP3.
    LOUD: tone(6, "if(between(t,2,4),0.05,0.8)", "if(between(t,2,4),0.05,0.8)") + ["-c:a", "libmp3lame", "-q:a", "2"],
    # 4 s: right channel 0.7 and left 0.3 for 2 s, then left 0.2 and right 0.1.
    QUOTED: tone(4, "if(lt(t,2),0.3,0.2)", "if(lt(t,2),0.7,0.1)") + ["-c:a", "flac"],
    MONO: tone(3, "0.6") + ["-c:a", "flac"],
    CHANGING: tone(5, "0.4") + ["-c:a", "flac"],
    REMOVED: tone(2, "0.5") + ["-c:a", "flac"],
    # 6 s at 0.5: 440 Hz, then 6 kHz, then 25 Hz, where K-weighting adds +0.01, +4.03 and -10.39 dB.
    WEIGHTING: ["-f", "lavfi", "-i", "aevalsrc=exprs='0.5*sin(2*PI*if(lt(t,2),440,if(lt(t,4),6000,25))*t)':s=44100:d=6:c=stereo",
                "-c:a", "flac"],
    # 3 s of 5.1 (FL FR FC LFE BL BR), each channel at its own level, the LFE loudest: ffmpeg's
    # ebur128 knows the layout, the plugin infers it from the channel count.
    SURROUND: ["-f", "lavfi", "-i", "aevalsrc=exprs='0.3*sin(2*PI*440*t)|0.2*sin(2*PI*440*t)|0.25*sin(2*PI*440*t)|"
               "0.9*sin(2*PI*440*t)|0.15*sin(2*PI*440*t)|0.1*sin(2*PI*440*t)':s=48000:d=3:c=5.1", "-c:a", "flac"],
}
CHANGED = tone(2.5, "0.9", "0.9") + ["-c:a", "flac"]
ADDED_LATER = tone(1.5, "0.35") + ["-c:a", "flac"]

failures: list[str] = []
results: list[str] = []


class ApiError(Exception):
    pass


def check(ok: bool, what: str) -> None:
    results.append(("PASS " if ok else "FAIL ") + what)
    print(results[-1], flush=True)
    if not ok:
        failures.append(what)


def docker(*args: str, check_rc: bool = True) -> str:
    r = subprocess.run([DOCKER, *args], capture_output=True, text=True)
    if check_rc and r.returncode != 0:
        sys.exit(f"docker {' '.join(args)} failed:\n{r.stderr}")
    return r.stdout


def at(*parts: str) -> str:
    """A path in the media folder, as the server sees it."""
    return os.path.join(*parts) if NATIVE else posixpath.join(*parts)


def on_media(entrypoint: str, *args: str, mounts: tuple[str, ...] = ()) -> None:
    """Runs a command from the Jellyfin image with the media volume writable (Docker only)."""
    volumes = [a for m in mounts for a in ("-v", m)]
    docker("run", "--rm", "--cpus", CPUS, "--memory", "3g", "--memory-swap", "3g", "-v", f"{NAME}-media:/media", *volumes,
           "--entrypoint", entrypoint, IMAGE, *args)


def media_mkdir(path: str) -> None:
    if NATIVE:
        os.makedirs(path, exist_ok=True)
    else:
        on_media("mkdir", "-p", path)


def media_ffmpeg(*args: str) -> None:
    """Runs the server's ffmpeg on the media folder (the output file is the last argument)."""
    if NATIVE:
        r = subprocess.run([FFMPEG, *args], capture_output=True, text=True)
        if r.returncode != 0:
            sys.exit(f"ffmpeg {' '.join(args)} failed:\n{r.stderr}")
    else:
        on_media(FFMPEG, *args)


def media_rm(path: str) -> None:
    if NATIVE:
        os.remove(path)
    else:
        on_media("rm", path)


def media_random(path: str, size: int) -> None:
    if NATIVE:
        with open(path, "wb") as f:
            f.write(os.urandom(size))
    else:
        on_media("sh", "-c", f'head -c {size} /dev/urandom > "$1"', "sh", path)


def media_copy_in(src: str, path: str) -> None:
    if NATIVE:
        shutil.copyfile(src, path)
    else:
        src = os.path.abspath(src)
        on_media("cp", f"/src/{os.path.basename(src)}", path, mounts=(f"{os.path.dirname(src)}:/src:ro",))


def request(method: str, path: str, token: str | None = None, body=None, query=None, accept=None, auth=True):
    """Returns (status, parsed JSON or text)."""
    url = BASE + path + ("?" + urllib.parse.urlencode(query, doseq=True) if query else "")
    data = json.dumps(body).encode() if body is not None else None
    headers = {"Content-Type": "application/json"}
    if auth:
        headers["Authorization"] = CLIENT + (f', Token="{token}"' if token else "")
    if accept:
        headers["Accept"] = accept
    req = urllib.request.Request(url, data=data, method=method, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            raw, status, ctype = resp.read(), resp.status, resp.headers.get("Content-Type", "")
    except urllib.error.HTTPError as e:
        raw, status, ctype = e.read(), e.code, e.headers.get("Content-Type", "")
    return status, json.loads(raw) if raw and "json" in ctype else raw.decode(errors="replace")


def api(method: str, path: str, token: str | None = None, body=None, query=None):
    status, value = request(method, path, token, body, query)
    if status not in (200, 204):
        raise ApiError(f"{method} {path} -> {status}: {str(value)[:300]}")
    return value


def wait_for(what: str, probe, timeout: float = 240):
    end = time.time() + timeout
    while time.time() < end:
        try:
            value = probe()
            if value:
                return value
        except (ApiError, urllib.error.URLError, ConnectionError, TimeoutError, json.JSONDecodeError):
            pass
        time.sleep(2)
    sys.exit(f"timed out waiting for {what}")


def cleanup() -> None:
    global _server
    if NATIVE:
        if _server is not None:
            _server.terminate()
            try:
                _server.wait(60)
            except subprocess.TimeoutExpired:
                _server.kill()
                _server.wait(60)
            _server = None
        for d in ("data", "config", "cache", "log", "media"):
            shutil.rmtree(os.path.join(NATIVE, d), ignore_errors=True)
        return
    docker("rm", "-f", NAME, check_rc=False)
    docker("volume", "rm", "-f", f"{NAME}-config", f"{NAME}-media", check_rc=False)


def make_media(extra: str | None) -> None:
    media_mkdir(ALBUM)
    for name, args in TRACKS.items():
        media_ffmpeg("-nostdin", "-v", "error", *args, at(ALBUM, name))
    # Not audio at all: Jellyfin lists it by its extension, ffmpeg cannot decode it.
    media_random(at(ALBUM, BROKEN), 65536)
    if extra:
        media_copy_in(extra, at(ALBUM, f"{EXTRA}{os.path.splitext(extra)[1]}"))


def ffmpeg_momentary(path: str) -> list[float]:
    """The momentary loudness ffmpeg's ebur128 filter reports every 0.1 s, the first at t = 0.1 s,
    placed by its own time stamp; nan where ffmpeg printed none. ffmpeg prints "nan" for silence
    after loud audio (its running sum can end slightly negative): that is silence, so -70."""
    prefix = [FFMPEG] if NATIVE else [DOCKER, "run", "--rm", "--cpus", CPUS, "--memory", "3g", "--memory-swap", "3g",
                                      "-v", f"{NAME}-media:/media:ro", "--entrypoint", FFMPEG, IMAGE]
    r = subprocess.run([*prefix,
                        "-nostdin", "-hide_banner", "-nostats", "-loglevel", "verbose", "-i", path,
                        "-map", "0:a:0", "-af", "ebur128=framelog=verbose", "-f", "null", "-"],
                       capture_output=True, text=True)
    found: dict[int, float] = {}
    for line in r.stderr.splitlines():
        if m := re.search(r"\bt:\s*(\S+).*?\bM:\s*(\S+)", line):
            value = float(m.group(2))
            found[round(float(m.group(1)) * 10) - 1] = value if math.isfinite(value) else -70.0
    return [found.get(i, math.nan) for i in range(max(found) + 1)] if found else []


def matches_ffmpeg(values: list[float], momentary: list[float]) -> tuple[bool, str]:
    """Value k covers [(k - 1) * 0.1, (k + 3) * 0.1): ffmpeg's M at t = (k + 3) * 0.1, list index k + 2.
    Compared where the whole window is inside the track; both sides are rounded to 0.1 LU."""
    pairs = [(k, values[k], max(momentary[k + 2], -70.0)) for k in range(1, len(values) - 2)
             if k + 2 < len(momentary) and not math.isnan(momentary[k + 2])]
    worst = max(pairs, key=lambda p: abs(p[1] - p[2]), default=None)
    ok = len(pairs) >= len(values) - 4 > 0 and worst is not None and abs(worst[1] - worst[2]) <= 0.1 + 1e-9
    return ok, f"{len(pairs)} values compared, worst at slice {worst and worst[0]}: plugin {worst and worst[1]}, ffmpeg {worst and worst[2]}"


def start_native(with_plugin: bool) -> None:
    """Starts the Jellyfin installed here, its folders under NATIVE, on PORT, with jellyfin-ffmpeg."""
    global _server
    for d in ("data", "config", "cache", "log"):
        os.makedirs(os.path.join(NATIVE, d), exist_ok=True)
    # The port, set before the first start (NetworkConfiguration); loopback only.
    with open(os.path.join(NATIVE, "config", "network.xml"), "w") as f:
        f.write('<?xml version="1.0" encoding="utf-8"?>\n<NetworkConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
                'xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n'
                f'  <InternalHttpPort>{PORT}</InternalHttpPort>\n  <EnableIPv6>false</EnableIPv6>\n'
                '  <LocalNetworkAddresses><string>127.0.0.1</string></LocalNetworkAddresses>\n</NetworkConfiguration>\n')
    if with_plugin:
        if not os.path.exists("dist/Jellyfin.Plugin.Waveform.dll"):
            sys.exit("dist/ has no plugin: run tools/local.sh build first")
        with open("dist/meta.json") as f:
            folder = f"Waveform_{json.load(f)['version']}"  # as tools/deploy.sh names it
        shutil.copytree("dist", os.path.join(NATIVE, "data", "plugins", folder))
    command = [JELLYFIN, "--datadir", os.path.join(NATIVE, "data"), "--configdir", os.path.join(NATIVE, "config"),
               "--cachedir", os.path.join(NATIVE, "cache"), "--logdir", os.path.join(NATIVE, "log"), "--ffmpeg", FFMPEG,
               *(["--webdir", WEBDIR] if WEBDIR else ["--nowebclient"])]
    # Its console output, as docker logs gives a container's (the log file quotes names).
    out = open(os.path.join(NATIVE, "server.out"), "w")
    _server = subprocess.Popen(command, stdout=out, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)


def start_server(with_plugin: bool) -> None:
    if NATIVE:
        start_native(with_plugin)
        return
    docker("create", "--name", NAME, "--cpus", CPUS, "--memory", "3g", "--memory-swap", "3g", "-p", f"127.0.0.1:{PORT}:8096",
           "-v", f"{NAME}-config:/config", "-v", f"{NAME}-media:/media:ro", IMAGE)
    if with_plugin:
        if not os.path.exists("dist/Jellyfin.Plugin.Waveform.dll"):
            sys.exit("dist/ has no plugin: run tools/mac.sh build first")
        with open("dist/meta.json") as f:
            folder = f"Waveform_{json.load(f)['version']}"  # as tools/deploy.sh names it
        # docker cp creates only the last directory level, and /config/plugins does not exist yet.
        with tempfile.TemporaryDirectory() as tmp:
            shutil.copytree("dist", os.path.join(tmp, "plugins", folder))
            docker("cp", os.path.join(tmp, "plugins"), f"{NAME}:/config/")
    docker("start", NAME)


def setup_server(lufs: bool) -> tuple[str, str]:
    # While it starts, a setup server answers every route with an HTML page (503 on the API).
    wait_for("the server", lambda: isinstance(info := api("GET", "/System/Info/Public"), dict)
             and "StartupWizardCompleted" in info)
    api("POST", "/Startup/Configuration", body={
        "UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
    api("GET", "/Startup/User")
    api("POST", "/Startup/User", body={"Name": "first", "Password": "e2e"})
    api("POST", "/Startup/Complete")
    login = wait_for("login", lambda: api("POST", "/Users/AuthenticateByName", body={"Username": "first", "Pw": "e2e"}))
    token = login["AccessToken"]
    second = api("POST", "/Users/New", token, body={"Name": "second", "Password": "e2e2"})["Id"]
    policy = api("GET", f"/Users/{second}", token)["Policy"]
    api("POST", f"/Users/{second}/Policy", token, body={**policy, "EnableAllFolders": False, "EnabledFolders": []})
    second_token = api("POST", "/Users/AuthenticateByName", body={"Username": "second", "Pw": "e2e2"})["AccessToken"]
    no_fetchers = [{"Type": t, "MetadataFetchers": [], "ImageFetchers": []} for t in ("MusicArtist", "MusicAlbum", "Audio")]
    # A library added while the startup scan runs may never be scanned (seen on 12.1 in CI).
    wait_for("the startup scan", lambda: scan_idle(token))
    api("POST", "/Library/VirtualFolders", token,
        query={"name": "Music", "collectionType": "music", "paths": at(MEDIA, "music"), "refreshLibrary": "true"},
        body={"LibraryOptions": {"EnableRealtimeMonitor": False, "EnableLUFSScan": lufs, "TypeOptions": no_fetchers}})
    return token, second_token


def tracks(token: str) -> dict[str, str]:
    items = api("GET", "/Items", token, query={"IncludeItemTypes": "Audio", "Recursive": "true", "Fields": "Path"})["Items"]
    return {os.path.basename(i.get("Path", "")): i["Id"] for i in items}


def scan_idle(token: str) -> bool:
    return all(t["State"] == "Idle" for t in api("GET", "/ScheduledTasks", token) if t["Key"] == "RefreshLibrary")


def run_task(token: str) -> dict | None:
    """Runs the plugin's task and returns its last result, or None if there is no such task."""
    task = next((t for t in api("GET", "/ScheduledTasks", token) if t["Key"] == TASK_KEY), None)
    if task is None:
        return None
    before = (task.get("LastExecutionResult") or {}).get("EndTimeUtc")
    api("POST", f"/ScheduledTasks/Running/{task['Id']}", token)
    return wait_for("the waveform task", lambda: (t := api("GET", f"/ScheduledTasks/{task['Id']}", token))["State"] == "Idle"
                    and (r := t.get("LastExecutionResult")) and r.get("EndTimeUtc") != before and r, 900)


def waveform(token: str | None, item: str, accept: str | None = None, auth: bool = True):
    return request("GET", f"/Waveform/{item}", token, accept=accept, auth=auth)


def loudness(token: str | None, item: str, accept: str | None = None, auth: bool = True):
    return request("GET", f"/Waveform/{item}/Loudness", token, accept=accept, auth=auth)


def loudness_of(token: str, item: str) -> list[float]:
    status, body = loudness(token, item)
    return body["Samples"] if status == 200 and isinstance(body, dict) else []


def samples_of(token: str, item: str) -> list[float]:
    status, body = waveform(token, item)
    return body["Samples"] if status == 200 and isinstance(body, dict) else []


def between(values: list[float], low: float, high: float) -> bool:
    return bool(values) and all(low <= v <= high for v in values)


def server_log() -> list[str]:
    """The server's console output. docker logs gives stdout, then stderr: a new line is not
    always at the end, so compare lines by content, never by position."""
    if NATIVE:
        path = os.path.join(NATIVE, "server.out")
        if not os.path.exists(path):
            return []
        with open(path, errors="replace") as f:
            return f.read().splitlines()
    r = subprocess.run([DOCKER, "logs", NAME], capture_output=True, text=True)
    return (r.stdout + r.stderr).splitlines()


def data_files() -> set[str]:
    if NATIVE:
        return set(os.listdir(DATA_DIR)) if os.path.isdir(DATA_DIR) else set()
    return set(docker("exec", NAME, "sh", "-c", f'ls -1 "{DATA_DIR}" 2>/dev/null || true').split())


def stored_ids() -> set[str]:
    """The item ids in the plugin's database, read from a copy (with its write-ahead log)."""
    with tempfile.TemporaryDirectory() as tmp:
        if NATIVE:
            if os.path.isdir(DATA_DIR):
                shutil.copytree(DATA_DIR, tmp, dirs_exist_ok=True)
        else:
            docker("cp", f"{NAME}:{DATA_DIR}/.", tmp, check_rc=False)  # no folder without the plugin
        db = os.path.join(tmp, "waveforms.db")
        if not os.path.exists(db):
            return set()
        # Closed before the folder goes: Windows cannot delete an open file.
        with contextlib.closing(sqlite3.connect(db)) as con:
            return {row[0] for row in con.execute("SELECT ItemId FROM Waveforms")}


# A new artist's album: the nearest item Jellyfin knows is then the library's folder, which it
# validates recursively. A new album in a known artist's folder goes through RefreshArtist
# instead, which revalidates only the albums linked to that artist by their tags (none here).
WATCH_TRACKS = {"21 First.flac": ("First Title", 0.3), "22 Second.flac": ("Second Title", 0.6)}


def task_by_key(token: str, key: str) -> dict | None:
    return next((t for t in api("GET", "/ScheduledTasks", token) if t["Key"] == key), None)


def last_end(task: dict | None) -> str | None:
    return ((task or {}).get("LastExecutionResult") or {}).get("EndTimeUtc")


def all_idle(token: str) -> bool:
    return all(t["State"] == "Idle" for t in api("GET", "/ScheduledTasks", token)
               if t["Key"] in ("RefreshLibrary", TASK_KEY, AN_KEY))


def watcher_check(token: str) -> None:
    """Tracks added with no library scan (the realtime monitor's path: a reported change, then a
    refresh of the nearest folder) get their waveform, and Audio Normalization their level,
    with their tags intact."""
    watch_artist = at(MEDIA, "music", "Watcher Artist")
    watch_album = at(watch_artist, "Watcher Album")
    # Let the run for the earlier scan's new track (two quiet periods after the scan) come and go first.
    wait_for("the tasks to be idle", lambda: all_idle(token), 600)
    time.sleep(135)
    wait_for("the tasks to be idle again", lambda: all_idle(token), 600)
    config = api("GET", "/System/Configuration", token)
    api("POST", "/System/Configuration", token, body={**config, "LibraryMonitorDelay": 5})
    scan_before = last_end(task_by_key(token, "RefreshLibrary"))
    norm_before = last_end(task_by_key(token, AN_KEY))
    # By content, not position: docker logs gives stdout then stderr, so an index shifts.
    seen_before = {line for line in server_log() if "music tracks added" in line}
    media_mkdir(watch_album)
    for name, (title, level) in WATCH_TRACKS.items():
        media_ffmpeg("-nostdin", "-v", "error", *tone(2, str(level)), "-c:a", "flac",
                     "-metadata", f"title={title}", "-metadata", "album=Watcher Album Tag",
                     "-metadata", "artist=Watcher Artist", "-metadata", "album_artist=Watcher Artist",
                     "-metadata", "genre=Watchgenre", at(watch_album, name))
    start = time.time()
    api("POST", "/Library/Media/Updated", token, body={"Updates": [{"Path": watch_artist, "UpdateType": "Created"}]})
    wait_for("the watcher's tracks", lambda: all(n in tracks(token) for n in WATCH_TRACKS), 300)
    ids = tracks(token)
    print(f"watcher: tracks listed {time.time() - start:.0f} s after the change was reported")
    got: dict[str, list[float]] = {}
    end = time.time() + 400
    while time.time() < end and not all(len(got.get(n, [])) == 20 for n in WATCH_TRACKS):
        got = {n: samples_of(token, ids[n]) for n in WATCH_TRACKS}
        time.sleep(3)
    waited = time.time() - start
    ok = all(len(got.get(n, [])) == 20 and between(got[n], level - 0.01, level + 0.01) for n, (_, level) in WATCH_TRACKS.items())
    check(ok, f"watcher: tracks added with no scan get their waveform, with no run by hand ({waited:.0f} s; got {[len(v) for v in got.values()]})")
    check(last_end(task_by_key(token, "RefreshLibrary")) == scan_before, "watcher: no library scan ran meanwhile")
    # Logged once the tasks are queued, through an asynchronous sink: a quick task can finish first.
    queued: list[str] = []
    end = time.time() + 30
    while time.time() < end and not (any("Compute audio waveforms" in q for q in queued) and any("Normalization" in q for q in queued)):
        queued = [line for line in server_log() if "music tracks added" in line and "queued" in line and line not in seen_before]
        time.sleep(2)
    print("\n".join(queued))
    check(any("Compute audio waveforms" in line for line in queued), "watcher: the log says it queued Compute audio waveforms")
    check(any("Normalization" in line for line in queued), "watcher: the log says it queued Audio Normalization")
    # Audio Normalization saves only batches of more than one item (Count > 1): two tracks and their album.
    gains: dict = {}
    end = time.time() + 600
    while time.time() < end:
        items = api("GET", "/Items", token, query={"Ids": ",".join(ids[n] for n in WATCH_TRACKS), "Fields": "Genres,Path"})["Items"]
        gains = {os.path.basename(i["Path"]): i for i in items}
        if len(gains) == 2 and all(i.get("NormalizationGain") is not None for i in gains.values()):
            break
        time.sleep(5)
    norm = task_by_key(token, AN_KEY)
    print("watcher: Audio Normalization", norm and norm.get("LastExecutionResult"), "items",
          {n: {k: i.get(k) for k in ("Name", "Album", "AlbumArtist", "Genres", "NormalizationGain")} for n, i in gains.items()})
    check(last_end(norm) != norm_before and all(i.get("NormalizationGain") is not None for i in gains.values()) and len(gains) == 2,
          "watcher: Audio Normalization ran and stored the new tracks' levels")
    # Only once it has stored their levels: with no run, tags are kept for nothing.
    check(all(i.get("Name") == WATCH_TRACKS[n][0] and i.get("Album") == "Watcher Album Tag" and i.get("Genres") == ["Watchgenre"]
              and i.get("NormalizationGain") is not None for n, i in gains.items()) and len(gains) == 2,
          "watcher: the new tracks keep their tags (title, album, genre) after Audio Normalization stored their levels")


def configure(args: argparse.Namespace) -> None:
    """Points the paths at a container or at the native server's folders."""
    global IMAGE, NATIVE, JELLYFIN, WEBDIR, FFMPEG, MEDIA, ALBUM, DATA_DIR
    IMAGE = args.image or IMAGE
    if args.native:
        if not (args.jellyfin and args.ffmpeg):
            sys.exit("--native needs --jellyfin and --ffmpeg")
        NATIVE = os.path.abspath(args.native)
        JELLYFIN, FFMPEG, WEBDIR = args.jellyfin, args.ffmpeg, args.webdir
        MEDIA = os.path.join(NATIVE, "media")
        ALBUM = os.path.join(MEDIA, "music", "E2E Artist", "E2E Album")
        DATA_DIR = os.path.join(NATIVE, "data", "plugins", "Jellyfin.Plugin.Waveform")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--no-plugin", action="store_true", help="RED run: same checks, no plugin")
    ap.add_argument("--keep", action="store_true", help="leave the container running")
    ap.add_argument("--extra-track", help="a real audio file to add, to time the task on it")
    ap.add_argument("--watcher", action="store_true", help="also add an album with no scan (LUFS scan on in the library)")
    ap.add_argument("--image", help=f"the Jellyfin image (default {IMAGE})")
    ap.add_argument("--native", metavar="ROOT", help="run the Jellyfin installed here, its folders under ROOT")
    ap.add_argument("--jellyfin", help="with --native: the server's executable")
    ap.add_argument("--ffmpeg", help="with --native: jellyfin-ffmpeg's executable")
    ap.add_argument("--webdir", help="with --native: the web client's folder (default: none)")
    args = ap.parse_args()
    configure(args)

    cleanup()
    make_media(args.extra_track)
    start_server(with_plugin=not args.no_plugin)
    try:
        print("server:", f"native, {JELLYFIN}" if NATIVE else IMAGE, flush=True)
        token, second_token = setup_server(lufs=args.watcher)
        names = [*TRACKS, *([EXTRA + os.path.splitext(args.extra_track)[1]] if args.extra_track else [])]
        wait_for("the tracks", lambda: all(n in tracks(token) for n in names))
        wait_for("the library scan", lambda: scan_idle(token))
        ids = tracks(token)
        print("tracks:", json.dumps(ids, indent=1))
        album = api("GET", "/Items", token, query={"IncludeItemTypes": "MusicAlbum", "Recursive": "true"})["Items"][0]["Id"]

        plugins = api("GET", "/Plugins", token)
        ours = [p for p in plugins if p["Id"].replace("-", "") == PLUGIN_ID.replace("-", "")]
        print("plugin as listed:", ours[0] if ours else "absent")
        # /Plugins can list it Active when it did not load (Jellyfin reads meta.json first): its
        # own route answering is the proof.
        info_status, _ = request("GET", "/Waveform/Info", token)
        check(bool(ours) and ours[0]["Status"] == "Active" and info_status == 200,
              f"the plugin is loaded: listed Active, and /Waveform/Info answers (got {ours and ours[0]['Status']}, {info_status})")
        task = next((t for t in api("GET", "/ScheduledTasks", token) if t["Key"] == TASK_KEY), None)
        check(task is not None and task["Category"] == "Library",
              f"the task is listed in the Library category (got {task and task['Category']})")

        # Before the task has run, so before any waveform exists.
        answers = [request("GET", "/Waveform/Info", t, accept=a) for t, a in ((token, None), (token, CAMEL), (second_token, None))]
        pascal, camel = {"SampleDuration": 0.1, "LoudnessWindowDuration": 0.4}, {"sampleDuration": 0.1, "loudnessWindowDuration": 0.4}
        check(answers == [(200, pascal), (200, camel), (200, pascal)],
              f"Info: 200 {{SampleDuration: 0.1, LoudnessWindowDuration: 0.4}}, camelCase when asked, for any signed-in user (got {str(answers)[:300]})")
        status, _ = request("GET", "/Waveform/Info", auth=False)
        check(status == 401, f"Info: 401 without a token (got {status})")

        # The settings page (IHasWebPages, the embedded page) and the settings file, read and saved.
        status_p, pages = request("GET", "/web/ConfigurationPages", token)
        status_h, html = request("GET", "/web/ConfigurationPage", token, query={"name": "Waveform"})
        listed = status_p == 200 and isinstance(pages, list) and any(p.get("Name") == "Waveform" for p in pages)
        served = status_h == 200 and isinstance(html, str) and 'id="WaveformConfigForm"' in html and "QueueAudioNormalizationOnNewTracks" in html
        config_path = f"/Plugins/{PLUGIN_ID}/Configuration"
        status_c, config = request("GET", config_path, token)
        defaults = status_c == 200 and isinstance(config, dict) and config.get("QueueWaveformsOnNewTracks") is True and config.get("QueueAudioNormalizationOnNewTracks") is True
        saved = False
        if defaults:
            request("POST", config_path, token, body={**config, "QueueAudioNormalizationOnNewTracks": False})
            off = request("GET", config_path, token)[1]
            request("POST", config_path, token, body=config)
            back = request("GET", config_path, token)[1]
            saved = isinstance(off, dict) and off.get("QueueAudioNormalizationOnNewTracks") is False and isinstance(back, dict) and back.get("QueueAudioNormalizationOnNewTracks") is True
        check(listed and served and defaults and saved,
              f"settings: page listed ({listed}) and served ({status_h}), both options on by default ({status_c}, {str(config)[:120]}), a change saved and read back ({saved})")

        # Nobody has run the task: the scan that built the library queued it.
        auto = None
        if task is not None:
            auto = wait_for("the run the scan queued", lambda: (t := api("GET", f"/ScheduledTasks/{task['Id']}", token))["State"] == "Idle"
                            and (r := t.get("LastExecutionResult")) and r, 600)
        check(auto is not None and auto["Status"] == "Completed" and len(samples_of(token, ids[QUOTED])) == 40,
              f"the library scan ran the waveform task by itself (got {auto and auto['Status']})")


        result = run_task(token)
        print("task result:", result)
        files = data_files()
        check("waveforms.db" in files and not any(f.endswith(".json") for f in files),
              f"one database, no file per track (got {sorted(files)[:6]})")
        check(BROKEN in ids and result is not None and result["Status"] == "Completed",
              f"the task completes despite the broken file (listed: {BROKEN in ids}, got {result and result['Status']})")
        summary = [line for line in server_log() if "waveform" in line.lower()]
        print("\n".join(summary[-12:]))
        check(any(BROKEN in line and "No waveform for" in line for line in summary), "the broken file is logged as skipped")

        status, body = waveform(token, ids[LOUD])
        loud = body.get("Samples", []) if isinstance(body, dict) else []
        check(status == 200 and isinstance(body, dict) and list(body) == ["SampleDuration", "Samples"] and body["SampleDuration"] == 0.1,
              f"200 with PascalCase {{SampleDuration: 0.1, Samples}} (got {status}, {str(body)[:120]})")
        check(59 <= len(loud) <= 62, f"6 s of MP3 gives about 60 samples (got {len(loud)})")
        check(between(loud[1:19], 0.75, 0.85) and between(loud[22:38], 0.0, 0.08) and between(loud[42:58], 0.75, 0.85),
              f"loud sections near 0.8, quiet one near 0.05 (got {loud[:3]} ... {loud[28:31]} ... {loud[-4:]})")
        check(bool(loud) and all(round(v, 3) == v for v in loud), "samples have at most 3 decimals")
        status, body = waveform(token, ids[LOUD], accept=CAMEL)
        check(status == 200 and isinstance(body, dict) and list(body) == ["sampleDuration", "samples"],
              f"camelCase when asked with Jellyfin's profile header (got {status}, {str(body)[:80]})")

        status, body = loudness(token, ids[LOUD])
        loud_l = body.get("Samples", []) if isinstance(body, dict) else []
        check(status == 200 and isinstance(body, dict) and list(body) == ["SampleDuration", "WindowDuration", "Samples"]
              and body["SampleDuration"] == 0.1 and body["WindowDuration"] == 0.4 and len(loud_l) == len(loud),
              f"loudness: 200 {{SampleDuration: 0.1, WindowDuration: 0.4, Samples}}, one value per peak "
              f"(got {status}, {str(body)[:120]}, {len(loud_l)} values for {len(loud)} peaks)")
        check(bool(loud_l) and all(round(v, 1) == v and v >= -70 for v in loud_l), "loudness: 1 decimal, never below -70")
        step = (sum(loud_l[5:16]) / 11 - sum(loud_l[25:36]) / 11) if len(loud_l) >= 36 else 0
        check(abs(step - 24.1) <= 0.3, f"loudness: the quiet section (0.05) is 20 log10(0.8 / 0.05) = 24.1 dB below the loud ones (got {step:.2f})")
        status, body = loudness(token, ids[LOUD], accept=CAMEL)
        check(status == 200 and isinstance(body, dict) and list(body) == ["sampleDuration", "windowDuration", "samples"],
              f"loudness: camelCase when asked (got {status}, {str(body)[:80]})")
        for name in (LOUD, QUOTED, MONO, CHANGING, WEIGHTING, SURROUND):
            ok, detail = matches_ffmpeg(loudness_of(token, ids[name]), ffmpeg_momentary(at(ALBUM, name)))
            check(ok, f"loudness of {name!r} equals ffmpeg's momentary loudness to 0.1 LU ({detail})")

        weighted = loudness_of(token, ids[WEIGHTING])
        mean = lambda lo, hi: sum(weighted[lo:hi]) / (hi - lo) if len(weighted) >= hi else math.nan
        lifts = (mean(25, 36) - mean(5, 16), mean(45, 56) - mean(5, 16))
        check(abs(lifts[0] - 4.02) <= 0.2 and abs(lifts[1] + 10.40) <= 0.2,
              f"loudness is K-weighted: 6 kHz reads +4.02 dB and 25 Hz -10.40 dB against 440 Hz at the same level "
              f"(got {lifts[0]:+.2f}, {lifts[1]:+.2f})")

        quoted = samples_of(token, ids[QUOTED])
        check(len(quoted) == 40 and between(quoted[:20], 0.69, 0.71) and between(quoted[20:], 0.19, 0.21),
              f"spaces and quotes (and a colon, but on Windows) in the name; the louder channel wins (got {len(quoted)}: {quoted[:2]} ... {quoted[-2:]})")
        mono = samples_of(token, ids[MONO])
        check(len(mono) == 30 and between(mono, 0.59, 0.61), f"mono at full level, not -3 dB (got {len(mono)}: {mono[:3]})")

        status, _ = waveform(token, str(uuid.uuid4()))
        check(status == 404, f"404 for an unknown id (got {status})")
        status, _ = waveform(token, album)
        # Weak: an album is a folder, so it has no waveform either way; the unit tests cover the type check.
        check(status == 404, f"404 for an item that is not a track, the album (got {status})")
        seen = api("GET", "/Items", second_token, query={"IncludeItemTypes": "Audio", "Recursive": "true"})["TotalRecordCount"]
        status, _ = waveform(second_token, ids[LOUD])
        check(seen == 0 and status == 404, f"404 for a user without access to the library (sees {seen} tracks, got {status})")
        status, _ = waveform(None, ids[LOUD], auth=False)
        check(status == 401, f"401 without a token (got {status})")
        statuses = (loudness(second_token, ids[LOUD])[0], loudness(None, ids[LOUD], auth=False)[0], loudness(token, album)[0])
        check(statuses == (404, 401, 404), f"loudness: 404 for a user without access, 401 without a token, 404 for the album (got {statuses})")

        before = samples_of(token, ids[CHANGING])
        media_ffmpeg("-nostdin", "-v", "error", "-y", *CHANGED, at(ALBUM, CHANGING))
        status, _ = waveform(token, ids[CHANGING])
        check(len(before) == 50 and between(before, 0.39, 0.41) and status == 404,
              f"a changed file reads 404 until analysed again (had {len(before)} at {before[:1]}, then {status})")
        run_task(token)
        after = samples_of(token, ids[CHANGING])
        check(len(after) == 25 and between(after, 0.89, 0.91), f"the next run analyses the new file (got {len(after)}: {after[:2]})")
        ok, detail = matches_ffmpeg(loudness_of(token, ids[CHANGING]), ffmpeg_momentary(at(ALBUM, CHANGING)))
        check(ok and len(loudness_of(token, ids[CHANGING])) == 25, f"... and its loudness ({detail})")

        removed = ids[REMOVED].replace("-", "")
        had = removed in stored_ids()
        media_rm(at(ALBUM, REMOVED))
        media_ffmpeg("-nostdin", "-v", "error", *ADDED_LATER, at(ALBUM, ADDED))
        api("POST", "/Library/Refresh", token)
        wait_for("the library change", lambda: REMOVED not in tracks(token) and ADDED in tracks(token) and scan_idle(token))
        check(had and removed not in stored_ids(), f"a removed track's waveform is deleted from the database (was there: {had})")
        # Nobody runs the task here: the library scan queues it.
        added, end = [], time.time() + 300
        while time.time() < end and len(added) != 15:  # not wait_for: without the plugin this must fail, not stop
            added = samples_of(token, tracks(token).get(ADDED, "none"))
            time.sleep(0 if len(added) == 15 else 3)
        check(between(added, 0.34, 0.36) and len(loudness_of(token, tracks(token).get(ADDED, "none"))) == 15,
              f"a track added to the library is analysed after the scan, with no run by hand (got {len(added)}: {added[:2]})")

        if args.watcher:
            watcher_check(token)

        if args.extra_track:
            extra = samples_of(token, ids[names[-1]])
            ok, detail = matches_ffmpeg(loudness_of(token, ids[names[-1]]), ffmpeg_momentary(at(ALBUM, names[-1])))
            check(ok, f"the extra track's loudness equals ffmpeg's momentary loudness to 0.1 LU ({detail})")
            print(f"extra track: {len(extra)} samples, {len(extra) / 10:.0f} s of audio; the first run, "
                  f"which also did {len(TRACKS)} tracks of 2-6 s: {[line for line in summary if 'Computed' in line][:1]}")
    finally:
        if failures or sys.exc_info()[0] is not None:  # a timeout exits through here too
            print("\n".join(server_log()[-60:])[-6000:], flush=True)
        if not args.keep:
            cleanup()

    print("\n" + "\n".join(results))
    print(f"\n{'FAILED' if failures else 'OK'}: {len(failures)} failing check(s)")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
