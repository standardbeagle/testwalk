---
title: Tiers and verdicts
description: How testwalk runs a project's test tiers in order, and the one verdict it returns.
---

A project declares its tests as **tiers** in `testwalk.kdl`: unit, integration, end-to-end, models, whatever it
has. testwalk runs them in file order, and the first tier that does not pass ends the run. The tiers after it do
not start.

```kdl
build "dotnet" "build" "App.sln" "-c" "Release"

tier "unit" {
  driver "dotnet" "tests/App.UnitTests"
}
tier "e2e" {
  needs "serve"
  driver "playwright" "e2e"
}
```

A tier is one of three kinds:

- **A command tier** runs a command (`run`) and reads its reports (`trx`, `junit`, or `none` to judge by the exit
  code alone).
- **A driver tier** hands its tests to a [driver](/testwalk/concepts/drivers/), which lists them, runs them in the
  order testwalk asks, and streams each result back.
- **A models tier** runs [statewalk](/testwalk/concepts/models/) (and TLC) against lifecycle models.

## A tier's own setup

A tier can carry its own `env "NAME" "<value>"` (for every process it runs, a driver and statewalk's adapter
included) and its own `build` steps, which run only when the tier does: `testwalk --tier unit` does not pay for the
models tier's adapter build. Top-level `build` nodes run once, before any tier.

## What a run owns

The project keeps its tests and its test framework. testwalk owns what every project would otherwise write for
itself:

- one build before any tier;
- per-run services: a Postgres database and roles, a Keycloak realm, and a warm app server (`serve`) with a free
  port, made for this run and dropped after it;
- teardown that survives a kill: a ledger, written before anything is made, lets the next run (or
  `testwalk reap`) remove what a dead run left;
- report collection, time budgets, test-count floors and the verdict.

## The verdict

stdout's last line is the result, one JSON object. The exit code says the same thing:

| exit | verdict |
|---|---|
| 0 | pass |
| 1 | fail, with findings |
| 2 | unreadable: the run could not be judged (a driver fault, a crash, a stop signal) |
| 3 | usage error |
| 4 | vacuous: no test ran |
| 5 | missing |
| 6 | host busy |
| 7 | a tier exited 0 but its reports did not read |

**Unreadable is never the change's fault.** A driver that crashes, or statewalk unable to reach the app, ends the
tier `unreadable`, not `fail`, so a broken harness is not mistaken for a broken product.

The [testwalk.kdl reference](/testwalk/reference/config/) has every node and every rule.
