---
title: Command line
description: Every testwalk command and option.
---

```
testwalk [--tier <name>,...] [--select <item>...]   run the tiers
         [--fail-fast] [--no-schedule] [--no-history] [--resume] [--base <ref>] [--batch-target <duration>] [--slots <n>] [--events stdout|none]
         [--notify beagleterm[=<to>]] [--notify-command <shell>]
testwalk --reached [--base <ref>] [--tier ...]      run only the tests and models a change reaches
testwalk history [--tier <name>] [--json]           what the history says, likeliest to fail first
testwalk stats [--json] [--since <ref|date>]        the runs recorded here, per tier; with a ref, that commit against HEAD
testwalk stats --at <ref>...                        print the commands that measure an older commit
testwalk kills <folder> [--json]                    which test catches which fault
testwalk driver <name>                              serve a built-in driver on stdin/stdout
testwalk reap                                       tear down what dead runs left
testwalk init dotnet|ts                             write a platform adapter into the repository
testwalk init models [<stack>] [--name <entity>]    scaffold a lifecycle model, a driver and the models tier
testwalk init models <language> --seams             write pause points for models that stop the code between two steps
testwalk fast [--staged] [--all]                    only the model checks and fast tiers a change reaches
testwalk hook install|uninstall                     a git pre-commit hook running `testwalk fast --staged`
testwalk services up|status                         this host's shared test services
testwalk --version
```

## Running tiers

