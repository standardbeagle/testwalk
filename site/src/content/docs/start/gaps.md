---
title: What to use where
description: Which jobs testwalk and statewalk do for you, and what to use beside them for the rest.
---

Use testwalk to run the tests you have. Use `statewalk check` to find sequences that break a rule in a model, without
starting your app. Use `statewalk run` with a driver to see whether the app behaves as the model says. For everything
around that, this page names what works well beside them.

## Platforms

| You want to | Use |
|---|---|
| Run test tiers on Windows or a Mac | WSL2 on Windows, a Linux container or virtual machine on a Mac. `testwalk init models` and `statewalk` run directly on both. See [Install](/testwalk/start/install/). |

## Languages and drivers

| You want to | Use |
|---|---|
| Write a driver without the protocol code | `Statewalk.DriverKit` on .NET. For other languages `testwalk init models` writes a skeleton in Node, Go, Rust or Python with the protocol in place. See [The models tier](/testwalk/concepts/models/). |
| Wait for something to finish in a driver | Ask the app until it shows the state you expect or a time limit passes, and put the last state seen in the message. |
| Test timeouts without sleeping | Give the app a test clock. In the model, put `clock` on the `environment=#true` action that is time passing; the driver names `clock` in its `hello` and moves the app's clock on `advance`. |

## Races

| You want to | Use |
|---|---|
| Reproduce one order of two steps | [Pause points](/testwalk/models/races/) in a test build: `Statewalk.Seams` for .NET, `testwalk init models go --seams` for Go, a macro for C++. In another language, write your own and check that the release holds none. |
| Stop a step in another process | `SeamDirectory` from `Statewalk.Seams` on .NET. Elsewhere, marker files in a folder both processes know do the same job. |
| Run two operations at once | Model each actor as a machine of its own, put a pause point between the steps that can race, and let the driver play each order the model generates. |
| Find races nobody modelled | Your language's race detector in a [tier](/testwalk/concepts/tiers/): `go test -race ./...`, or the tests built with ThreadSanitizer. The tier fails when the command does. |
| Know that every thread order was tried | Pause points cover the orders you name, and a race detector finds data races in what your tests run. A driver sees actions and states, not threads, so a promise about every order is out of reach. |

## Rules and data

| You want to | Use |
|---|---|
| Check a price or a tax | A unit or property test for the calculation, and the model for when it runs and what it changes. |
| Use more arithmetic than `+` and comparisons in a model | A hand-written TLA+ specification in a [`tlc` node](/testwalk/models/tlc/). |
| Use `serve` or `explain` on a model with data | `statewalk run` for a model with casts or rows, which `serve` does not take, and for one whose data decides, which `explain` does not take. |
| Check that something happens in the end | `eventually` with a number of steps in the model. When it needs fairness, a TLA+ specification that states the property and the fairness, in a [`tlc` node](/testwalk/models/tlc/). |
| Model many things at once | Two of each kind find most mistakes and keep the trace readable. Add one more when the rule needs it. A pass covers the ones you declared. |
| Know a rule holds for any number of things | Small numbers and boundary values find counterexamples. The certainty takes a proof, because no procedure can decide every such rule. The [TLA+ export](/testwalk/models/tlc/) is a place to start. |
| Model workflows that live in data | A build step that writes the `.kdl` model from your workflow data. |

## Large suites

| You want to | Use |
|---|---|
| Keep the local loop short | `statewalk check` on the model while you edit, and `models-run` as a named-only tier for CI. |
| Keep a known failure apart | A named-only tier of its own, so that every other tier stays green. Move it back with the fix. |
| Run every tier even when one fails | A CI job for each tier with `testwalk --tier <name>`, with fail-fast off. See [CI setup](/testwalk/recipes/ci/). |
| Spread models over CI machines | A tier for each group of models and a job for each tier, balanced by the times of earlier runs. |
| Document what a model covers | `models/README.md`, which `init` starts for you, and the state diagram (`.mmd`) that `statewalk check` writes. |
| Find models that never meet your app | A small script in a tier that lists the model files no `statewalk "run"` node in `testwalk.kdl` names. |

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
your own project, `testwalk init models --name order` writes a first model to edit. Where it finds no project file it
knows, name the driver's language: `testwalk init models python --name order`.
