---
title: The models tier
description: The models tier checks a lifecycle model, then drives your running app through each transition and each pair of transitions it allows, and through refusal probes for what it forbids.
---

A unit test checks the sequence of actions it was written for. Some bugs need a particular sequence: restore a
member who was removed *before* they ever signed in; search while a reindex is finishing; restart the daemon while
a proxy is half registered. A model lists the states and the actions allowed in each, so scenarios that reach
those orders can be generated from it and run.

The **models tier** checks a model of those lifecycles, then drives the real app through each transition and
each pair of transitions the model allows, each reached by the shortest route from the start, and through refusal
probes that try actions the model forbids. After each step it asks the app what
state it is in and compares. A mismatch fails the scenario, and statewalk can replay the
model's shortest path to see whether it recurs.

```kdl
tier "models" {
  needs "serve"
  statewalk "check" "members.kdl"
  statewalk "gen" "members.kdl" "--out" "out/features"
  statewalk "run" "members.kdl" "out/features" "--driver" "python3 driver.py" "--refusals"
}
```

It is three pieces:

1. **A model** in KDL: machines, states, actions, who may take them, and invariants.
   [statewalk](/testwalk/models/statewalk/) checks it, explores every reachable state, and exports TLA+ for TLC.
2. **Scenarios** that `statewalk gen` writes from the model: one per transition and one per pair of transitions,
   each reached by the shortest route from the start, and refusal scenarios that try actions the model forbids.
   You don't write them by hand.
3. **A driver**: a small program that turns `perform invite on jeff as sally` into an HTTP call (or a click, or a
   function call) and answers `observe jeff` with the state the app shows. Any language.

testwalk runs these as one tier beside your others. Each scenario is a test: it joins the run's verdict and
history, and a failing scenario is reported as soon as statewalk returns it, with statewalk's expected/observed
table, the shortest path to it, and the `testwalk --select` command that replays it alone. A driver that cannot reach the app
ends only its own node: the rest of the tier runs, what did not run is listed `NOT RUN`, and with no product
failure the tier is `unreadable` rather than failing your change. statewalk's coverage report goes to
`.testwalk/coverage/<tier>/<model>.json` in your repository, and the run prints the path.

## Why a model finds what tests miss

Each unit test adds one sequence. Each rule in a model adds every sequence that uses it. The sample in the [tutorial](/testwalk/start/tutorial/) has seven unit tests, one per handler and the
restore of a member who had signed in. They pass. Its model has six actions on two members: 36 reachable states, 18
transitions, 192 transition pairs and 52 refusal probes. One of those pairs, *remove an invited member, then
restore them*, brings back a person who never signed in as active.

## Found in our own tools

Before testwalk was public we wrote models for our own projects: [lci-cpp](https://github.com/standardbeagle/lci-cpp/pull/15),
a C++ code indexer; [agnt](https://github.com/standardbeagle/agnt/pull/13), a Go dev proxy; race models for
[tman](https://github.com/standardbeagle/tman/pull/50), a process runner; and a private web app whose restore bug
the tutorial's sample reproduces. [Found in our own tools](/testwalk/start/our-own-tools/) says what each found, and how, with
links to the fixes.

## What a model proves

A model that is only checked says nothing about your app. Each run counts three kinds apart, in its output and in the result's `models`:

- **driven**: a driver ran the model's scenarios on your app. What passed holds for the app, as far as the driver reaches its real code.
- **undriven**: the model describes your app and nothing drove it. It is sound, and says nothing about the app.
- **concept**: the model thinks a design through (`model "lease-idea" kind="concept"`). It never says anything about the app.

An app model that nothing drives **fails the tier**, from its first commit. A concept model never fails for having no driver. Models that had none
when the rule came go on a list in `testwalk.kdl`, one `known-undriven "models/order.kdl"` each. They pass with a mark, and the list may only get
shorter: a model added to it fails. The rules are in
[docs/config.md](https://github.com/standardbeagle/testwalk/blob/main/docs/config.md#what-a-model-proves).

## Node kinds

| node | does |
|---|---|
| `statewalk "check" <model>` | validate the model and explore every reachable state; fails on a violated invariant, a deadlock, or a truncated exploration |
| `statewalk "tlc" <model>` | export to TLA+ and model-check with TLC in a container |
| `statewalk "gen" <model> "--out" <dir>` | write the scenarios a later `run` node reads, so they are never stale |
| `statewalk "run" <model> <features> --driver "<cmd>"` | run scenarios against the app; one test per scenario |
| `tlc <module.tla>` | TLC on a hand-written TLA+ module, one test per config ([TLC on TLA+](/testwalk/models/tlc/)) |
| `kw "check"\|"verify"\|"conform"\|"diff" <app.kw>` | a kw app's claims ([kw](/testwalk/models/kw/)) |

## Start a model

`testwalk init models` writes a starter lifecycle model, a statewalk driver skeleton for your stack (.NET, Node,
Go, Rust, or Python driving a C++ binary) and a `models` tier that checks the model and drives the app:

```sh
testwalk init models --name order      # the stack is found from the repository's files, or name it: init models go
```

For Python, Node and Go the driver comes with a kit, `statewalk_io.py`, `.mjs` or `.go` beside it. The kit reads
statewalk's requests, calls your functions and turns an exception into a fault. It is a file in your repository, not a package.

- **Replies:** each function takes the request and returns `done()`, `refused(code)` or `unsupported(why)`; `observe` returns
  `ok(state)` (`State(name)` in Go).
- **Waiting:** `wait_until("the job to end", read, holds, limit=10)` reads until `holds(value)`, and at the limit fails with
  the last value it saw. It is `waitUntil` in Node and `WaitUntil` in Go.
- **Time:** give your app a `Clock`'s `now`, `set` it in `reset`, and serve with `advance=clock.advance`. An action with
  `clock by="PT31S"` in the model then moves the app 31 seconds on, with no sleep.

The skeleton answers `unsupported` until you write each binding against your app's public surface, so the tier fails until
the driver reaches your app.

## Every commit: testwalk fast

`testwalk fast` runs only the static checks a change reaches (`statewalk check` and `tlc`, `kw check` and
`verify`, `tlc` nodes, and any tier marked `fast #true`), with no build. It was measured at 0.3 to 4.5
seconds, so it fits in a pre-commit hook. A tier's `watch "<glob>"` names the paths that reach it. `testwalk hook install` makes it a git
pre-commit hook that judges the staged files:

```sh
testwalk hook install     # .git/hooks/pre-commit runs: testwalk fast --staged --events none
testwalk fast --all       # everything fast, whatever changed
```

`git commit --no-verify` skips it once; `testwalk hook uninstall` removes it.
