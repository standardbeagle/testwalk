---
title: Failure-first scheduling
description: testwalk orders a driver tier's tests so a red change turns red in seconds, not at the end of the suite.
---

A driver tier runs its likeliest failures first. If your change broke something, you hear about it in the first
seconds of the run, not after the suite's slowest tests.

testwalk sorts every test into the first bucket that matches:

1. **Unknown.** No history yet (a new or renamed test), or its file is one the change touched.
2. **Recent failure.** It failed in one of its last 5 runs, and is not a known flake.
3. **Related.** The changed files reach it, through the driver's `graph` (imports, includes, package
   dependencies) or the project's module map.
4. **Flake.** Marked flaky. It runs early, so if it fails it is retried and labelled before the long tail.
5. **Everything else**, longest first.

Inside buckets 1 to 4, tests are ranked by **chance of failing per second**: a quick test that is likely to
fail runs before a slow one. Recent results weigh most (each counts 0.7 times the next newer one). The order
depends only on the history and the change, so the same inputs give the same order.

## The change

The changed files are the difference between the base and your working tree, committed or not, plus untracked
files. The base is `--base <ref>`, else the merge base with `origin/HEAD` (or `origin/main`), else `HEAD`.

## The history

testwalk keeps one small JSON file per repository under `~/.local/state/testwalk/history/`, shared by every
clone and worktree of it. It holds the last 20 results per test and prunes itself (45 days unseen, or past
50,000 records). History is advice: a history that does not read starts afresh, and never fails a run.

```sh
testwalk history              # likeliest to fail first
testwalk --no-history         # ignore it for this run
testwalk --no-schedule        # run in the driver's own order
testwalk --fail-fast          # stop a driver tier after the first batch with a real failure
```

The full rules are in the [scheduling reference](/testwalk/reference/scheduling/).
