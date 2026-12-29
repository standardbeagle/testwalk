---
title: FAQ
description: Common questions about testwalk.
---

### Does it replace my test framework?

No. Your tests stay in xUnit, Go's testing package, GoogleTest, Vitest, Playwright or whatever you use. testwalk
decides the order, runs them through a driver, provides per-run services, and judges the result.

### Which platforms?

`testwalk` runs test tiers on Linux, where it uses `/proc`, `setsid`, and process groups to find and stop everything a
run started. On Windows, run it inside WSL2 (`wsl --install`). On a Mac, run it in a Linux container or virtual
machine.

On macOS and Windows you can run `testwalk init models`, `statewalk check` and `statewalk run --driver` directly. See
[Install](/testwalk/start/install/).

### Can I use it with Python, Java, Ruby, PHP or another language?

Yes. Your existing tests run as they are: put your usual command in a tier, and the tier fails when the command does.
Built-in test drivers for .NET, Go, GoogleTest, CTest, Vitest, Playwright, and Rust add ordering and per-test results, and
you can [write one](/testwalk/drivers/custom/) for another framework.

A model's driver is a separate small program that talks to your app over HTTP or its commands, so it does not have to use
the app's language. `testwalk init models` creates a Python driver for Python, Java, Ruby, PHP, Elixir, and Swift projects,
and `testwalk init models python` creates one anywhere.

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

### How do I write a driver for another language?

See [Write your own driver](/testwalk/drivers/custom/). Any program that reads and writes JSON lines works.
