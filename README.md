<p align="center"><img src="assets/icon.svg" width="88" alt=""></p>

# testwalk

**Your tests pass. The bug is three steps away, on a path nobody wrote a test for.**

Invite someone to a team, remove them before they sign in, then restore them. The sample app in this repository
now lists them as an active member, though they have never signed in. Every handler has a passing unit test.
The restore test starts from someone who had already signed in, the case everyone thinks of; nobody wrote the
one that starts from an invitation.

testwalk finds bugs like this. You write a short model of the lifecycle (states, actions, who may take them) and
a small adapter that drives your app. Its companion model checker,
[statewalk](https://github.com/standardbeagle/statewalk), explores every state the model can reach and generates
a scenario for every step and every pair of steps from each of those states. testwalk starts your app, runs the
scenarios beside your other tests, compares the app with the model after each step, and reports a mismatch the
moment it is found, with the steps that led to it.

[![testwalk finds a restore bug that seven green unit tests miss (100 s video)](site/public/videos/testwalk-demo.webp)](site/public/videos/testwalk-demo.mp4)

<sub>[Watch testwalk find the restore bug seven passing unit tests miss](https://dev.standardbeagle.com/testwalk/start/tutorial/)
(100 seconds, with sound) · [Run the sample](#try-it) · [Docs](https://dev.standardbeagle.com/testwalk/)</sub>

## Found in our own tools

Before publishing it, we pointed testwalk at our own projects. They are private, so the numbers are all we can
show; the sample below reproduces the same kind of bug.

- **C++ code indexer: 6 bugs**, including a use-after-free when a search overlapped the end of a reindex (the
  model has "search starts" and "reindex finishes" as separate steps, so their interleavings are paths too).
- **Go dev proxy: 3 bugs**, including the loss of every proxy on a daemon restart.
- **Web app: 1 bug, found on 8 paths**: the real-world version of the sample's restore bug.

## Try it

testwalk runs on Linux (on Windows, use WSL2; macOS is untested). You need git and util-linux `setsid` (most distributions have
both), the .NET 10 SDK, and Python 3 for this sample.

```sh
dotnet tool install -g Testwalk
dotnet tool install -g Statewalk          # the model checker testwalk runs
export PATH="$PATH:$HOME/.dotnet/tools"   # if your shell cannot find them
git clone https://github.com/standardbeagle/testwalk
cd testwalk/samples/members
testwalk                                  # runs every tier in testwalk.kdl: unit, then models
```

The sample ships with the bug, so the run fails, after a few seconds (2 s on an idle 32-core machine, 40 s on a busy 12-core one). All seven unit tests pass; 42 of the 246
generated scenarios fail, every one on the same thing: **expected Invited, observed Active**. An excerpt of the
output:

```
unit  wall 0.37 s  ok
models  statewalk check members.kdl: 1 passed, 0 failed, 0 not checked
FAIL models run members.kdl > remove m1: Invited -> RemovedInvite, then restore m1: RemovedInvite -> Invited
  (0.07 s): state-mismatch: m1 expected Invited, observed Active; path: invite on m1 as olive → remove on m1
  as olive → restore on m1 as olive (pairs.feature:94: Do restore on m1 as olive) — repro: statewalk run
  members.kdl out/features --driver 'python3 driver.py' --refusals
models  statewalk run members.kdl: 204 passed, 42 failed, 0 not checked
```

(41 more `FAIL` lines are left out above; every one is a restore of someone who never signed in.) The scenario is a
pair, *remove then restore*, run from a state one step in, so the path is three steps long. `testwalk --tier models`
reruns the model's scenarios with the app started; the `repro` line is the same run through statewalk alone, for
when the app is already up.

The fix is one line in `app.py`:

```diff
 elif action == "restore" and status == "removed":
     # A restored member gets their seat back.
-    m["status"] = "active"
+    m["status"] = "active" if m["signed_in"] else "invited"
```

Run `testwalk` again and every path passes. The [tutorial](https://dev.standardbeagle.com/testwalk/start/tutorial/)
goes through it step by step.

## What you write

**A model**, in KDL. This is the part of
[`members.kdl`](samples/members/members.kdl) that catches the bug:

```kdl
state "Removed"                                // removed after signing in
state "RemovedInvite" observe-as="Removed"     // removed before ever signing in; the app shows it as "Removed" too

action "remove" {
    move from="Invited" to="RemovedInvite"
    move from="Active" to="Removed"
    move from="Suspended" to="Removed"
    roles "owner"
}
action "restore" {
    move from="Removed" to="Active"
    move from="RemovedInvite" to="Invited"        // never signed in: back to invited
    roles "owner"
}
```

The whole model is 50 lines: two members, six actions, 36 reachable states.

**An adapter**, in any language (statewalk calls it a driver): it turns each step into a call against your app
and reports the state the app shows. The sample's [`driver.py`](samples/members/driver.py) is 68 lines of Python over HTTP.

**A `testwalk.kdl`** that puts the model beside your other tests (abridged; the
[full file](samples/members/testwalk.kdl) also declares how to start the app, as `serve`):

```kdl
tier "unit" {
  run "python3" "-m" "unittest" "test_app"
  reports "none"                                   // judged by exit code
}
tier "models" {
  needs "serve"                                    // the app, started on a free port for the run
  statewalk "check" "members.kdl"
  statewalk "gen" "members.kdl" "--out" "out/features"   // the scenarios, regenerated every run
  statewalk "run" "members.kdl" "out/features" "--driver" "python3 driver.py" "--refusals"
}
```

[statewalk](https://github.com/standardbeagle/statewalk) checks the model, explores its states and generates the
scenarios: one per step, one per pair of steps, and one per forbidden attempt (`--refusals`), each reached by the
shortest route from the start. testwalk starts the app, runs them with the rest of your tiers, and reports each
failure as it comes.

To start on your own project, `testwalk init models` writes a starter model, an adapter skeleton for your stack
(.NET, Node, Go, Rust, or Python for C++) and the tiers.

## It runs the rest of your suite too

The same `testwalk.kdl` runs your existing tests, through test-framework drivers (a different thing from the model
adapter above). Built-in ones cover .NET, Go, GoogleTest, CTest, Vitest,
Playwright and Rust. testwalk runs new tests, recent failures and tests your change touches first, prints each
failure as it happens with the command that reruns that test alone, and retries a failure once to label flakes.
See [drivers](https://dev.standardbeagle.com/testwalk/concepts/drivers/) and
[failure-first scheduling](https://dev.standardbeagle.com/testwalk/concepts/failure-first/).

```kdl
tier "unit" { driver "go" "./..." }
tier "e2e"  { needs "serve"; driver "playwright" "e2e" }
```

## Documentation

- [Quick start](https://dev.standardbeagle.com/testwalk/start/quick-start/),
  [tutorial](https://dev.standardbeagle.com/testwalk/start/tutorial/),
  [install and building from source](https://dev.standardbeagle.com/testwalk/start/install/)
- [The models tier](https://dev.standardbeagle.com/testwalk/concepts/models/),
  [drivers](https://dev.standardbeagle.com/testwalk/concepts/drivers/),
  [TLC on TLA+](https://dev.standardbeagle.com/testwalk/models/tlc/)
- Reference: [testwalk.kdl](docs/config.md), [the driver protocol](docs/driver-protocol.md),
  [scheduling](docs/scheduling.md), [CHANGELOG](CHANGELOG.md)

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Report security issues privately: [SECURITY.md](SECURITY.md).

## Licence

Licensed under either of [Apache License, Version 2.0](LICENSE-APACHE) or [MIT license](LICENSE-MIT), at your
option. Unless you explicitly state otherwise, any contribution intentionally submitted for inclusion in this
project by you, as defined in the Apache-2.0 license, shall be dual licensed as above, without any additional
terms or conditions.
