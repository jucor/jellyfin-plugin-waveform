# Waveform: a Jellyfin plugin

Computes the waveform of every music track on a Jellyfin server and serves it, so a music app
can draw its seek bar as a waveform. Written for [Finamp](https://github.com/finamp-app/finamp),
whose maintainers will draw one once the server provides the data
([finamp-app/finamp#1011](https://github.com/finamp-app/finamp/issues/1011)), but any client
can use it.

Jellyfin itself has no such endpoint. Two attempts to add one to the server,
[jellyfin/jellyfin#13486](https://github.com/jellyfin/jellyfin/pull/13486) (closed) and
[#16210](https://github.com/jellyfin/jellyfin/pull/16210) (open, not reviewed), are the
background; this plugin follows the review comments made there: a scheduled task rather than
work inside the request, peaks rather than RMS, a JSON object with the sample duration, a
timeout that kills ffmpeg, no path escaping, a user access check, and regeneration when a file
changes.

**Developed with Claude Code** (Anthropic's Claude Opus 5.5), as Jellyfin's community rules ask
LLM-developed projects to say.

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

`GET /Waveform/Info`, for signed-in users, always answers 200, before any track is analysed and
whatever the user may see:

```json
{"SampleDuration": 0.1}
```

(camelCase with the same `Accept` header). A client asks it once per server to learn whether
the plugin is there, and need not ask for each track: a server without it answers 404 (and
version 1.0.0.0 of the plugin, 400). A 401 or 403 says the session itself is refused (expired
token, the user's access schedule), not that the plugin is missing, so it is worth asking again
later.

The routes are deliberately not under `/Audio/`, so that an endpoint added to Jellyfin later
cannot collide with them.

## How it works

- A scheduled task, **Compute audio waveforms** (Dashboard → Scheduled Tasks → Library), runs
  every 24 hours, or on demand from the dashboard. A fresh install runs it an hour after the
  server starts (Jellyfin's rule for interval tasks that never ran). It goes through every
  audio track one at a time and skips those whose waveform is up to date.
- For each other track it runs Jellyfin's own ffmpeg (`IMediaEncoder.EncoderPath`) at below
  normal priority, the file path passed as a single argument
  (`ProcessStartInfo.ArgumentList`), decoding the first audio stream to 32-bit float
  [Sun AU](https://en.wikipedia.org/wiki/Au_file_format) on its standard output. The AU header
  gives the sample rate and channel count, so nothing is resampled or downmixed before the peaks
  are taken. ffmpeg is killed after 5 minutes on one track, or when the task is cancelled.
- A track that fails (undecodable file, timeout) is logged and skipped; the task carries on and
  tries it again next time.
- Each waveform is a JSON file in the plugin's data folder,
  `<config>/plugins/Jellyfin.Plugin.Waveform/<itemId>.json`, never next to the media. It records
  the source file's modification time and size and the slice length: if any of them no longer
  matches, the endpoint answers 404 and the next run redoes the track.
- When a track leaves the library, its file is deleted. Each complete run also deletes the files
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
Jellyfin 12.3; the plugin itself has not been timed on the Synology.

## Settings

None in the dashboard. Every value meant to be changed is a named constant in
[`Jellyfin.Plugin.Waveform/Tunables.cs`](Jellyfin.Plugin.Waveform/Tunables.cs):

| Constant | Value | What it is |
|---|---|---|
| `SampleDuration` | 0.1 s | audio summarised by each sample; changing it makes every stored waveform stale |
| `SampleDecimals` | 3 | decimals kept in each sample |
| `FfmpegTimeout` | 5 min | longest ffmpeg may take on one track |
| `TaskInterval` | 24 h | default schedule of the task (the dashboard can change it) |

## Build and test

Built and tested on a Mac in Docker (OrbStack), driven from a Linux clone; nothing needs .NET
installed locally:

```bash
tools/mac.sh test              # unit tests, .NET 10 SDK container
tools/mac.sh build             # Release DLL + meta.json -> dist/
tools/mac.sh e2e               # scratch Jellyfin 12.3 container, 21 checks
tools/mac.sh e2e --no-plugin   # the same checks without the plugin: must fail
tools/mac.sh e2e --extra-track /path/on/the/mac/track.mp3   # also time the task on a real file
```

When the Mac is away, `tools/local.sh test|build|e2e` runs the same steps in Docker on the Linux
box itself: 2 CPUs and 6 GB per container, no swap, one step at a time under
`/tmp/wf-heavy.lock`.
`tools/test_deploy.sh` tests `tools/deploy.sh` with stand-ins for ssh, curl and systemctl.

The unit tests cover the peak computation, the AU reader, the ffmpeg command (with a stand-in
ffmpeg script: arguments as received, priority, failure, timeout, cancellation), the store
(file format, rounding, staleness), the task, the clean-up, the endpoint's 404 cases and
`/Waveform/Info`.

`e2e/run_e2e.py` generates a small music library with known loud and quiet sections (an MP3,
a FLAC whose name has spaces, both quotes and a colon, a mono FLAC, a stereo FLAC with a louder
right channel, a file that is not audio), runs the task through the API and checks the
endpoint: `/Waveform/Info` (200 before the task ran, both casings, for a user who sees no track,
401 without a token), sample counts, levels, both casings, 404 for an unknown id, an album, a
user without access to the library, and before the task ran, 401 without a token, re-analysis
after a file changes, and deletion of the waveform when a track is removed.

Targets Jellyfin **12.3** (`Jellyfin.Controller` 12.3.0, `targetAbi` 12.3.0.0, .NET 10). The
end-to-end test uses the image `jellyfin/jellyfin:12.3.20261023-013714`.

## Install by hand

1. `tools/mac.sh build` (or `dotnet publish Jellyfin.Plugin.Waveform -c Release -o out`).
2. Create `<config>/plugins/Waveform_1.1.0.0/` on the server and copy
   `Jellyfin.Plugin.Waveform.dll` and `meta.json` into it. Delete the folder of any older
   version (`Waveform_1.0.0.0/`), so the server does not load two.
3. Restart Jellyfin. The plugin shows as **Waveform** under Dashboard → Plugins, and the task
   under Scheduled Tasks → Library.

To remove it, delete that folder and restart; the waveforms stay in
`<config>/plugins/Jellyfin.Plugin.Waveform/` until deleted by hand. `tools/deploy.sh` does the
install or removal (`--remove`) on the author's own server.

## Licence

GPL-3.0, like Jellyfin.
