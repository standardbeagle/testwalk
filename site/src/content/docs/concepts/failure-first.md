---
title: Failure-first scheduling
description: How testwalk orders a driver tier's tests so that a failing change shows its first failure early in the run.
---

A driver tier runs the tests most likely to fail first. When your change breaks a test that is new, recently
failing or reached by the changed files, that failure is reported before the long tail of other tests. The whole
run takes as long as before: every test still runs, and only the order changes. To leave the others out while you
work, use [`testwalk --reached`](/testwalk/reference/cli/#testwalk---reached), which
needs testwalk 0.8.0.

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

## Batches

The ordered tests run in batches of about 20 seconds each (`batch-target` in the tier, `--batch-target` on the
command line; longer by itself in a long suite, about four batches a slot), sized from the history's seconds per
test. A batch ends at a bucket boundary, a driver's group (a .NET test class, a Go package) stays together, and a test with no history counts as long. Since 0.9.0, a Go
package with slow tests is cut in two, so that its quick tests run ahead of them. A driver that can
(the .NET one) runs several batches at once, each in its own process with its own `TMPDIR` and `TESTWALK_BATCH`
name (the Go one too, since 0.9.0); a batch whose process dies or stalls is run again elsewhere, never counted as failed. Details are in the
[scheduling reference](/testwalk/reference/scheduling/#batches).

Since 0.9.0, on Linux, each batch is booked with the cores and memory its tests used in earlier runs. Tests that mostly wait for a timer or a
network then run beside others, computing ones stay within your cores, and testwalk names the ones that wait
([details](/testwalk/reference/scheduling/#what-a-batch-is-booked-with)).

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
testwalk --reached            # since 0.8.0: run only what the change reaches
```

The full rules are in the [scheduling reference](/testwalk/reference/scheduling/).
