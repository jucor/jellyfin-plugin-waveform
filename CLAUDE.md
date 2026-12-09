# Working on this repository

Rules for any agent or person editing it, each with the reason in one line. The README and
`docs/DESIGN.md` say what the plugin does; this file says how to change it.

## Evidence

- **Read Jellyfin at the tag the target server runs** (`git -C <jellyfin clone> show v12.3:<path>`)
  and cite `file:line` for every claim about Jellyfin's behaviour. Why: its behaviour changes
  between versions, and mistakes here have come from memory or from `master`.
- **Never state how code behaves without reading it** (ours, Jellyfin's, a library's); if it
  cannot be read, test it or say so. Why: a confident guess is how wrong comments got in.

## Tests

- **Test first.** Write the test, run it and show it failing on its own assertion (RED) against
  code that exists but behaves the old way, then implement (GREEN). Why: a test that never failed
  proves nothing, and a crash or a compile error is not a RED.
- **Fixture values differ from every default and fallback** (a quiet period of 7 s, not 60).
  Why: a test must not pass by coincidence.
- **On Julien's machines, build and test only through `tools/local.sh test|build|e2e`** (capped
  Docker under `/tmp/wf-heavy.lock`) **or `tools/mac.sh`** (his MacBook); never a bare `dotnet`
  there, and one heavy job at a time. Why: the Linux box is shared and runs hot. Elsewhere,
  CONTRIBUTING.md says how to test.
- The tools have their own tests, with stand-ins and no network: `tools/test_deploy.sh`,
  `tools/test_release.sh`, `uv run --no-project python tools/test_live_check.py` and
  `e2e/test_versions.py`. Why: a script that touches the NAS or GitHub must be tested without them.
- **CI (`.github/workflows/ci.yml`) runs all of it on every push**: unit tests and the build in
  the pinned SDK image, the tools' tests, and `e2e/run_e2e.py --watcher` on every Jellyfin of
  `e2e/versions.json` the build's targetAbi allows, in Docker, and natively on Windows on the
  latest. Change that list there, nowhere else. Why: one list, and `tools/release.sh` publishes
  only a commit CI passed on.

## Code

- **Smallest diff, in the repository's own style**: comments that say why, XML docs, braces,
  names like the neighbouring files'. Why: every hunk must be readable and justifiable.
- **Every tunable is a named constant in `Tunables.cs`**, documented in the table of
  `docs/DESIGN.md`. Why: one place to find and change them.
- **No user-facing setting without a visible label and a one-line explanation on the settings
  page**, nothing hover-only. Why: a user must see what each control does without hunting.
- **The plugin never writes a loudness value or gain of its own**: levels live only in
  Jellyfin's database, written by Jellyfin's Audio Normalization task, which the plugin may only
  queue or cancel. Its loudness curve (`/Waveform/{itemId}/Loudness`) is seek-bar data, never
  called a gain. Why: one source of truth for volume levels, Jellyfin's.

## One DLL for every supported Jellyfin

- **Build against the lowest supported server**: .NET 9, `Jellyfin.Controller` 10.11.0,
  `targetAbi` 10.11.0.0. Why: a server fails to load a plugin that references newer assemblies
  than its own (PluginManager.LoadAssemblies, GetTypes), and its catalogue leaves out a version
  whose targetAbi is above its own; 12.x loads a .NET 9 DLL.
- **No API newer than 10.11.0's without a shim in `JellyfinCompat.cs`**, reached by reflection
  (as `GetUsers()`, which 10.11.9 made of the `Users` property). Why: a call compiled against one
  side of a change is missing on the other.
- **Sqlite and every other assembly the server supplies, no newer than the lowest server's**
  (`Microsoft.Data.Sqlite.Core` 9.0.10, as Jellyfin 10.11.0 ships it, `ExcludeAssets="runtime"`;
  `.Core` because the full package's native SQLite fails NuGet's audit, GHSA-2m69-gcr7-jv3q, and
  the plugin never ships it). Why: the server's own copy is the one that loads.
- **10.11 is frozen when 12.x first needs its own build** (docs/DESIGN.md, Versions): the last
  10.11 build stays in `manifest.json`, then only 12.x builds are released, no 10.11 fix.
  `tools/release.sh` refuses a 10.11 entry numbered above the newest 12.x one. Why: a 12.x
  server installs the highest version it can run, the 10.11 build included.
- **refcheck and the e2e matrix on every release** (`tools/refcheck.sh`, `e2e/run_e2e.py
  --watcher`; CI runs both on every version of `e2e/versions.json`). Why: they catch a missing
  member before a user does.

## Versions

- **Alpha: versions are 0.x, four parts** (`0.4.5.0`), set in the csproj and `meta.json`
  together. The builds numbered 1.0.0.0 to 1.4.2.0 are the same line read with major 0
  (1.3.0.0 is 0.3.0.0). Why: the plugin is not stable yet.
- **Bump the version whenever the plugin's source or embedded files change** (the settings page
  is embedded), not for a commit that leaves them alone, though the DLL then differs by the
  commit it embeds. Why: Jellyfin tells versions apart by number only.

## The live server (Julien's NAS)

- **Deploy only with Julien's yes**, through `tools/deploy.sh`, which refuses while anyone plays
  or a task runs; restarting over paused players needs his explicit go. Why: the server is in use.
- **Run the live check (`tools/live_check.py plan`) before turning on anything that writes
  Jellyfin's database**. Why: unit tests use mocks; only the live check shows what a real save does.
- **Releases go through `tools/release.sh`**; its public steps (GitHub release, pushing
  `manifest.json`) need Julien's yes. Why: what is published is installed by others.

## Repository

- **Never commit database copies, tokens or `.live/`**: the repository is public. The live check
  keeps its copies in `/tmp/wf-live`. Why: `jellyfin.db` holds device tokens and API keys.
- **Every change gets an adversarial review before it ships**, by a reviewer given the code, not
  the author's conclusions. Why: every round so far found something the author had missed.
- **Commits are atomic and logical**: a subject like the history's and a body that says why. An
  agent's commits end with its `Co-Authored-By:` trailer, as the history's do; people's need
  none. Why: each commit must stand on its own, and say who wrote it.

## Known Jellyfin 12.3 limits (documented, not worked around)

- **Audio Normalization saves only when it measured more than one item in a library**
  (`toSaveDbItems.Count > 1`, AudioNormalizationTask.cs:140, :160, :185, :202): a lone new track
  is measured, then dropped.
- **`ProviderManager.RefreshArtist` only revalidates the folders of albums already linked to the
  artist** (ProviderManager.cs:1259-1280): an album re-added for an artist with no other album is
  found by refreshing its parent folder, not the artist.
