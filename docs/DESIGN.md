[Written with Claude Opus 5.5, effort Extra]

# Waveform plugin: design

The [README](../README.md) says what the plugin is for, how to install it and what it serves, in
short. This document has the details: what each route answers, how and when tracks are analysed,
the settings, the constants, how it is built and tested, installing by hand, and versions.

## Background

Jellyfin itself has no waveform endpoint. Two attempts to add one to the server,
[jellyfin/jellyfin#13486](https://github.com/jellyfin/jellyfin/pull/13486) (closed) and
[#16210](https://github.com/jellyfin/jellyfin/pull/16210) (open), are the background; this
plugin follows the review comments made there: a scheduled task rather than work inside the
request, peaks rather than RMS, a JSON object with the sample duration, a timeout that kills
ffmpeg, no path escaping, a user access check, and regeneration when a file changes.

## What it serves

`GET /Waveform/{itemId}`, for signed-in users (any Jellyfin token):

```json
{"SampleDuration": 0.1, "Samples": [0.012, 0.318, 0.801, 0.795, ...]}
```

- Each sample is the **largest absolute sample value** in its 0.1 s of audio, over all channels,
  from 0 to 1 of full scale (what audio editors draw), rounded to 3 decimals. A 5-minute track is
  3,000 samples, about 18 KB.
- Keys are PascalCase like the rest of Jellyfin's API, or camelCase when the client sends
  `Accept: application/json; profile="CamelCase"`.
- **404** when the item does not exist, the user may not see it (the same check as Jellyfin's
  own `/MediaSegments/{itemId}`), it is not a music track, or it has not been analysed since its
  file last changed. A client should then fall back to a plain seek bar.

`GET /Waveform/{itemId}/Loudness` (from version 0.2), for signed-in users:

```json
{"SampleDuration": 0.1, "WindowDuration": 0.4, "Samples": [-31.2, -14.8, -9.6, -9.9, ...]}
```

- Each value is the **loudness in LUFS** of 0.4 s of audio around its 0.1 s slice: ITU-R
  BS.1770's K-weighted loudness, which EBU R128 calls *momentary loudness*. Value k covers
  slices k - 1 to k + 2, so it equals what ffmpeg's `ebur128` filter reports as `M` at
  (k + 3) × 0.1 s. One decimal; silence and anything quieter reads -70 (BS.1770's absolute
  gate). As many values as the waveform has samples.
- Loudness follows what a listener hears, where peaks follow the signal: on a loud master the
  peaks sit near full scale almost everywhere, while the loudness still shows a quieter intro or
  breakdown. Turning it into a height on screen is left to the app.
- **404** in the same cases as the waveform, and for a track analysed by version 0.1 until the
  task has run again (its peaks are still served meanwhile).
- About 5 bytes a value, about 15 KB for 5 minutes, kept next to the peaks in the plugin's
  database.

`GET /Waveform/Info`, for signed-in users, always answers 200, before any track is analysed and
whatever the user may see:

```json
{"SampleDuration": 0.1, "LoudnessWindowDuration": 0.4}
```

(camelCase with the same `Accept` header). Version 0.1 answered without
`LoudnessWindowDuration`: its presence says the loudness route exists. A client asks it once per server to learn whether
the plugin is there, and need not ask for each track: a server without it answers 404 (and
version 0.0.0.0 of the plugin, 400). A 401 or 403 says the session itself is refused (expired
token, the user's access schedule), not that the plugin is missing, so it is worth asking again
later.

The routes are deliberately not under `/Audio/`, so that an endpoint added to Jellyfin later
cannot collide with them.

## How it works

- A scheduled task, **Compute audio waveforms** (Dashboard → Scheduled Tasks → Library), runs
  every 24 hours, or on demand from the dashboard; its schedule is edited there like any other
  task's. A fresh install runs it an hour after the server starts (Jellyfin's rule for interval
  tasks that never ran). **It is also queued after every full library scan** (an
  `ILibraryPostScanTask`), and **one minute after new music tracks arrive** (from 0.4) or an
  analysed track's file is rewritten (from 0.5.3), unless turned off (see
  [Settings](#settings)), so a track added to the library is analysed minutes
  later rather than at the next scheduled run. Jellyfin starts a queued task at once if it is
  idle; if it is running, the request waits until the next task to end, any task, and is then
  started if idle, dropped otherwise (`TaskManager.QueueScheduledTask` and `ExecuteQueuedTasks`).
  So a run also looks at the library again before it ends and does the tracks added meanwhile.
  Clearing the task's triggers in the dashboard therefore does not stop it: scans still queue
  it. Each run checks every audio track's stamp and analyses
  those whose waveform or loudness is missing or out of date, one at a time: **the ones played
  most recently, by any user, first, then the others newest added first**, so a first pass over
  a library (hours) does what is being listened to before the rest.
- For each other track it runs Jellyfin's own ffmpeg (`IMediaEncoder.EncoderPath`) at below
  normal priority, the file path passed as a single argument
  (`ProcessStartInfo.ArgumentList`), decoding the first audio stream to 32-bit float
  [Sun AU](https://en.wikipedia.org/wiki/Au_file_format) on its standard output. The AU header
  gives the sample rate and channel count, so nothing is resampled or downmixed before the peaks
  are taken. ffmpeg is killed after 5 minutes on one track, or when the task is cancelled.
- The loudness is computed from the same decoded audio, in the plugin: each channel goes through
  BS.1770's two K-weighting filters (coefficients for the track's own sample rate, from the
  analog parameters ffmpeg's `ebur128` filter uses, which give back BS.1770's tabulated values at
  48 kHz), then the weighted mean square of each 0.4 s gives
  $-0.691 + 10\log_{10}(\text{mean square})$. Channel weights are ffmpeg's: 0 for the LFE, 1.41
  for back, side and surround channels, 1 for the others. The decoded audio does not say its
  layout, so it is the one ffmpeg assumes for the channel count (mono, stereo, 2.1, 4.0, 5.0,
  5.1, 6.1, 7.1; beyond 8 channels, 1 throughout). BS.1770 itself weighs the back pair of 7.1
  at 1 where ffmpeg uses 1.41. At the start and end of a track only the audio there counts. A
  damaged (non-numeric) sample counts as silence. Below 3,364 Hz, which no music file uses, the
  filters cannot be built and the audio is measured unweighted.
- At sample rates that are not a multiple of 10 (11,025 Hz), ffmpeg's `ebur128` reports every
  `rate / 10` samples rounded down, so its clock drifts from the plugin's 0.1 s slices (about
  0.27 s after 10 minutes at 11,025 Hz): the "equals ffmpeg's M" above holds exactly at rates that
  are multiples of 10, which is every common one.
- A track that fails (undecodable file, timeout) is logged and skipped; the task carries on and
  tries it again next time.
- Everything is kept in **one SQLite database**, `<config>/plugins/Jellyfin.Plugin.Waveform/waveforms.db`,
  never next to the media: one row per track, with the source file's modification time and size,
  the slice length, the peaks, and the loudness with its window length. If the stamp or a
  length no longer matches, the endpoint answers 404 and the next run redoes the track; the
  check reads the stamps only, not the samples. Jellyfin's own database takes no tables from
  plugins, so the plugin keeps its own file, as Jellyfin's Playback Reporting plugin does; it
  uses the server's own Microsoft.Data.Sqlite, so nothing is bundled.
- Versions 0.1 and 0.2 kept one JSON file per track in the same folder. Version 0.3.0.0 moved
  them into the database once; from 0.3.1.0 they are no longer read, so upgrade from 0.2 through
  0.3.0.0 (or let 0.3.1.0 analyse the library afresh).
- A damaged database (SQLite reports it corrupt, or not a database) is renamed
  `waveforms.db.damaged-<time>` by the next run, which starts a new one: only computed data is
  lost, and computed again. One deleted while the server runs is created again. A database that
  cannot be written stops the run, rather than letting it decode the whole library for nothing.
- When a track leaves the library, its waveform is deleted. Each complete run also deletes those
  of tracks no longer in the library (removed while the plugin was off, or during the run).

## Speed

Almost all the time is ffmpeg decoding the file. On a 5 min 05 s, 320 kbit/s MP3, the
plugin's decode against two ways of getting 100 ms envelopes with ffmpeg filters:

| Pass over the track | Synology DS1621+ (Ryzen V1500B), ffmpeg 6.1.4 | MacBook Pro M1 Max, Docker, Jellyfin's ffmpeg 8.1.3 |
|---|---|---|
| decode to float AU (this plugin) | 1.2 - 1.6 s | 0.31 s |
| `ebur128` loudness (Jellyfin's own normalisation task) | 1.8 - 2.3 s | 0.32 s |
| `astats` 100 ms peaks | 4.7 - 5.1 s | 1.2 s |

On the Mac, the whole task (that track plus five short ones and a broken file) took 0.5 s inside
Jellyfin 12.3; the plugin itself has not been timed on the Synology. Version 0.2 also measures the
loudness, in the plugin, from the same decode: the task over the e2e library with a 6 min 19 s
MP3 still took 0.5 s on the Mac.

## Settings

### New tracks (Dashboard → Plugins → Waveform)

Jellyfin runs post-scan hooks only at the end of a full library scan
(`LibraryManager.PerformLibraryValidation`). A folder moved into the library is picked up by the
realtime monitor, whose refresh of that one folder never reaches them, so before 0.4 its tracks
waited for the next daily scan. From 0.4 the plugin listens for new music tracks
(`ILibraryManager.ItemAdded`, items of kind `Audio`: the tracks the task analyses; a file in a
books library is an `AudioBook` and does not count) and, once the library has been quiet for
**60 s** (no new track, no tags being saved, no scan or folder refresh going), starts:

| Option on the settings page | Default | What it starts |
|---|---|---|
| Compute the waveforms of new music tracks, and of rewritten ones | on | the task **Compute audio waveforms** |
| Measure the volume level of new music tracks | on | Jellyfin's own task **Audio Normalization** (key `AudioNormalization`) |

- One run for a whole album: each new track restarts the 60 s wait. The realtime monitor itself
  waits `LibraryMonitorDelay` after the last file change (60 s by default, 15 s on the author's
  server) and then adds all the folder's new tracks at once; the extra minute lets a copy the
  monitor split into several refreshes finish first.
- **A rewritten track** (new tags or lyrics written into a file already analysed) loses its
  waveform: the stored stamp no longer matches, so `/Waveform/{itemId}` answers 404 until a run
  computes it again. Told of the change (realtime monitor, or `POST /Library/Media/Updated`),
  Jellyfin refreshes the item (or its folder, when several files in it changed:
  LibraryMonitor.cs:447-452), sees the new modification time and saves the item, which raises
  `ItemUpdated` (at v12.3: FileRefresher.cs:155, BaseItem.cs:2310, MetadataService.cs:376-397,
  LibraryManager.cs:2744). From 0.5.3 the watcher compares the file's stamp with the store's on
  each such save (`IAnalysedFiles`, the store's one read-only question) and, with the waveform
  option on, starts the task after the same quiet minute, in one run with any new tracks. It
  does not queue Audio Normalization for such a track, which keeps its level (that task
  measures only tracks without one); a save of a track still without a level cancels a running
  Audio Normalization, as for any track (below). And the task itself reads each file's stamp
  just before decoding it, and before it ends does again any track whose file changed during
  the run, `TriesPerRun` decodes at most: the watcher's request is dropped if some other task
  ends while the run goes on, and a file still being written (a download, a copy) must not keep
  the run going. Limits: a track with no waveform yet is not counted on a save (it was counted
  when added, or ffmpeg cannot read it and it is left to the next scheduled run or library
  scan), whereas one analysed before that no longer decodes is tried again at each save; a track
  that reaches `TriesPerRun` in a run (rewritten twice, or read in the middle of a write) is left
  to the watcher's next request, or the next scheduled run or library scan; a file
  changed without Jellyfin being told, or rewritten by a tagger that keeps its modification time
  (Jellyfin sees a change only beyond 1 s, BaseItemExtensions.cs:129), waits for the next
  scheduled run or library scan, which compare sizes too. Seen
  on the author's server: 859 tracks converted from FLAC, then rewritten again 40 minutes later,
  waited until the next morning's run.
- Jellyfin adds a folder's tracks first and reads their tags afterwards, and Audio Normalization
  saves whole items it read before measuring them: started too early, it would write back
  tracks without their tags (title, artists, album, genres). So the wait also restarts on each
  saved track or album (`ItemUpdated`) and at the end of each refresh of a folder that can hold
  music (`IProviderManager.RefreshCompleted`), and it never ends while such a refresh is in
  flight or a full library scan runs (`ILibraryManager.IsScanRunning`): in a full scan, or a
  refresh of a whole folder of artists, tracks are created long before their tags are read, and
  unchanged tracks send no update meanwhile. A scan's end raises no event (and the root folder's
  refresh ends before the post-scan tasks), so after a scan the run waits until a check sees it
  over, then a whole minute more. With the volume option on, the run also waits while Audio
  Normalization is still running: queued then, it would be parked and started the moment that
  run ends, past every check (`TaskManager.ExecuteQueuedTasks`). Both tasks wait the same way,
  which is simpler and costs the waveforms a minute or two.
- With the volume option on, Audio Normalization is **cancelled** whenever a track or album with
  no level yet is saved while it runs (`ItemUpdated`, raised after the save), and queued again
  once the library is quiet. It saves, whole, the copy it read of every track and album it
  measured, so a save of that item made meanwhile would be undone: the tags of new tracks being
  read, a tag fix written into a file (the realtime monitor then refreshes that one track, with
  no folder refresh to see), an edit in the dashboard. Lyrics are kept elsewhere
  (`MediaStreamInfos`), which it never writes. Its own saves raise no `ItemUpdated`.
  Cancelled, it saves nothing more (in Jellyfin 12.3 each save checks the token before writing,
  `ItemPersistenceService.UpdateOrInsertItems`, and ffmpeg's output is read with it); the levels
  it measured since its last save are measured again by the next run. Starting it, or a folder
  refresh beside it, is no reason by itself: only saves of what it may write back are.
- Cancels in a row are logged as information, then as warnings from the third
  (`CancelsBeforeWarning`) until a run completes, so a run cancelled again and again shows.
- Limits:
  - A save of Audio Normalization already past its token check when the cancel lands still
    completes. It holds what it read before; if a tag save landed between that check and its
    write, that tag is undone. The window is one database write.
  - With the volume option off, the plugin leaves Audio Normalization alone, so Jellyfin's own
    daily run keeps its race with tag saves.
  - Only refreshes of folders in music libraries hold the run (`GetContentType` is `music`):
    every library's own folder is a plain `Folder`, and films or subtitles must not hold it.
    Tracks in mixed-content libraries are still protected by the cancel, not by the hold.
  - Jellyfin saves a folder's own row before it reports the folder's refresh
    (`ProviderManager.RefreshItem`): for an album with no level, that save cancels a run, or
    restarts the wait, like any other.
  - A refresh that never reports its end would hold the tasks for good: after 30 min
    (`HeldRunWarning`) the log says once what holds them.
- The options are read when the wait ends, so a change applies at once, with no restart.
- The plugin only starts tasks. The volume levels are measured and stored by Jellyfin itself,
  in Jellyfin's database like any other track's (`LUFS`; clients see `NormalizationGain`); the
  plugin writes no level anywhere, and its own database is unchanged. Its loudness curve
  (`/Waveform/{itemId}/Loudness`) is seek-bar data only.
- Audio Normalization measures only the libraries whose option **Enable LUFS scan** is ticked,
  and only tracks and albums that have no level yet. That includes those whose measurement
  failed before (no level is saved for them), so **every run measures them again**: on the
  author's server, a run with nothing new took 16 s, almost all of it re-measuring one album
  whose measurement keeps failing. With this option each batch of new tracks costs one such run.
- **A Jellyfin bug** (12.3, since jellyfin#14550): Audio Normalization saves its results only
  when it measured more than one item, tracks and albums together, in a library
  (`toSaveDbItems.Count > 1` before each save in `AudioNormalizationTask.cs`). A single new
  track added to an album that already has its level is measured and then dropped, on every
  run, until it is measured together with another track or album in the same library. A new
  album of several tracks is saved, the album's own level with them.

### Constants

Every other value meant to be changed is a named constant in
[`Jellyfin.Plugin.Waveform/Tunables.cs`](../Jellyfin.Plugin.Waveform/Tunables.cs):

| Constant | Value | What it is |
|---|---|---|
| `SampleDuration` | 0.1 s | audio summarised by each sample; changing it makes every stored waveform stale |
| `SampleDecimals` | 3 | decimals kept in each sample |
| `LoudnessWindowDuration` | 0.4 s | audio in each loudness value (rounded to whole slices); changing it makes every stored loudness stale |
| `LoudnessFloor` | -70 LUFS | what silence and anything quieter reads |
| `LoudnessDecimals` | 1 | decimals kept in each loudness value |
| `FfmpegTimeout` | 5 min | longest ffmpeg may take on one track |
| `TriesPerRun` | 2 | decodes of one track in one run: once, then again if its file changed since; a file still being written is left to the next run |
| `TaskInterval` | 24 h | default schedule of the task (the dashboard can change it) |
| `NewTrackQuietPeriod` | 60 s | how long the library must be quiet before the tasks for new tracks start |
| `HeldRunWarning` | 30 min | how long those tasks may be held before the log says what holds them |
| `CancelsBeforeWarning` | 3 | from which cancel in a row of Audio Normalization the log warns |

## Build and test

Built and tested on a Mac in Docker (OrbStack), driven from a Linux clone; nothing needs .NET
installed locally:

```bash
tools/mac.sh test              # unit tests, .NET 10 SDK container
tools/mac.sh build             # Release DLL + meta.json -> dist/
tools/mac.sh e2e               # scratch Jellyfin 12.3 container, 36 checks (37 with --extra-track)
tools/mac.sh e2e --no-plugin   # the same checks without the plugin: must fail
tools/mac.sh e2e --extra-track /path/on/the/mac/track.mp3   # also time the task on a real file
```

When the Mac is away, `tools/local.sh test|build|e2e` runs the same steps in Docker on the Linux
box itself: 2 CPUs and 6 GB per container, no swap, one step at a time under
`/tmp/wf-heavy.lock`.
On GitHub, CI (`.github/workflows/ci.yml`, standard runners) runs on every push and pull
request: the unit tests and the build in the same pinned SDK image, the tools' tests, then the
end-to-end test with `--watcher` on every Jellyfin of `e2e/versions.json` at least the build's
`targetAbi` (Docker images pinned by digest, one job each, in parallel), and natively on Windows
on the latest, from the server zip that list pins by sha256. `e2e/versions.py` turns the list
into those jobs; `e2e/test_versions.py` tests it.
`tools/test_deploy.sh` tests `tools/deploy.sh` with stand-ins for ssh, curl and systemctl.
`tools/release.sh VERSION` builds, zips the DLL and `meta.json` at the zip's root (Jellyfin
unpacks it into `plugins/Waveform_VERSION`), lists the version first in `manifest.json` with the
zip's MD5 (the checksum Jellyfin checks) and `meta.json`'s changelog, and prints the public steps:
the GitHub release `vVERSION` with the zip, a check that the asset serves the same bytes, then
the commit and push of `manifest.json`. With `--publish` it runs them, once CI has passed on
the commit it builds. The DLL carries the commit
it was built from (its informational version ends in `+<commit>`), so a release is built at the
commit it is tagged at, and `manifest.json` is committed after it. `tools/test_release.sh` tests
it with stand-ins for git, gh and curl.
`tools/live_check.py` checks on the NAS that Audio Normalization started for new tracks changes
nothing in Jellyfin's database but the levels and keeps a title edited while it runs. On the NAS
it only reads, but for one temp file: SQLite's online backup writes a consistent copy of
`jellyfin.db` into the NAS's `/tmp/wf-snap` (as plex, the database opened read-only), which is
copied to `/tmp/wf-live/<name>` here (yours alone, outside the repository: the database holds
tokens and API keys) and deleted there. Copying the files themselves never gave a consistent
copy while Jellyfin wrote. It counts the backlog a run would measure, compares an
album's and its tracks' rows (the JSON in `Data` key by key, so that an allowed
`DateLastSaved` is allowed there too) with every table a save rewrites (artists and genres in
`ItemValuesMap`, provider ids, images, locked fields, ancestors), requires an expected edit with
`--expect TRACK:COLUMN=VALUE`, and checks the log for a cancel, a new queue and a completed run
(`--require-cancel`), in both the log file's form (names quoted) and the console's.
`plan` prints the steps, marking those that are yours to do, and ends by
deleting the copies. `uv run --no-project python tools/test_live_check.py` tests it with a
stand-in ssh.

The unit tests cover the peak computation, the loudness computation (BS.1770's tabulated filter
coefficients at 48 kHz, EBU Tech 3341's 1 kHz calibration tone at 48 and 44.1 kHz, the window's
position and edges, channel weights, silence, damaged samples, one value per slice), the AU
reader, the ffmpeg command (with a stand-in ffmpeg script: arguments as received, priority,
failure, timeout, cancellation), the store (one database, rounding, staleness, the stamp-only
check, a damaged or deleted database), the task (order by recent plays then newest, tracks added
during a run, a store that cannot write, a damaged database set aside), the post-scan hook, the
new-track watcher (one run per burst after the quiet period, tag and album saves that extend
it, no run during a scan (its root ending first included), an artist's or another folder's
refresh, only in music libraries, nor until a quiet period after, two refreshes of one folder,
Audio Normalization still running, cancelled when a track or album it may hold is saved and run
again, not cancelled otherwise, a failed cancel logged, repeated cancels warned, a long hold
logged once, other items and
audiobooks ignored, settings read when the run is due, each option on and off, Audio
Normalization missing, failures logged and never thrown, nothing once stopped, nothing done but
queueing tasks), the settings file (one from before 0.4, an option turned off), the settings
page's markup, the clean-up, the endpoints' 404 cases and
`/Waveform/Info`.

`e2e/run_e2e.py` generates a small music library with known loud and quiet sections (an MP3,
a FLAC whose name has spaces, both quotes and a colon (an apostrophe and a comma on Windows), a mono FLAC, a stereo FLAC with a louder
right channel, a file that is not audio, a K-weighting test and a 5.1 file) and checks: that the
scan building the library runs the task by itself; `/Waveform/Info` (both casings, for a user
who sees no track, 401 without a token); one database and no file per track; sample
counts, levels, both casings; the loudness of every track against the image's own ffmpeg
`ebur128` (to 0.1 LU, real music too with `--extra-track`); 404 for an unknown id, an album and
a user without access to the library, 401 without a token; re-analysis after a file changes;
deletion of the waveform when a track is removed; and a track added to the library analysed
after the scan with no run by hand; that the plugin is loaded (listed Active, and
`/Waveform/Info` answering: the listing alone can say Active for a plugin that did not load);
and its settings page served, with a setting saved and read back through the API. `--watcher`
adds an album under a new artist the way the realtime monitor reports it (a refresh of the
library's folder, no scan) and checks its waveforms, both tasks queued, Audio Normalization's
levels stored in Jellyfin's database and the tracks' tags kept. `--image` picks the Jellyfin
image; `--native ROOT --jellyfin EXE --ffmpeg EXE --webdir DIR` runs a Jellyfin installed on the
machine instead, with its folders under ROOT (how CI runs it on Windows). The settings page is
not checked in a browser.

Targets Jellyfin **10.11.0 and later with one DLL**: .NET 9, `Jellyfin.Controller` 10.11.0,
`targetAbi` 10.11.0.0, `Microsoft.Data.Sqlite.Core` 9.0.10 (as 10.11.0 ships it), with
`JellyfinCompat.cs` bridging what changed since (`IUserManager.GetUsers()`, a property before
10.11.9). The unit tests run twice, against 12.3's assemblies (.NET 10) and 10.11.11's (.NET 9,
rolled forward onto .NET 10, the only runtime in the SDK image: the code is checked against
10.11's API, while the 10.11 end-to-end runs use .NET 9 itself). `tools/refcheck.sh IMAGE...`
resolves every reference and method body of the DLL against each image's own assemblies;
`tools/test_refcheck.sh` tests it. The end-to-end test's default image is
`jellyfin/jellyfin:12.3.20261023-013714`, the author's server's.

## Install by hand

1. `tools/local.sh build` on Linux with Docker (`tools/mac.sh build` on the author's Mac), or,
   with a .NET 10 SDK of your own, `dotnet publish Jellyfin.Plugin.Waveform -c Release -o out`.
2. Create `<config>/plugins/Waveform_0.4.5.0/` on the server and copy
   `Jellyfin.Plugin.Waveform.dll` and `meta.json` into it. Delete the folder of every other
   version, `Waveform_1.*` ones included (see [Versions](#versions)), so the server does not load
   two.
3. Restart Jellyfin. The plugin shows as **Waveform** under Dashboard → Plugins, and the task
   under Scheduled Tasks → Library.

To remove it, delete that folder and restart; the waveforms stay in
`<config>/plugins/Jellyfin.Plugin.Waveform/` until deleted by hand. `tools/deploy.sh` does the
install or removal (`--remove`) on the author's own server.

## Versions

The plugin is **alpha**: its versions are 0.x. The builds numbered 1.0.0.0 to 1.4.2.0 are the
same line, to be read with major 0 (1.3.0.0 is 0.3.0.0); this document uses the 0.x numbers
throughout. Jellyfin loads the highest version of a plugin it finds and deletes the folders of
older ones at startup (`PluginManager.DiscoverPlugins`), so a `Waveform_1.*` folder left beside
`Waveform_0.4.5.0` would win and get the new one deleted: remove them first, as
`tools/deploy.sh` does before it restarts Jellyfin. The settings file
(`plugins/configurations/Jellyfin.Plugin.Waveform.xml`) and the data folder
(`plugins/Jellyfin.Plugin.Waveform/`) carry no version and are kept.

New versions are not installed by themselves: the plugin's `meta.json` turns auto-update off,
and Jellyfin keeps that setting.

**Jellyfin 10.11 is frozen when 12.x first needs its own build** (Julien's decision,
2026-12-09, as the official plugins do). Until the plugin first needs a feature only 12.x has,
one .NET 9 DLL with `targetAbi` 10.11.0.0 serves 10.11.0 and later, as 0.5.0.0 does. When that
feature lands, the last 10.11 build stays in `manifest.json` for good, so that 10.11 servers
keep finding it; from then on only 12.x builds (.NET 10, `targetAbi` 12.0.0.0 or higher) are
published, and no 10.11 release follows, not even a fix. It is safe because Jellyfin offers
only the versions whose `targetAbi` is no higher than its own version and takes the highest of
them (`InstallationManager.GetCompatibleVersions`: the filter at lines 265-266 and the order at
277 at v10.11.11, lines 270-271 and 282 at v12.3): 10.11 servers never see a 12.x build, and
12.x servers take the newest 12.x one. The trap: a 12.x server can run the 10.11 build too, so a
10.11 entry numbered above the newest 12.x entry would quietly downgrade it. `tools/release.sh`
refuses such a manifest.
