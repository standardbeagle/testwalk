---
title: Quick start
description: Run testwalk on the sample app, then set it up for your own project.
---

## See it find a bug

The repository ships a small team-members web app with a state bug its seven unit tests miss: remove someone
before they sign in, restore them, and the app makes them an active member.

Run the sample on Linux, which includes WSL2 on Windows and a Linux container or virtual machine on a Mac. You need git,
`setsid` (from util-linux, on most systems already), the [.NET 10 SDK](https://dotnet.microsoft.com/download) and
Python 3. The sample uses Python's standard library only, and testwalk starts the app on a free port.

```sh
dotnet tool install -g Testwalk
dotnet tool install -g Statewalk                           # the model checker testwalk runs
git clone https://github.com/standardbeagle/testwalk       # for the sample
export PATH="$PATH:$HOME/.dotnet/tools"                    # if your shell cannot find them
cd testwalk/samples/members
testwalk                                                   # the file's tiers in order: unit, then models
```

The run is meant to fail, after a few seconds (2 s on an idle machine, up to 40 s on a busy one). The unit tier passes. The models tier runs 246 generated
scenarios against the app, and 42 of them fail: one wrong rule, hit by every scenario that restores someone who never signed in. Each failure says
what differed and the steps that got there (trimmed and wrapped here; on screen it is one line that ends with
the scenario's file and line and the command that reruns it):

```
FAIL models run members.kdl > remove jeff: Invited -> RemovedInvite, then restore jeff: RemovedInvite -> Invited
  state-mismatch: jeff expected Invited, observed Active
  path: invite on jeff as sally → remove on jeff as sally → restore on jeff as sally
```

The scenario is a pair of transitions, *remove then restore*, run from a state one step in, which is why the path is
three steps long. The full line ends with the command that reruns that one scenario; `testwalk --tier models`
reruns them all.

Fix the one line in `app.py`'s restore handler:

```python
m["status"] = "active" if m["signed_in"] else "invited"
```

and run `testwalk` again:

```
unit  wall 0.04 s  ok
models  statewalk check members.kdl: 1 passed, 0 failed, 0 not checked
models  statewalk gen members.kdl: 1 passed, 0 failed, 0 not checked
models  statewalk run members.kdl: 246 passed, 0 failed, 0 not checked
```

The exit code is 0, and the last line of stdout is the result as JSON (`"result":"pass"`). The
[tutorial](/testwalk/start/tutorial/) explains the model and the adapter.

## Your own project

Put a `testwalk.kdl` at the repository root. A tier runs a command, or hands its tests to a driver:

```kdl
tier "unit" {
  driver "go" "./..."
}
```

```sh
testwalk
```

`testwalk` runs the file's tiers in order (all but those marked `named-only`). A driver tier runs its likeliest failures first, and each failure prints
the moment it happens, with the command that runs that test alone. The last line of stdout is the result as JSON,
and the exit code is the verdict (0 pass, 1 fail).

## Add a lifecycle model

```sh
testwalk init models --name order
```

Where it finds no project file it knows, name the driver's language: `testwalk init models python --name order`.

This adds to your repository `models/order.kdl` (a starter model), a driver skeleton for your stack under
`models/driver/`, and two tiers in `testwalk.kdl`:

- `models` runs `statewalk check` on every `testwalk` run, without starting the app. When `init` finds docker, it also turns
  on `statewalk tlc`, which runs TLC in a container; otherwise that line stays a comment until you want it.
- `models-run` drives your app with the model. It is *named-only*: it runs when you ask for it, with
  `testwalk --tier models-run`, until you are ready to add it to every run.

Edit the model to say what your app does, then check it and write its scenarios:

```sh
statewalk check models/order.kdl
statewalk gen models/order.kdl --out models/features       # commit these
testwalk --tier models-run                                 # says which binding to write first
```

The driver answers `unsupported` until you write each binding against your app's API, so nothing reports passed
before it is checked. The sample in `samples/members` keeps both in one `models` tier, for brevity; splitting
them lets the static check run on every commit without starting the app (`testwalk fast`, which runs only the
model checks a change reaches; `testwalk hook install` makes it a pre-commit hook).

For a whole project to start from, the repository's
[`templates/`](https://github.com/standardbeagle/testwalk/tree/main/templates) holds a starter kit per stack (Go,
.NET with React, C++, kw), each with a lifecycle model, an adapter and its tiers.

Next:

- [Drivers](/testwalk/concepts/drivers/) for .NET, Go, GoogleTest, CTest, Vitest, Playwright and Rust.
- [The models tier](/testwalk/concepts/models/) to check your app against a lifecycle model.
- [testwalk.kdl](/testwalk/reference/config/) for every node.
