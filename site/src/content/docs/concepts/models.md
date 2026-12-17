---
title: The models tier
description: Check your running app against a lifecycle model, and find the state bugs that hand-written tests never reach.
---

A unit test checks the sequence of actions it was written for. Some bugs need a particular sequence: restore a
member who was removed *before* they ever signed in; search while a reindex is finishing; restart the daemon while
a proxy is half registered. A model lists the states and the actions allowed in each, so every such sequence up to
a given length can be generated and run.

The **models tier** checks a model of those lifecycles, then drives the real app through every transition and
every pair of transitions the model allows, and every attempt it forbids. After each step it asks the app what
state it is in and compares. A mismatch fails with the shortest path that reproduces it.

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
2. **Scenarios** that `statewalk gen` writes from the model: one per transition, one per pair of transitions, one
   per forbidden attempt. You don't write them by hand.
3. **A driver**: a small program that turns `perform invite on m1 as olive` into an HTTP call (or a click, or a
   function call) and answers `observe m1` with the state the app shows. Any language.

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

Before testwalk was public we pointed the models tier at our own projects:

<div class="tw-numbers">
<div><strong>6</strong><span>bugs in a C++ code indexer, one a use-after-free when a search ran while a reindex finished</span></div>
<div><strong>3</strong><span>bugs in a Go dev proxy, including proxies lost on a daemon restart</span></div>
<div><strong>1</strong><span>wrong rule in a web app, behind 8 failing paths: a restore that brought back a never-signed-in person as active</span></div>
</div>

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
Go, Rust, or Python driving a C++ binary) and two tiers: `models` (check and tlc) and a named-only `models-run`
that drives the app:

```sh
testwalk init models --name order      # the stack is found from the repository's files, or name it: init models go
```

The skeleton answers `unsupported` until you write each binding against your app's public surface, so nothing
reports passed before it is checked.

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
