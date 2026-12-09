# Contributing

Thank you for helping. These are the same courtesies this project keeps with other projects'
maintainers; they keep a review short.

## Before you start

- **A feature: open an issue first**, so that we can agree on it before you write code.
- **A bug: a pull request directly** is welcome.
- Read [CLAUDE.md](CLAUDE.md): it holds the rules the code follows (tests first, how to build
  and test, versions).

## The change

- **One bug per pull request**, with the smallest diff that fixes it, in the repository's own
  style, and no unrelated change. Every hunk outside the tests must be justifiable in one line.
- **A regression test that fails on `main` for the reason the PR states**, and passes with the
  fix. Run the whole suite: no new failure. `tools/local.sh test` runs it on any Linux with
  Docker and `flock`; anywhere else with Docker, from the repository's root:

  ```bash
  docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_ROLL_FORWARD=Major -v "$PWD:/src" -w /src \
    mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff \
    dotnet test Jellyfin.Plugin.Waveform.Tests
  ```

  (`tools/mac.sh` needs the author's own machine.) CI runs the unit tests and the end-to-end
  test on every supported Jellyfin version on your pull request; `e2e/run_e2e.py --watcher`
  runs the latter yourself, in Docker.

## The pull request's text

Short, and keeping three things apart, each labelled:

- **Today:** what happens now (the bug).
- **Expected:** what should happen.
- **How:** the mechanism of the fix.

Then the tests, then any limits, numbered, each starting with its status: "New in this PR:" or
"Pre-existing on main:".

- **Words with one reading**: "higher", "behind" or "after" can mean two things (a bigger number
  or further up a page; later in time or further along), so name the axis instead ("further into
  the track", "more recent"). Use the project's own terms (the README's and `docs/DESIGN.md`'s),
  and real examples, checked, never hypothetical.
- **AI assistance is welcome, and disclosed**: one line at the end of the body naming the
  model(s) used. You must understand every change and be able to explain it; no unreviewed dumps.

## Answering a review

- **One commit per point** raised. A fix to one of those new commits, before you push, is folded
  into it (`git commit --fixup`, then `git rebase -i --autosquash` over the unpushed commits), so
  that the push is a fast-forward: never a force-push once the review has started.
- **Update the PR's text** when a fix makes any of it untrue.
- **Be brief and kind with the maintainer's time**: thank them for the specific thing they did.