| option | does |
|---|---|
| `--tier a,b` | run only these tiers (a `named-only` tier runs only when named) |
| `--select <item>...` | run only the tests of a file or folder, or those a name matches ([below](#what---select-takes)); takes the rest of the line |
| `--reached` | (since 0.8.0) run only what the change reaches, and say what was left out ([below](#testwalk---reached)); not with `--select`, `--no-schedule`, `--no-history` or `--resume` |
| `--fail-fast` | stop a driver tier after the batch with its first failure that is not a flake |
| `--no-schedule` | run a driver tier in the driver's listed order |
| `--slots <n>` | how many batches of a `parallel` driver run at once, for every tier (default each tier's `slots`, else as many as fit by their measured cores and memory, else half the cores) |
| `--batch-target <duration>` | the duration each driver batch aims at, for every tier (default each tier's `batch-target`, else `20s`) |
| `--no-history` | neither read nor write the history, and add no line to the file of runs |
| `--resume` | go on from a run of the same inputs that was cut short: only the tests it had not proved run ([details](/testwalk/reference/scheduling/#going-on-from-a-run-that-was-cut-short)) |
| `--base <ref>` | the change is what differs from `<ref>` (default: the merge base with `origin/HEAD`); `known-undriven` is compared with it too |
| `--events none` | leave stdout to the result line alone |
| `--notify beagleterm[=<process>]` | post each failure to BeagleTerm |
| `--notify-command '<shell>'` | run a command per failure, with the event JSON on stdin |

Options come before `--select`, which takes the rest of the line.

## What --select takes

```
testwalk --select web/src/cart.test.ts            the tests in a file
testwalk --select tests/Api                       the tests in the files under a folder
testwalk --tier unit --select App.CartTests.Adds  a test, by the name testwalk printed when it failed
```

A path is relative to the directory `testwalk.kdl` is in. In a driver tier a name may also be a part of a test's id.

A tier with a `run` command of its own takes paths and printed names once it declares its runner and its test files:

```
runner "vitest"
tests "web/**/*.test.ts"
```

`runner` is `dotnet`, `go`, `gtest`, `ctest`, `vitest`, `playwright` or `cargo`. Without the two, or a `select` of its own, the tier runs whole.

A tier that holds none of the selected tests does not run, and that is no failure. What only it needs (services, the server,
browsers, its builds) is not started either. The run is `vacuous` when no tier ran a selected test.

## testwalk --reached

It needs testwalk 0.8.0.

A quick check while you work, with builds and services. It does not replace the full run before a merge.

- Driver tiers run the tests that are new, failed recently, sit beside the change, or are reached by it.
- Models tiers run the models of each [module](/testwalk/reference/config/#modules-isolation-selection-and-reach) the change is in,
  and of the modules that use it.
- Other tiers run whole, unless they have a `watch` that the change does not match.

A changed file in no module runs everything, and the run names that file. So does a change git cannot tell. Each tier's line and the
result give how many tests or models were left out, and name the tiers that did not run.
([Details](/testwalk/reference/config/#testwalk---reached-only-what-a-change-reaches))

## Output

- **stderr**: progress, one line per tier, and a `FAIL` line per failure as it happens.
- **stdout**: a `testwalk.event/1` JSON line per failure or flake as it happens, then the result, which is always
  the last line. It counts the tests (`tests`) and, apart from them, the driven, undriven and concept models (`models`).
- **exit code**: the verdict. See [Tiers and verdicts](/testwalk/concepts/tiers/).
- **BeagleTerm**: on a host that has it, each tier is also a check in its Checks panel. `TESTWALK_CHECKS=off` turns
  that off. See [Live notification](/testwalk/concepts/notification/#beagleterms-checks-panel).

## Other commands

- `testwalk history` prints each test with its chance of failing, likeliest first. `--json` for tools.
- `testwalk stats` shows the runs over time. See [below](#testwalk-stats).
- `testwalk kills <folder>` ranks tests by the faults they catch. See [below](#testwalk-kills).
- `testwalk driver <name>` serves a built-in driver on stdin and stdout, for debugging one by hand.
- `testwalk reap` removes what dead runs left: databases, roles, realms, containers, processes.
- `testwalk init dotnet` and `testwalk init ts` write a small adapter that reads the run's environment.
- `testwalk init models [dotnet|ts|go|cpp|rust|python|kw] [--name <entity>]` writes a starter lifecycle model
  (`models/item.kdl` by default), a statewalk driver skeleton, and a models tier that fails until the driver reaches your app. A kw app gets kw tiers
  instead.
  Existing model and driver files are kept; the tiers are added to your test file, or printed for you to merge if it
  already has a `models` tier. `--seams` writes [pause points](/testwalk/models/races/) and a test
  that fails when a normal build contains them: for Go into `internal/seams`, and, since testwalk 0.9.0, for `ts`, `python`,
  `rust` and `cpp` into `models/seams`.
- `testwalk fast` runs only the static model checks and `fast #true` tiers a change reaches, with no build.
  `--staged` judges the staged files; `--all` runs everything fast.
- `testwalk hook install` writes a git pre-commit hook that runs `testwalk fast --staged --events none`;
  `uninstall` removes it. A hook testwalk did not write is left alone.
- `testwalk services up` starts this machine's shared Postgres and Keycloak containers, at the major versions
  the repository's file declares (Postgres 18 and Keycloak 26 without one); `status` shows them. Since testwalk 0.9.0 their CPU limit
  is a quarter of the machine's cores and at least 2, `cpus` in `~/.config/testwalk/test-services.kdl` sets another, and `status`
  shows the limit and how often the service was throttled at it. Each run makes
  its own database, roles and realm inside them, and drops them after. A Keycloak made with other settings than this
  version's is kept, and `up` prints how to make it again.

## testwalk stats

It needs testwalk 0.9.0.

Every run adds one line to a file beside the history: its time, commit, versions, machine, selection and result, and each tier's counts
and times, with the seconds from the start until the first and the last failure were told. No test is named in it, and it stays on your machine. ([All fields](/testwalk/reference/scheduling/#the-runs))

```sh
testwalk stats                       # each tier: runs, failures, median times, cores used, flakes, and how soon a red run told you
testwalk stats --since 2026-12-01    # the runs since a date (UTC)
testwalk stats --since v1.4.0        # the runs since a commit, and that commit against HEAD
testwalk stats --at v1.4.0           # the commands that measure that commit; run them yourself
```

The time to a failure counts from when testwalk was started, builds and waiting included. It is the median over the red runs, and the
table says how many those are. A flake that passed on its retry is no failure.

Machines and numbers of cores are kept apart, as times are only comparable on the same ones. A comparison counts only runs on an
unchanged tree. `--json` prints the same for tools. To bring in a CI job's runs, see
[the record of a run on another machine](/testwalk/reference/config/#the-record-of-a-run-on-another-machine).

## testwalk kills

`testwalk kills <folder> [--json]` says which test catches which fault. It reads the reports of runs you already made. It runs
and deletes nothing.

```
runs/none/                      reports of a run without a fault (none-2, none-3: more of them, to find flaky tests)
runs/drops-guard/               reports of the run with that fault in the product
runs/drops-guard/explain.json   optional: what `statewalk explain --json` said of that run's traces
```

Reports are TRX or JUnit files at the top of each folder. A test counts only when it passes in every run without a fault.
What a run does not show is "not seen", never "catches nothing".

The last lines say how far the ranking carries: each fault is left out in turn, and the kept tests are asked whether they
still catch it. The answer is about these faults only. It is no reason by itself to delete a test.

Exit codes: 0 something was judged, 2 a report does not read, 3 usage, 4 nothing was judged.

The full rules for every node of the file are in [testwalk.kdl](/testwalk/reference/config/).
