---
title: Command line
description: Every testwalk command and option.
---

```
testwalk [--tier <name>,...] [--select <item>...]   run the tiers
         [--fail-fast] [--no-schedule] [--no-history] [--base <ref>] [--batch-target <duration>] [--slots <n>] [--events stdout|none]
         [--notify beagleterm[=<to>]] [--notify-command <shell>]
testwalk history [--tier <name>] [--json]           what the history says, likeliest to fail first
testwalk driver <name>                              serve a built-in driver on stdin/stdout
testwalk reap                                       tear down what dead runs left
testwalk init dotnet|ts                             write a platform adapter into the repository
testwalk init models [<stack>] [--name <entity>]    scaffold a lifecycle model, a driver and the models tiers
testwalk fast [--staged] [--all]                    only the model checks and fast tiers a change reaches
testwalk hook install|uninstall                     a git pre-commit hook running `testwalk fast --staged`
testwalk services up|status                         this host's shared test services
testwalk --version
```

## Running tiers

| option | does |
|---|---|
| `--tier a,b` | run only these tiers (a `named-only` tier runs only when named) |
| `--select <item>...` | run only matching tests; takes the rest of the line |
| `--fail-fast` | stop a driver tier after the batch with its first failure that is not a flake |
| `--no-schedule` | run a driver tier in the driver's listed order |
| `--slots <n>` | how many batches of a `parallel` driver run at once, for every tier (default each tier's `slots`, else half the cores) |
| `--batch-target <duration>` | the duration each driver batch aims at, for every tier (default each tier's `batch-target`, else `20s`) |
| `--no-history` | neither read nor write the history |
| `--base <ref>` | the change is what differs from `<ref>` (default: the merge base with `origin/HEAD`) |
| `--events none` | leave stdout to the result line alone |
| `--notify beagleterm[=<process>]` | post each failure to BeagleTerm |
| `--notify-command '<shell>'` | run a command per failure, with the event JSON on stdin |

Options come before `--select`, which takes the rest of the line.

## Output

- **stderr**: progress, one line per tier, and a `FAIL` line per failure as it happens.
- **stdout**: a `testwalk.event/1` JSON line per failure or flake as it happens, then the result, which is always
  the last line.
- **exit code**: the verdict. See [Tiers and verdicts](/testwalk/concepts/tiers/).
- **BeagleTerm**: on a host that has it, each tier is also a check in its Checks panel. `TESTWALK_CHECKS=off` turns
  that off. See [Live notification](/testwalk/concepts/notification/#beagleterms-checks-panel).

## Other commands

- `testwalk history` prints each test with its chance of failing, likeliest first. `--json` for tools.
- `testwalk driver <name>` serves a built-in driver on stdin and stdout, for debugging one by hand.
- `testwalk reap` removes what dead runs left: databases, roles, realms, containers, processes.
- `testwalk init dotnet` and `testwalk init ts` write a small adapter that reads the run's environment.
- `testwalk init models [dotnet|ts|go|cpp|rust|kw] [--name <entity>]` writes a starter lifecycle model, a
  statewalk driver skeleton and the models tiers. Files that exist are kept.
- `testwalk fast` runs only the static model checks and `fast #true` tiers a change reaches, with no build.
  `--staged` judges the staged files; `--all` runs everything fast.
- `testwalk hook install` writes a git pre-commit hook that runs `testwalk fast --staged --events none`;
  `uninstall` removes it. A hook testwalk did not write is left alone.
- `testwalk services up` starts this machine's shared Postgres and Keycloak containers, at the major versions
  the repository's file declares (Postgres 18 and Keycloak 26 without one); `status` shows them. Each run makes
  its own database, roles and realm inside them, and drops them after.

The full rules for every node of the file are in [testwalk.kdl](/testwalk/reference/config/).
