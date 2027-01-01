---
title: What to use where
description: Which jobs testwalk and statewalk do for you, and what to use beside them for the rest.
---

Use testwalk to run your existing tests. Use `statewalk check` to find sequences that break a rule in a model without
starting your app. Use `statewalk run` with a driver to check that your app matches the model. For everything else, this
page lists what works well alongside them.

## Platforms

| You want to | Use |
|---|---|
| Use the `postgres` or `keycloak` service on Windows or a Mac | WSL2 on Windows, a Linux container or virtual machine on a Mac. Tiers without them run directly on both. See [Install](/testwalk/start/install/#where-it-runs). |
| End a program that comes with macOS, such as `/bin/sleep`, after your test put it in a session of its own and its parent ended | End it in the test. macOS hides its environment, by which testwalk finds such processes. |

## Languages and drivers

| You want to | Use |
|---|---|
| Write a driver without the protocol code | `Statewalk.DriverKit` on .NET. For Python, Node/TypeScript and Go, `testwalk init models` writes a driver kit, one file, beside the driver; for Rust, a skeleton with the protocol in it. See [The models tier](/testwalk/concepts/models/). |
| Wait for something to finish in a driver | The kit's `wait_until` (`waitUntil`, `WaitUntil`): it reads until a condition holds, and at its limit fails with the last value seen. In another language, poll the same way. |
| Test timeouts without sleeping | Give the app a test clock. In the model, put `clock` on the `environment=#true` action for time passing; the driver moves the app's clock when statewalk sends `advance`. The Python, Node and Go kits have a `Clock` for an app whose clock you can pass in; elsewhere, include `clock` in the `hello` and answer `advance` yourself. |

## Races

| You want to | Use |
|---|---|
| Reproduce one order of two steps | [Pause points](/testwalk/models/races/) in a test build: `Statewalk.Seams` for .NET, `testwalk init models go --seams` for Go and, since testwalk 0.9.0, the same with `ts`, `python`, `rust` or `cpp`. In another language, write your own and check that your release build contains none. |
| Stop a step in another process | `SeamDirectory` from `Statewalk.Seams` on .NET. Since testwalk 0.9.0, the Node, Python, Rust and C++ pause points have one too, and it works across languages. Elsewhere, marker files in a shared directory do the same job. |
| Run two operations at once | Model each actor as a machine of its own, put a pause point between the steps that can race, and let the driver play each order the model generates. |
| Find races nobody modelled | Your language's race detector in a [tier](/testwalk/concepts/tiers/): `go test -race ./...`, or the tests built with ThreadSanitizer. The tier fails when the command does. Since testwalk 0.9.0, each race is a failed result with its name and report. |
| Know that every thread order was tried | Pause points cover the orders you name, and a race detector catches data races in what your tests run. A driver sees actions and states, not threads, so it cannot guarantee coverage of every thread order. |

## Rules and data

| You want to | Use |
|---|---|
| Check a price or a tax | A unit or property test for the calculation, and the model for when it runs and what it changes. |
| Use more arithmetic than `+` and comparisons in a model | A hand-written TLA+ specification in a [`tlc` node](/testwalk/models/tlc/). |
| Use `serve` or `explain` on a model with data | `statewalk run` instead: `serve` does not accept models with casts or rows, and `explain` does not accept models where data decides. |
| Check that something happens in the end | `eventually` with a step count in the model. If it needs fairness, use a TLA+ specification that states both the property and the fairness in a [`tlc` node](/testwalk/models/tlc/). |
| Model many things at once | Two of each kind find most mistakes and keep traces readable. Add another when the rule needs it. A pass covers only the ones you declared. |
| Know a rule holds for any number of things | Small counts and boundary values find counterexamples. Full certainty takes a proof, because no procedure can decide every such rule. The [TLA+ export](/testwalk/models/tlc/) is a place to start. |
| Model workflows that live in data | A build step that writes the `.kdl` model from your workflow data. |

## Large suites

| You want to | Use |
|---|---|
| Keep the local loop short | `statewalk check` on the model while you edit, and the `statewalk "run"` nodes in a named-only tier for CI. |
| Isolate a known failure | Put it in its own named-only tier so every other tier stays green. Move it back with the fix. |
| Run every tier even when one fails | A CI job for each tier with `testwalk --tier <name>`, with fail-fast off. See [CI setup](/testwalk/recipes/ci/). |
| Spread models over CI machines | A tier for each group of models and a job for each tier, balanced by the times of earlier runs. |
| Document what a model covers | `models/README.md`, which `init` starts for you, and the state diagram (`.mmd`) that `statewalk check` writes. |
| Find models that never run against your app | Nothing to add: the models tier fails for each one, and counts them apart ([what a model proves](/testwalk/concepts/models/#what-a-model-proves)). |

## UIs

| You want to | Use |
|---|---|
| Test a page in a real browser | Your Playwright suite through the [Playwright driver](/testwalk/drivers/vitest-playwright/). For scenarios from a model, a Node driver that performs each action with Playwright. |
| Check how a page looks | Playwright's screenshot comparison and element positions, in a [Playwright tier](/testwalk/drivers/vitest-playwright/). |

## Services

| You want to | Use |
|---|---|
| Give each run its own Redis, object store or mail server | Docker Compose with a project name for each run, started before testwalk and taken down after it. Postgres and Keycloak come with testwalk. |
| Use a database on another host | Pass its address to your tests in the environment, and leave `postgres` out of `testwalk.kdl`. |

A good first step is the [quick start](/testwalk/start/quick-start/): it finds a real bug in a small app in seconds. In
your own project, `testwalk init models --name order` writes a starter model to edit. If it finds no recognized project file, pass the
driver's language: `testwalk init models python --name order`.
