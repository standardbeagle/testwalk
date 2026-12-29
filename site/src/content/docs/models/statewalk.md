---
title: statewalk
description: Write a lifecycle model in KDL, check it, generate scenarios, and run them against your app through a driver.
---

[statewalk](https://github.com/standardbeagle/statewalk) is the model checker and scenario runner the models tier
calls. [Install](/testwalk/start/install/) builds it beside testwalk.

## A model

```kdl
model "members"
fixture "empty-team"                    // the driver's reset puts the app here

actor "sally" role="owner"
actor "invitee" role="member"

machine "Member" {
    state "None" unborn=#true           // not invited yet: the app has no record of it
    state "Invited" initial=#true
    state "Active"
    state "Suspended"
    state "Removed"
    state "RemovedInvite" observe-as="Removed"   // the app shows both as "removed"

    instance "jeff" initial="None"
    instance "kim" initial="None"

    action "invite" creates=#true { move from="None" to="Invited"; roles "owner"; }
    action "sign_in" { move from="Invited" to="Active"; roles "member"; }
    // suspend and reactivate left out here; samples/members/members.kdl has them
    action "remove" {
        move from="Invited" to="RemovedInvite"
        move from="Active" to="Removed"
        move from="Suspended" to="Removed"
        roles "owner"
    }
    action "restore" {
        move from="Removed" to="Active"
        move from="RemovedInvite" to="Invited"
        roles "owner"
    }
}
```

`observe-as` is how a model keeps two states apart that the app shows the same way. The app has one `removed`
status; the model has two, because restore must remember whether the person ever signed in.

Models also take typed fields, guards (`requires`), effects on other instances, parameters with domains,
refusal codes and invariants. statewalk's README has the whole language.

## The commands

```sh
statewalk check members.kdl              # validate, explore, write .tla .cfg .mmd
statewalk tlc members.kdl                # TLC in a container (needs docker)
statewalk gen members.kdl --out features # transitions, pairs, refusals (and params) .feature files
statewalk run members.kdl features --driver "python3 driver.py" --refusals
```

`run` compares the app with the model after every step. On a mismatch it replays the shortest path to the
failing step, to confirm it, and reports that path.

## An adapter

An adapter (statewalk calls it a driver) is a program that speaks JSON lines: `hello`, `reset`, `perform`, `observe`,
`bye`. In practice it is one function per action and one that reads the state. The sample's is Python over HTTP:
[samples/members/driver.py](https://github.com/standardbeagle/testwalk/blob/main/samples/members/driver.py), with the
JSON-lines loop in
[statewalk_io.py](https://github.com/standardbeagle/testwalk/blob/main/samples/members/statewalk_io.py).
`testwalk init models` writes that loop for Python, Node and Go; a .NET adapter can use the `Statewalk.DriverKit` library. The [tutorial](/testwalk/start/tutorial/#3-the-adapter) shows
each function beside the arrows it serves.

## In testwalk

```kdl
setup-budget "10s"

serve "python3" "app.py" "--port" "{app.port}" {
  ready "/health"
  ready-every "50ms"
  stop-grace "2s"
}

tier "models" {
  needs "serve"
  statewalk "check" "members.kdl"
  statewalk "gen" "members.kdl" "--out" "out/features"
  statewalk "run" "members.kdl" "out/features" "--driver" "python3 driver.py" "--refusals"
}
```

The `gen` node regenerates the scenarios on every run, so they never drift from the model. `serve` starts the
app on a free port; the driver finds it in `TESTWALK_TEST_APP_URL`.

## Many models, one node each

When the models share a directory, name each kind of node once with a glob. A model added to the directory is
checked with no edit to `testwalk.kdl`, so two branches that each add a model never touch the same line.
`{model}` in the node's other words is each model's file name without `.kdl`:

```kdl
tier "models" {
  statewalk "check" "models/*.kdl"
  statewalk "gen" "models/*.kdl" "--out" "out/features/{model}"
  statewalk "run" "models/*.kdl" "out/features/{model}" "--driver" "python3 driver.py"
}
```

The glob's `*` and `?` match file names in one directory, next to `testwalk.kdl`. Each model it matches gets the
test ids a written-out node would (`check models/members.kdl`), so a switch to a glob keeps the history. A glob
that matches nothing is refused.
