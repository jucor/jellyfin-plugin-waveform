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
  fix. Run the whole suite (`tools/local.sh test`, or `tools/mac.sh test`): no new failure.

## The pull request's text

Short, and keeping three things apart, each labelled:

- **Today:** what happens now (the bug).
- **Expected:** what should happen.
- **How:** the mechanism of the fix.

Then the tests, then any limits, numbered, each starting with its status: "New in this PR:" or
"Pre-existing on main:".

- **Words with one reading**: "higher", "behind" or "after" can mean two things (a bigger number
  or further up a page; later in time or further along), so name the axis instead ("further into
  the track", "more recent"). Use the project's own terms (the README's), and real examples,
  checked, never hypothetical.
- **AI assistance is welcome, and disclosed**: one line at the end of the body naming the
  model(s) used. You must understand every change and be able to explain it; no unreviewed dumps.

## Answering a review

- **One commit per point** raised. A fix to one of those new commits, before you push, is folded
  into it (`git commit --fixup`, then `git rebase -i --autosquash` over the unpushed commits), so
  that the push is a fast-forward: never a force-push once the review has started.
- **Update the PR's text** when a fix makes any of it untrue.
- **Be brief and kind with the maintainer's time**: thank them for the specific thing they did.
