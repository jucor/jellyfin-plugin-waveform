# Waveform for Jellyfin

A Jellyfin plugin that computes the waveform of every music track on the server,
so that music clients can use it, e.g. drawing them in their seekbar. The first
intended use is [Finamp](https://github.com/finamp-app/finamp) through
[PR](https://github.com/finamp-app/finamp/compare/redesign...jucor:finamp:waveform-seekbar);
any other app can use it too.

Thanks to [@FrenchGithubUser](https://github.com/FrenchGithubUser), who wrote
the original pull request to the Jellyfin server
([jellyfin/jellyfin#13486](https://github.com/jellyfin/jellyfin/pull/13486)), and to [@gnattu](https://github.com/gnattu), the Jellyfin maintainer who reviewed that work and suggested [the JSON object](https://github.com/jellyfin/jellyfin/pull/13486#discussion_r1947263836) for
[peaks and constant time](https://github.com/jellyfin/jellyfin/pull/13486#discussion_r1945418193).

Since [we are ](https://arxiv.org/abs/2605.16706v2)  [in the middle of](https://arxiv.org/abs/2603.27249v4) an
[open-source](https://docs.kernel.org/process/generated-content.html)
[PR-AIpocalypse](https://arxiv.org/abs/2607.04003) that is
[flooding maintainers](https://www.theregister.com/databases/2026/12/08/sqlite-3550-ends-the-databases-entirely-human-written-run/5315367),
a plugin seemed a better way to preserve everyone's sanity -- thanks to Jellyfin devs for their plugin support!

Developed with Claude Code, Opus 5.5, effort Extra. 

## Install

Alpha (versions 0.x). Needs Jellyfin 10.11.0 or later, and has been tested on 10.11.0 to 12.4
(Linux, in Docker, on arm64 and amd64); not tested on Windows, testers welcome!

1. Dashboard → **Plugins** → **Manage Repositories** → **New Repository**. Name it `Waveform`,
   with the **Repository URL**
   `https://raw.githubusercontent.com/jucor/jellyfin-plugin-waveform/main/manifest.json`.
2. **Plugins** → **Available** → **Waveform** → install.
3. Restart Jellyfin.

That's it. The waveforms are then computed in the background, by the scheduled task **Compute
audio waveforms**: the first pass over a large library takes hours, recently played tracks first,
and new tracks are done a minute after they arrive, as are tracks whose file is rewritten (new
tags or lyrics).

- **Settings** (Dashboard → Plugins → Waveform): two options, both on by default. One computes the
  waveforms of new tracks, and of rewritten ones, a minute later; the other also starts Jellyfin's own
  **Audio Normalization** task for them on the spot -- disable to wait for Jellyfin's own daily schedule.
- To **update**, go to**Plugins** → **Waveform** → **Revision History** and install the new version. No auto-update.
- To **remove** it: **Plugins** → **Waveform** → **Uninstall**, then restart Jellyfin. The
  computed waveforms stay in `<config>/plugins/Jellyfin.Plugin.Waveform/` until you delete it.
- To **install by hand**: see the [design doc](docs/DESIGN.md#install-by-hand).

## API

Three routes, for any signed-in user (a Jellyfin token), for tracks that user may see:

- `GET /Waveform/{itemId}`: the waveform, as the peak level of each 0.1 s of audio, from 0 to 1.

  ```json
  {"SampleDuration": 0.1, "Samples": [0.012, 0.318, 0.801, 0.795, ...]}
  ```

  **404** until the track has been analysed: the app then shows its usual seek bar.
- `GET /Waveform/{itemId}/Loudness`: the loudness of each 0.1 s, in LUFS (EBU R128 momentary loudness), for client apps that would rather draw what the ear hears than the signal's peaks.
- `GET /Waveform/Info`: answers 200 whenever the plugin is installed, so client apps can decide whether to enable rendering.

The waveform's format (a JSON object with the sample duration and the samples, a constant time
per sample, peaks rather than RMS) is as designed by Jellyfin maintainer
[@gnattu](https://github.com/gnattu) in the review of jellyfin/jellyfin#13486:
[the JSON object](https://github.com/jellyfin/jellyfin/pull/13486#discussion_r1947263836),
[peaks and constant time](https://github.com/jellyfin/jellyfin/pull/13486#discussion_r1945418193).

Everything else (every answer of each route, how and when tracks are analysed, the settings in
detail, the constants, building and testing, versions) is in the
[design doc](docs/DESIGN.md).

## Licence

GPL-3.0, like Jellyfin's plugin template.
