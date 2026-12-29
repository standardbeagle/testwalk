<p align="center"><img src="assets/icon.svg" width="88" alt=""></p>

# testwalk

testwalk runs your app through each action and each pair of actions its lifecycle model allows, and reports each
one where the app ends in a different state from the one the model predicts.

An example from the sample app in this repository. Sally, the team owner, invites Jeff. She removes him before he
accepts, and later restores him. The app now lists Jeff as an active member, though he never signed in: he has
access he never set up, and no new invitation. The model says a member restored before signing in goes back to
Invited. The app's seven unit tests pass; its restore test starts from a member who had already signed in.

To find bugs like this, you write a short model of the lifecycle (states, actions, who may take them) and
a small adapter that drives your app. testwalk's companion model checker,
[statewalk](https://github.com/standardbeagle/statewalk), explores every state the model can reach and writes one
scenario for each transition and each pair of transitions, each reached by the shortest route from the start, plus
refusal scenarios that try actions the model forbids. For the sample that is 246: 18 transitions, 192 pairs and 36
refusal scenarios. testwalk starts your app, runs the
scenarios beside your other tests, compares the app with the model after each step, and reports a mismatch the
moment it is found, with the steps that led to it.

[![The members lifecycle as a diagram: restoring someone who never signed in should lead back to Invited, and the app makes them Active](site/public/videos/testwalk-demo.webp)](https://dev.standardbeagle.com/testwalk/start/tutorial/)

<sub>[Watch the film](https://dev.standardbeagle.com/testwalk/start/tutorial/) (6:48, with sound and chapters): Sally and
Jeff in the sample's page, the model, the adapter, five passes through the diagram, the run, the fix, and a race in
tman · [Run the sample](#try-it) ·
[Docs](https://dev.standardbeagle.com/testwalk/)</sub>

## Found in our own tools

Before publishing it, we wrote models for our own projects and ran them with testwalk and statewalk. The models
and fixes are public pull requests, except the web app's. [Found in our own tools](https://dev.standardbeagle.com/testwalk/start/our-own-tools/)
on the docs site has the details.

- **[lci-cpp](https://github.com/standardbeagle/lci-cpp), a C++ code indexer.** Models:
  [#15](https://github.com/standardbeagle/lci-cpp/pull/15). Six findings, each reproduced against a real server,
  among them a crash (SIGSEGV) when a search ran while a reindex replaced the search engine; that one came from
  replaying a TLC trace against the server. The regression test for it found a seventh bug. Fixes:
  [#17](https://github.com/standardbeagle/lci-cpp/pull/17), [#18](https://github.com/standardbeagle/lci-cpp/pull/18),
  [#19](https://github.com/standardbeagle/lci-cpp/pull/19). One intermittent mismatch in the models is still open.
- **[agnt](https://github.com/standardbeagle/agnt), a Go dev proxy.** Models:
  [#13](https://github.com/standardbeagle/agnt/pull/13). Generated scenarios found that a daemon restart lost every
  proxy without telling the client, and that mocks were owned by the wrong session; writing the adapter found that
  MCP `proxy status` never reported `running`. All three are fixed in
  [#19](https://github.com/standardbeagle/agnt/pull/19).
- **[tman](https://github.com/standardbeagle/tman), a process runner.** A run killed on request sometimes ended
  with exit 130 instead of 75, because a background sweep saved a stale copy of its record.
  [#50](https://github.com/standardbeagle/tman/pull/50) (merged) fixes it and adds race models, driven through real
  tman processes held at pause points that only a test build compiles. The film shows this race, and
  [Finding races with pause points](https://dev.standardbeagle.com/testwalk/models/races/) shows how to do the same.
- **BeagleTerm's fleet manager.** An open pull request,
  [#411](https://github.com/standardbeagle/beagle-term/pull/411), fixes seven races found by code review. Each fix has a
  model; five of the models are driven through the same kind of pause points, and fail on the unfixed code and pass
  with the fix.
- **A web app (private): 1 bug, found on 8 paths.** It is the original of the sample's restore bug.

## Try it

testwalk runs tests on Linux: use WSL2 on Windows, or a Linux container or VM on a Mac. (`testwalk init models`,
`statewalk check`, and `statewalk run --driver` run directly on Windows and macOS.) You need git, util-linux `setsid` (most
distributions have both), the .NET 10 SDK, and Python 3 for this sample. If testwalk cannot find a tool like `setsid`,
`statewalk`, or `python3`, it tells you how to install it. You do not need docker for the starter model.

```sh
dotnet tool install -g Testwalk
dotnet tool install -g Statewalk                           # the model checker testwalk runs
git clone https://github.com/standardbeagle/testwalk       # for the sample
export PATH="$PATH:$HOME/.dotnet/tools"                    # if your shell cannot find them
cd testwalk/samples/members
testwalk                                                   # runs every tier in testwalk.kdl: unit, then models
```

The sample ships with the bug, so the run fails, after a few seconds (2 s on an idle 32-core machine, 40 s on a busy
12-core one). All seven unit tests pass; 42 of the 246 generated scenarios fail, every one on the same thing: **expected Invited, observed Active**. An excerpt of the
output:

```
unit  wall 0.04 s  ok
models  statewalk check members.kdl: 1 passed, 0 failed, 0 not checked
models  statewalk gen members.kdl: 1 passed, 0 failed, 0 not checked
FAIL models run members.kdl > remove jeff: Invited -> RemovedInvite, then restore jeff: RemovedInvite -> Invited
  (0.01 s): state-mismatch: jeff expected Invited, observed Active; path: invite on jeff as sally → remove on
  jeff as sally → restore on jeff as sally (pairs.feature:94: Do restore on jeff as sally) — repro: testwalk
  --tier models --select 'run members.kdl > remove jeff: Invited -> RemovedInvite, then restore jeff:
  RemovedInvite -> Invited'
models  statewalk run members.kdl: 204 passed, 42 failed, 0 not checked
```

(41 more `FAIL` lines are left out above; every one is a restore of someone who never signed in.) The scenario is a
pair, *remove then restore*, run from a state one step in, so the path is three steps long. The `repro` line reruns
that one scenario, with the app started; `testwalk --tier models` reruns them all.

The fix is one line in `app.py`:

```diff
 elif action == "restore" and status == "removed":
     # A restored member gets their seat back.
-    m["status"] = "active"
+    m["status"] = "active" if m["signed_in"] else "invited"
```

Run `testwalk` again and every path passes. The [tutorial](https://dev.standardbeagle.com/testwalk/start/tutorial/)
goes through it step by step.

## More examples

Each of these is a small app with a bug its unit tests pass, and runs in one command, `testwalk`, from its folder.
Each ships with the bug, so the first run fails, and its README gives the one-line fix.

| sample | stack | what goes wrong |
|---|---|---|
| [`samples/jobqueue`](samples/jobqueue) | Go | a worker whose lease ran out acks a job another worker now holds |
| [`samples/cancel-race`](samples/cancel-race) | .NET, pause points | a cancel and a completion overlap, and the second write replaces the first |
| [`samples/customer-panel`](samples/customer-panel) | React hook, TypeScript | an older request's answer shows after a newer one, under the wrong customer's name |
| [`samples/notes-autosave`](samples/notes-autosave) | React hook, router | a debounced save fires after a route change and writes into the note just opened |
| [`samples/checkout-retry`](samples/checkout-retry) | TLA+, TLC only | a retry that overlaps the first request charges the card twice |

The [examples section](https://dev.standardbeagle.com/testwalk/examples/) of the docs walks through each one.

## What you write

**A model**, in KDL: the states a member can be in, and the actions that move them. statewalk draws it, so this is
[`members.kdl`](samples/members/members.kdl) as a picture:

```mermaid
stateDiagram-v2
    direction LR
    None --> Invited : invite
    Invited --> Active : sign_in
    Active --> Suspended : suspend
    Suspended --> Active : reactivate
    Invited --> RemovedInvite : remove
    Active --> Removed : remove
    Suspended --> Removed : remove
    Removed --> Active : restore
    RemovedInvite --> Invited : restore
    note right of RemovedInvite : the app shows "removed" too
```

And this is the part that catches the bug:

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

**An adapter**, in any language (statewalk calls it a driver): one small function for each action, and one that reads
the state. From the sample's [`driver.py`](samples/members/driver.py):

```python
def remove(request):                               # every "remove" arrow above
    return act(request, f"/members/{request['instance']}/remove")


def restore(request):                              # both "restore" arrows
    return act(request, f"/members/{request['instance']}/restore")


def observe(request):                              # which state is the member in?
    status, body = call("GET", f"/members/{request['instance']}")
    return ok("None" if status == 404 else STATES.get(body["status"], body["status"]))
```

Every scenario reuses those functions: 246 of them, with nothing more to write. The JSON-lines loop that talks to
statewalk is [a file of its own](samples/members/statewalk_io.py) that knows nothing about the app; `testwalk init models`
writes it for Python, Node and Go.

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
scenarios: one per transition and one per pair of transitions, each reached by the shortest route from the start,
and refusal scenarios that try actions the model forbids (`--refusals`). testwalk starts the app, runs them with the rest of your tiers, and reports each
failure as it comes.

A model that nothing drives tests nothing of your app, so the tier fails for one, and a run counts driven, undriven and concept
models apart ([what a model proves](docs/config.md#what-a-model-proves)).

To start on your own project, `testwalk init models` writes a starter model, an adapter skeleton for your stack
(.NET, Node, Go, Rust, or Python for C++) and the tier that runs them.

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

## A stopped run goes on

A suite that was stopped or killed, or whose machine went down, does not start again from nothing:

- `testwalk --resume` (or `TESTWALK_RESUME=1`) goes on from it. [tman](https://github.com/standardbeagle/tman), which stops a run
  when memory is short, sets `TMAN_RESTART` when it starts the command again, and that does the same.
- Each test that passes is noted in `~/.local/state/testwalk/kept/<key>.jsonl`, at the latest when its batch ends.
  The key is the tree, the tools, the tiers and the selection: any other inputs run everything.
- Only passes count. A test that failed, or was running, runs again. A run that came to its end leaves no notes.
- A time-out during a pause of the run is no failure: what was running then runs again.
- The result counts each test once, and `kept` says how many were taken over.

This is for tiers with a `driver`. A `run` tier and a models tier start again from their beginning.
See [going on from a run that was cut short](docs/scheduling.md#going-on-from-a-run-that-was-cut-short).

## Documentation

- [Quick start](https://dev.standardbeagle.com/testwalk/start/quick-start/),
  [tutorial](https://dev.standardbeagle.com/testwalk/start/tutorial/),
  [install and building from source](https://dev.standardbeagle.com/testwalk/start/install/)
- [The models tier](https://dev.standardbeagle.com/testwalk/concepts/models/),
  [drivers](https://dev.standardbeagle.com/testwalk/concepts/drivers/),
  [TLC on TLA+](https://dev.standardbeagle.com/testwalk/models/tlc/),
  [finding races with pause points](https://dev.standardbeagle.com/testwalk/models/races/)
- Reference: [testwalk.kdl](docs/config.md), [the driver protocol](docs/driver-protocol.md),
  [scheduling](docs/scheduling.md), [CHANGELOG](CHANGELOG.md)

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Report security issues privately: [SECURITY.md](SECURITY.md).

## Licence

Licensed under either of [Apache License, Version 2.0](LICENSE-APACHE) or [MIT license](LICENSE-MIT), at your
option. Unless you explicitly state otherwise, any contribution intentionally submitted for inclusion in this
project by you, as defined in the Apache-2.0 license, shall be dual licensed as above, without any additional
terms or conditions.
