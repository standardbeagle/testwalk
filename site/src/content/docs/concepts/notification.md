---
title: Live notification
description: Every failure is reported the moment it is known, with the command that reproduces it.
---

testwalk does not wait for the end of the run to tell you something broke. Each failure goes out as soon as
its result arrives:

**stderr**, one line you can copy the repro from:

```
FAIL unit calc.TestSub (0.00 s): got 1, want 0 — repro: go test -count=1 -run ^TestSub$ ./calc
```

**stdout**, one JSON line per failure or flake, for tools and agents:

```json
{"schema":"testwalk.event/1","event":"fail","run":"...","tier":"unit","test":"example.com/m/calc.TestSub",
 "name":"TestSub","file":"calc/calc_test.go","seconds":0.004,"message":"calc_test.go:12: got 1, want 0",
 "repro":"go test -count=1 -run ^TestSub$ example.com/m/calc","reproArgv":["go","test","-count=1","-run","^TestSub$","example.com/m/calc"]}
```

The run's result is still the last line of stdout. `--events none` leaves stdout to the result alone.

**A command of your own**, run once per event, with the event's JSON on stdin and in `TESTWALK_EVENT`:

```sh
testwalk --notify-command 'jq -r .repro >> failures.txt'
```

It also gets `TESTWALK_EVENT_KIND`, `TESTWALK_TEST`, `TESTWALK_TIER` and `TESTWALK_REPRO`. Put it in the file
as `notify-command "<shell>"` to make it the default.

**BeagleTerm**: `--notify beagleterm` posts a notice per failure when `beaglectl` is on `PATH`.

A hook that fails is named once on stderr and switched off for the rest of the run. It never fails the run.

## BeagleTerm's Checks panel

On a host with BeagleTerm, every run shows up in its Checks panel without being asked for: a check per tier, running
while the tier runs, then its counts, its failed tests by name and `file:line` for each failure that names a file in the
repository. It does not matter who started the run, or whether it had a terminal. The run's output, verdict and exit
are the same either way, and a host without BeagleTerm reports nothing.

`TESTWALK_CHECKS=off` turns it off; `TESTWALK_CHECKS=verbose` says on stderr why BeagleTerm could not be told.

## The repro command

The repro is the driver's own when it has one (`go test -run ^TestSub$ ./calc`, `--gtest_filter=...`), else
`testwalk --tier <tier> --select <test>`. For a models-tier failure it is the `statewalk` command that replays
the scenario.
