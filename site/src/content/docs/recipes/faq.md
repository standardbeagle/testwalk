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

`testwalk init models` and `statewalk` itself (`statewalk check` and `statewalk run --driver`) already work directly
on macOS and Windows. See [Install](/testwalk/start/install/).

### Is there something for Python, Java, Ruby, PHP, or another language?

Yes. For lifecycle models, `testwalk init models` recognizes Python directly (`pyproject.toml`, `setup.py`,
`manage.py`, or `requirements.txt`). For Java, Ruby, PHP, Elixir and Swift it writes a Python
driver under `models/driver/` that uses your app from outside, over its HTTP API or its commands. For anything else, name
it: `testwalk init models python`.

For your existing test suite, any test command works in a command tier in `testwalk.kdl`. Built-in drivers cover
.NET, Go, GoogleTest, CTest, Vitest, Playwright, and Rust ([Drivers](/testwalk/concepts/drivers/)), and you can add
history-based ordering and live failure reporting for another language by writing a small JSON-lines driver
([Write your own driver](/testwalk/drivers/custom/)).

To try it in a few minutes, run `testwalk init models` in your repository and check one entity's lifecycle.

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
