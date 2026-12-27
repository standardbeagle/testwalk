---
title: What to use where
description: Where testwalk and statewalk fit today, and what to use when a feature sits outside them.
---

testwalk orders and runs your existing tests with live failure output, and statewalk checks lifecycle and concurrency models against your real app.

## Platforms

| You want to | Today, use this |
|---|---|
| Run `testwalk` test tiers on macOS or Windows | Run `testwalk` in WSL2 on Windows, or in a Linux container or VM on a Mac; `testwalk init models` and `statewalk` itself run directly on macOS and Windows ([Install](/testwalk/start/install/)). |

## Languages and drivers

| You want to | Today, use this |
|---|---|
| Write a statewalk driver without hand-coding the protocol loop | Use `Statewalk.DriverKit` on .NET, or start from the driver skeleton `testwalk init models` writes for Node, Go, Rust, or Python ([The models tier](/testwalk/concepts/models/)). |
| Poll and wait for async work inside a driver | Put a small wait-with-timeout helper in your driver under `models/driver/`, or use `SeamControl.SettleAsync` when driving .NET code with pause points ([Finding races with pause points](/testwalk/models/races/)). |

## Races and time

| You want to | Today, use this |
|---|---|
| Control time in model runs without sleeping | Mark the model's time step as `clock`, and have the driver move your app's test clock when it gets `advance` ([The models tier](/testwalk/concepts/models/)). |
| Add pause points in Python, Node, Rust, or C++ | Follow the build-flag or macro pattern shown for C++ so pause points stay out of release builds, or use `Statewalk.Seams` on .NET and `testwalk init models go --seams` on Go ([Finding races with pause points](/testwalk/models/races/)). |
| Pause a step inside another process | Use `SeamDirectory` from `Statewalk.Seams` on .NET, or pass a shared directory through environment variables and coordinate with marker files in other languages ([Finding races with pause points](/testwalk/models/races/)). |
| Start two actions at the same time and accept either valid order | Model each concurrent actor as its own machine and drive the interleavings one step at a time with pause points ([Finding races with pause points](/testwalk/models/races/)). |
| See race-detector findings as individual test results | Run `go test -race` or a ThreadSanitizer build as a command tier in `testwalk.kdl` so any race fails the tier ([Tiers and verdicts](/testwalk/concepts/tiers/)). |
| Guarantee every internal thread order was tried on an unchanged program | Use [pause points](/testwalk/models/races/) alongside your language's race detector in a testwalk tier, because a black-box driver cannot see internal threads and the orderings grow too fast to exhaust. |

## Rules and data

| You want to | Today, use this |
|---|---|
| Use subtraction, multiplication, or aggregates in model expressions | Keep statewalk guards to `+` and comparisons, or express the richer rule in hand-written TLA+ and run it in a `tlc` node ([TLC on TLA+](/testwalk/models/tlc/)). |
| Check calculated values like prices or taxes | Keep the formulas in unit or property tests in a testwalk tier, and use the model for the state transitions around them ([The models tier](/testwalk/concepts/models/)). |
| Run `statewalk explain` or `statewalk serve` with every data feature | Treat `statewalk check`, `gen`, and `run` as the source of truth when a model uses data expressions that `explain` or `serve` skips ([statewalk](/testwalk/models/statewalk/)). |
| Check `eventually` properties with fairness in TLA+ | Write the liveness spec in hand-written TLA+ and run it through a `tlc` node beside your statewalk model ([TLC on TLA+](/testwalk/models/tlc/)). |
| Explore many instances without hitting the state limit | Declare a small fixed set of instances (usually two of each kind) so the state graph stays small and counterexamples stay readable ([Finding races with pause points](/testwalk/models/races/)). |
| Get a guaranteed yes or no for rules over unbounded collections and values | Check small counts with boundary values and use the [TLA+ export](/testwalk/models/tlc/) to start a proof, because general verification over unbounded domains is undecidable. |
| Model workflows defined in data files instead of fixed code | Generate the `.kdl` model from your workflow data in a build step, then run `statewalk check` and `run` over it ([The models tier](/testwalk/concepts/models/)). |

## Large suites

| You want to | Today, use this |
|---|---|
| Keep refusal scenario counts small during local runs | Keep `models-run` as a `named-only` tier for CI and run static checks locally with `testwalk fast` ([Command line](/testwalk/reference/cli/)). |
| Keep a list of known failing scenarios | Give the `statewalk "check"` or `tlc` node `"--expect-violation"`: it passes while the defect is there and fails once it is gone ([TLC on TLA+](/testwalk/models/tlc/)). |
| Run later tiers even after an earlier tier fails | Run each independent tier with its own `testwalk --tier <name>` call or CI job ([Command line](/testwalk/reference/cli/)). |
| Generate state documentation from your models | Keep a short `models/README.md` beside your `.kdl` files, or export the model to TLA+ as a reference ([The models tier](/testwalk/concepts/models/)). |
| Spot models that no driver runs or that lack a failing variant | Add a small script as a command tier in `testwalk.kdl` to check your `models/` folder ([testwalk.kdl](/testwalk/reference/config/)). |
| Split a long model suite across CI machines by time | Put groups of models into separate tiers and run each tier in its own CI job with `testwalk --tier`; built-in drivers already batch across `--slots` ([CI setup](/testwalk/recipes/ci/)). |

## UIs

| You want to | Today, use this |
|---|---|
| Drive a rendered web page from any frontend framework | Run your Vitest or Playwright suite through the built-in [Vitest and Playwright driver](/testwalk/drivers/vitest-playwright/), or call Playwright from a Node statewalk driver. |
| Check visual layout such as overlap, spacing, or contrast | Use Playwright layout assertions and screenshot checks inside a [Playwright tier](/testwalk/drivers/vitest-playwright/). |

## Services

| You want to | Today, use this |
|---|---|
| Provision Redis, object storage, or mail per run | Use testwalk's per-run Postgres and Keycloak (`testwalk services up`), and start other services with a command or Docker Compose around the run ([testwalk.kdl](/testwalk/reference/config/)). |
| Point a run at a database or service on another host | Pass the remote connection details to your tests through environment variables instead of declaring a local service in [testwalk.kdl](/testwalk/reference/config/). |

Start small: run the sample app in the [quick start](/testwalk/start/quick-start/), or run `testwalk init models` in your repo to check one entity's lifecycle.
