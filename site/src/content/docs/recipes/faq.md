---
title: FAQ
description: Common questions about testwalk.
---

### Does it replace my test framework?

No. Your tests stay in xUnit, Go's testing package, GoogleTest, Vitest, Playwright or whatever you use. testwalk
decides the order, runs them through a driver, provides per-run services, and judges the result.

### Which platforms?

Linux. testwalk uses `setsid` and process groups to tear down everything a run started.

### Do I need statewalk?

Only for the models tier. Driver and command tiers work without it.

### Do I need tman?

No. testwalk runs on its own. Inside a [tman](https://github.com/standardbeagle/tman) run, the containers it
starts carry the run's label, so tman can remove them if the run dies.

### What is a flake here?

A test that fails, then passes when run again alone. testwalk labels it, remembers it, reports it, and does not
fail the tier for it. Set `flake-retries 0` on a tier to turn retries off.

### Why is a failed run sometimes `unreadable` instead of `fail`?

`unreadable` (exit 2) means testwalk could not judge your change: a driver crashed, the app never came up, or the
run was stopped. It keeps harness problems from being reported as product bugs.

### What does the history store, and where?

Per test: its last 20 outcomes, a moving mean of its time, its file and its flake mark. One file per repository
under `~/.local/state/testwalk/history/`. It prunes itself. `testwalk history` prints it; `--no-history` ignores
it.

### Why are the environment variables called `WORKTRACK_TEST_*`?

testwalk began as the test runner inside worktrack, and kept its file format and environment names so existing
projects run unchanged. A repository outside worktrack names its file `testwalk.kdl`.

### How do I write a driver for another language?

See [Write your own driver](/testwalk/drivers/custom/). Any program that reads and writes JSON lines works.
