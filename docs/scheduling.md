# Failure-first scheduling

A driver tier runs its likely failures first, so a red change is known, and reported, in seconds rather than
at the end of the suite. testwalk lists the tier's tests through its driver, places each in a bucket, ranks
within the bucket, cuts the order into batches of about a target duration, and runs the batches in order, one
`run` request each.

## The buckets, first match wins

1. **Unknown**: no history for the test (new, or renamed, since the history is keyed by id), or its file is
   one the change touched.
2. **Recent failure**: a failure among its last 5 results, and not a known flake.
3. **Near**: its file is in the directory of a changed file (a Go package's tests, a crate's `src`, a module's
   tests). A change to a widely imported package reaches most of the suite through the graph; its own tests are
   the likeliest to fail, so they run first. A change to a file at the repository's root is near nothing.
4. **Related**: reached from the changed files, through the driver's `graph` (imports, includes, package
   dependencies, the C# namespace graph) or the test file's module map (a test file owned by a module the change
   reaches through `uses`; see [config.md](config.md#modules-isolation-selection-and-reach)).
5. **Flake**: marked flaky in the history. Run early, so when it fails it is retried alone, and labelled, before
   the long tail.
6. **The rest**, longest first, so the slowest tests start while there is still the most work to overlap.

`testwalk --reached` (since 0.8.0) runs buckets 1 to 4 and leaves out 5 and 6
([config.md](config.md#testwalk---reached-only-what-a-change-reaches)).

Within buckets 1 to 5 a test is ranked by its chance of failing per second it takes: a quick test likely to
fail runs before a slow one. The order is a pure function of the history and the change, so the same inputs
give the same order.

**The chance of failing** is read from the test's recent results, newest weighing most: each result counts
0.7 times the one after it, a flake counts as a failure, and a prior of one tenth of a failure in two tenths of
a run keeps it off 0 and 1. A test with no history is given 0.5 and one second.

## Batches

The order is cut, front to back, into batches of about the tier's target duration: `batch-target "20s"` in the
tier, `--batch-target <duration>` on the command line (over every tier's), else 20 seconds, or longer
where that would make more than about four batches a slot: each batch pays the tool's start again, and in a large
project that is seconds of CPU. A batch's length is
the sum of its tests' seconds from the history; a test the history has not timed counts as the whole target, so a
new test gets a batch of its own rather than being guessed short. Where many are untimed, as in a first run, they count
as four batches a slot together: a batch for each would be mostly the tool's start. These rules keep the order's
point:

- **A bucket boundary ends a batch**, so an early bucket's results are reported before a later bucket's tests start.
- **A group stays together.** A driver may give each test a `group` ([driver-protocol.md](driver-protocol.md#list)):
  the unit its tool runs at no extra cost, a .NET test class or a Go package. The group's tests join the batch where
  the first of them falls in the order. Starting `dotnet test` costs a few seconds while most tests take
  milliseconds, so a batch of single tests from many classes would be mostly start-up.
- **A Go package with slow tests is cut in two**, so its quick tests do not wait behind them, nor behind another package's. Ahead go
  its tests of 0.1 s or less, its new tests, those in a changed file and its recent failures; the others follow where the first of
  them falls in the order, in a later batch or behind other packages. When one of the tests ahead is new, in a changed file or a recent
  failure, the package is itself what changed, and its slow tests run with the near ones at the latest. The cut costs one more start of
  the package's test program, so a package is cut only when the tests left behind take 5 s or more together. A package with tests in
  the last bucket alone stays whole. The driver says which groups may be cut (`splits`), and only the Go driver does. Tests of one package that count on
  another test of it having run before them can be parted by this, as by `go test -run`.
- **A unit longer than the target is a batch of its own**; batches are never cut inside one.
- **A group that mostly waits shares no batch with one that computes**, and shares one with others that wait only for 5 s of
  tests together: they run beside each other instead. A group marked `alone` is a batch of its own
  ([below](#what-a-batch-is-booked-with)).

## Slots

A driver that announces `parallel` ([driver-protocol.md](driver-protocol.md#hello)) runs each batch in a driver
process of its own, and several batches at once: the slots. Batches are taken in order, so the first ones to start
are still the likeliest failures, and each failure is told the moment its event arrives, whichever slot it came from.
The slot count is `--slots N` on the command line, else the tier's `slots N`, else half the cores this process may
use (its affinity, its cgroup's CPU limit, `DOTNET_PROCESSOR_COUNT`), at least one: a test tool is itself parallel, so
a slot is counted as two cores. The tier's line says how many and why (`12 batches of about 20 s, 4 slots (8 cores,
2 a slot)`). A driver that does not announce `parallel` runs its batches in turn, in the process that listed them. The built-in
`dotnet` and `go` drivers announce it (`go` since 0.9.0; 0.8.0 runs one package at a time).

### What a batch is booked with

Since 0.9.0, testwalk measures on Linux what each tool process of a driver tier takes, a Go package's `go test` with its build, or a
`dotnet test`: the processor time and the most memory of the whole process tree. The history keeps, for each test, how many cores the
process that ran it kept busy, and its memory. The next run books each batch with that and not with two cores, so tests that mostly wait
(for a timer, a network, a database) run beside others:

- Batches start as long as their cores and their memory together fit. The cores are those this process may use, or what tman lets it
  use. The memory is what tman lets it use, else half of the machine's or the container's.
- A batch is booked with the most that one of its groups uses, at least a tenth of a core and 128 MB. A group nobody has measured yet, and
  every group on macOS and Windows, counts as a slot: two cores and 1 GB.
- What a group is booked with rises at once and falls by half with each run. A crowded host makes a test look as if it used less, so the
  share of the time in which work on the host waited for a processor is taken out.
- A batch that does not fit keeps its place, and one behind it that fits may start first. A failed test's retry is the exception: while it
  waits for room, no batch starts (after 0.9.0; in 0.9.0 batches could start ahead of it).
- `slots N` and `--slots N` still say how many batches run at once, whatever they use. `slots 1` runs them in turn.

Two parts of one group, the two of a Go package that is cut or a failed test's retry, never run at the same time. Two marks in a tier
change what runs beside what. Each takes globs over the names of the groups (a Go import path, a .NET test class), as `watch` does over paths:

```kdl
tier "unit" {
  driver "go" "./..."
  alone "**/internal/daemon" "**/cmd/**"
  side-by-side "**/internal/parser"
}
```

- `alone`: the group needs the machine to itself. Nothing of the tier runs beside it, so it starts when nothing else runs: at the
  beginning when it comes first in the order, else at the end.
- `side-by-side`: two parts of the group may run at once.

A glob that matches no group is told on the tier's output.

**Which tests wait.** After the tier, testwalk names the tool processes that took 5 s or more and kept less than a fifth of a core busy, the
most time lost first, ten at most. These are the tests worth fixing: no machine makes them faster.

```
unit  mostly waits  example.com/shop/pay: 139 s, 3 % processor; longest TestRetryGivesUp 60.0 s, TestTimeout 30.0 s
```

A line under the tier's says how well the cores were used (`unit  used 1.3 of 4 cores`): the processor time of all that the tier started, builds too, over
its wall clock. What a container does is not in it.

**With tman.** testwalk does not need [tman](https://github.com/standardbeagle/tman), but when `tman` is on `PATH`
it asks it for room instead of guessing, and never stops or changes anything tman runs:

- **Inside a tman run** (`TMAN_RUN_ID` set), the batches fit what that run was admitted with (`tman list --json`: its
  admitted cores and memory, or those of the run it is nested in), two cores and 1 GB a slot, read again between
  waves: a capped run's grant can grow after it is admitted, and the slots widen with it. A run nested in a tman run
  books nothing of its own, so the batches live inside that booking.
- **On its own**, testwalk takes one hold for the tier (`tman hold --wait --pid <testwalk>`), sized to the default
  queue's free room now (`tman queue --json`), or to `--slots` when it is named, and runs every batch under it: the
  batches are testwalk's children, so the hold books them all, once. Between waves it takes one more slot's hold when
  work waits and the queue admits it now, and gives the extra back when the work left no longer needs it. The holds
  are released when the tier ends, and tman releases them itself if testwalk dies. The whole suite is never one
  booking of a guessed size, and no batch waits in tman's queue on its own.

`TESTWALK_TMAN=off` runs without tman even when it is on `PATH`.

**Each batch is isolated.** testwalk makes a directory per batch under the tier's run directory and removes it when
the batch ends. Its processes get, in their environment:

- `TMPDIR` (and `TMP`, `TEMP`): a temporary directory of the batch's own, so two batches never write the same file. Its path is short
  (`/tmp/tw-k3j9x2ab/1`), so that a test can open a socket or a .NET named pipe with a 40 character name in it, and only you can read it.
  The run's ledger names it, so it goes with the run, also with one that was stopped or killed
  ([config.md](config.md#the-ledger-teardown-that-survives-a-kill)). It is made in the `TMPDIR` testwalk was started with; when that one is
  too long for a socket (over 38 bytes on Linux, 34 on macOS, whose default is longer), testwalk says so and uses `/tmp`. On Windows,
  whose pipes are not files, it is in the batch's directory;
- `NUGET_SCRATCH`, unless you or the tier set it: NuGet's own default folder in the temporary directory testwalk was started
  with. NuGet keeps the locks of its package folder there, so batches that restore at once must share it;
- `TESTWALK_BATCH`: the batch's name, unique in the run (`k3j9x2-unit-b4`), for instance names, database names, ports;
- `TESTWALK_BATCH_DIR`: the batch's directory.

The same name and directory stand in a driver tier's driver arguments and `env` values as `{batch}` and `{batch.dir}`.
A project whose tests use a fixed path or name outside `TMPDIR` must take it from these, or two batches will meet.

A driver tier that `needs` a service runs its batches in turn unless it names `slots`, or `--slots` is given: its tests
may count on being alone with the service.

## Void and drain

A batch is **void** when its driver exits mid-run (it crashed, or the OOM killer took it), faults, answers `error`,
says `void` (its tool was killed from outside, exit 137), cannot start, or sends no test's result for `batch-stall`
(10 minutes unless the tier says otherwise). A void is the infrastructure's, never a test's: the tests the batch had
reported keep their results, and the rest go back to the front of the queue, to run in another slot when there is
one. Nothing is recorded as failed for it. A test voided three times is given up.

**Drain.** Three voids within ten minutes mean the box, not the batch, is broken: it takes no more batches, what is
running finishes, and the tier ends with an infrastructure outcome, `unreadable` with the voids named, never a test
failure. A test that failed before it is still a failure: a product failure is a verdict whatever else broke.

The lifecycle (queued, running, done or voided and requeued, given up, drained) is a statewalk model,
[`models/batches.kdl`](../models/batches.kdl); its driver (`models/BatchesDriver`) drives testwalk's own queue, and
the test suite runs every scenario statewalk generates from it.

So a run has two vocabularies: per test `pass`, `fail`, `skip` and `flake`; per run, an infrastructure outcome when
the box could not finish it. Failing tests are never infrastructure.

## Going on from a run that was cut short

`testwalk --resume` (or `TESTWALK_RESUME=1`) goes on from a run that was stopped or killed, or whose host went down.
While a driver tier runs, each test that passes is noted under `~/.local/state/testwalk/kept`: within seconds, and at the
latest when its batch ends, before the next one begins. So a run killed at any moment loses at most what its running batches
had reported in the last seconds and the tests they were in. The next run with `--resume` runs only the rest, says so in its
result, and names each test it left out in its report. Its counts hold every test once, and `kept` says how many of them were
taken over.

- **Only for the same inputs**: the tree with its uncommitted changes, the checkout, the host, the tools, the tiers and the
  selection. With any other inputs, every test runs. A test whose driver names its `inputs`
  ([driver-protocol.md](driver-protocol.md#list)) also runs again when those differ.
- Failed, skipped and flaky tests run again. Notes older than 24 hours are not used.
- A run that came to its end, green or red, leaves no notes: the next run runs everything.
- One run has the notes at a time. Another of the same inputs beside it runs everything.
- A tier judged by its requests (`route-p95`, `per-call`, `query-cost`) runs whole. So do a models tier and a `run` tier.
- The time the first run spent counts in the tier's budget.
- `--no-history` notes nothing.

The rules are a statewalk model, [`models/kept.kdl`](../models/kept.kdl), with a variant for each that shows the fault it prevents.

## A run that was paused

A scheduler may freeze a run. The clock goes on meanwhile, so a test's own time-out may be over when the
run goes on. In a driver tier, what a batch reported before the pause stands; what it reports after it is dropped, and those
tests run again. In a models tier the command that was running runs again. Neither is a failure or a void, and the pause is
not the tier's time. testwalk finds a pause as a gap in its own clock, so one of less than 5 s is not seen, nor is a machine
that slept. A batch or command that is paused every time it runs is run again every time: there is no limit. A `run` tier is
one command, and is judged by what it says.

## Giving room back

A scheduler can take room back from a suite while it runs. It names a file in `TMAN_ROOM_FILE`, and writes there, by
renaming a whole file over it, what the run may use now:

```json
{"cores": 4, "memMb": 2048, "now": false}
```

Each field is optional. 0 cores or 0 MB is no room; anything above is at least one slot; no file is no limit. The run goes on
in fewer slots, or waits in none, once the batches it is running end, or at once with `"now": true`. When it is given room
again, it goes on.

- Results already reported stand. Only the rest of a batch stopped in the middle runs again, and it is not a void.
- In a models tier, a model's command that was stopped runs again whole. One that runs a container (`tlc`, `kw verify`) ends first.
- A tier with a `run` command gives nothing back.
- The time without room does not count as the tier's. A tier that had less room than it could use is only warned about its budget.
- While a tier follows the file, a file beside it with the extension `follows` holds `{"pid": 123, "startTicks": 456}` (Linux only: elsewhere the file is followed and nobody is told).
- A scheduler that stopped the whole run sets `TMAN_RESTART` when it starts it again. The run then goes on as with `--resume`.

## The change

The changed files are what differs between the base and the working tree, committed or not, plus untracked
files git does not ignore. The base is `--base <ref>`, else the merge base with `origin/HEAD` (or
`origin/main`, `origin/master`), else `HEAD`. Outside git the change is empty and history alone orders;
`testwalk --reached` then runs everything.

## The history

One JSON file per repository under `~/.local/state/testwalk/history/`, keyed by the repository's root commit,
so every clone and worktree of a project shares it (outside git, by the repository's path). For each tier
and test id it keeps the last 20 results (`P` pass, `F` fail, `S` skip, `K` a flake), a moving mean of its
seconds, the cores and memory its group uses (Linux), its file, when it was last seen and last failed, and its flake mark.

It bounds and prunes itself: a test not seen for 45 days is dropped, and past 50,000 records the least
recently seen go. A run merges what it saw under an exclusive lock and writes the file whole (a temporary
file renamed over it), so two runs of one repository keep each other's results. A history that does not
read starts afresh; history is advice, never a reason to fail a run. A flake mark clears after 30 passes in a
row.

Every tier feeds the history, a tier with no driver too (from its reports, once it ends), so a project that
adds a driver to a tier starts with what it already knows.

`testwalk history [--tier <name>] [--json]` prints it, likeliest to fail first. `--no-history` runs without
reading or writing it, or [the runs](#the-runs); `--no-schedule` runs a driver tier in its driver's listed order.

## The runs

Beside the history is a second file per repository, `<same name>.runs.jsonl`: one JSON line for every run, `fast` and `--reached`
included. It is the record of runs over time, for comparing a suite before and after a change.

| field | holds |
|---|---|
| `schema`, `time`, `run` | `testwalk.run/1`, when the run began, and its id |
| `commit`, `base`, `dirty` | the commit checked out, the one the change is judged against, and whether the tree differed from the commit (an untracked file counts) |
| `testwalk`, `statewalk` | their versions; `statewalk` only when the run had a `statewalk` node |
| `host`, `cores` | the machine's name, and the cores the run could use (an affinity mask, a container's CPU limit and `DOTNET_PROCESSOR_COUNT` count) |
| `selection` | `mode` (`run`, `fast` or `reached`), the `tiers` that `--tier` named, and how many items `--select` had (`selected`) |
| `result`, `wallSeconds` | the run's result, and its tiers' wall clocks together |
| `tiers` | per tier `result`, `tests` (those that ran), `passed`, `failed`, `skipped`, `flaky`, `seconds` (its tests' times together), `wallSeconds`, `leftOut` by `--reached`, `processorSeconds` (the processor time of all it started, Linux only), and its own `firstFailureSeconds` and `lastFailureSeconds` |
| `firstFailureSeconds`, `lastFailureSeconds` | the seconds from the start of testwalk until the run's first and last failure were told |
| `notRun` | each tier that did not run, and `why` |
| `models` | how many were `driven`, `undriven` and `concept` |
| `peakMemoryMb` | the most resident memory the processes the run started held at once, sampled up to once a second |

The failure times count from when testwalk was started, so builds and waiting for a slot are in them; a resumed run counts from its own
start. A test counts when it is first told as failed, and not at all when its retry passes. A tier with no driver tells its tests when it
ends. A red result that no failing test explains (a build, a budget) counts when it is told. A green run or tier has `null`, and
so does a record from before these fields.

What is not known is `null`. Memory is measured on Linux only, a page shared by two processes counts twice, and what a container
holds is not in it. The line names no test: `--select` is a count because its items are often failing tests. Nothing is sent
anywhere.

A run appends its line under a lock, so runs side by side keep each other's. Past 4 MB the oldest lines go. A line that cannot be
written is said on stderr and fails nothing. `--no-history` writes none. `summary.json` holds the same object as `record`, with
`--no-history` too, so a CI job can [bring it home](config.md#the-record-of-a-run-on-another-machine).

`testwalk stats [--json] [--since <ref|date>]` reads the file. For each tier, on each machine and number of cores, it gives how many
runs there were, how many failed or could not be judged, the median times of those that passed, and the flakes. For each tier and for the whole run it also gives the median time to the first and to the last
failure, and over how many red runs: those that failed and recorded it (`failures` in `--json`, under `tiers` and `wholeRuns`). Runs of a part
(`fast`, `--reached`, `--select`) are not counted. A date is in UTC (`2026-12-30`). With a ref it takes the runs since that commit was
made, and compares the commit's own runs with those of `HEAD`; there only runs on an unchanged tree count.

`testwalk stats --at <ref>...` prints the commands that measure an older commit in a checkout of its own, with the testwalk you have
now. It starts nothing. The new checkout holds only what git has, so install there what your builds do not.

## Flakes and fail-fast

A failed test runs again alone, `flake-retries` times (default 1; 0 turns it off). The retry is the next thing to
start, with and without `--fail-fast`: no batch starts ahead of it, and batches that fit may start beside it once it
runs. It runs in another slot's process when the driver is `parallel` and another slot is idle, else in the slot
where the test failed. One that passes is a flake:
told as a `flake` event, disclosed in the result, marked in the history, and it does not fail the tier.

`--fail-fast` (or `fail-fast` at the top of the file) ends a driver tier after the batch that held its first
failure that is not a flake: the batches after it do not start (those already running in other slots finish), and
the tier's line says how many tests were left. Tiers already end the run at the first that does not pass.

## Live notification

Every failure is told the moment its event arrives:

- **stdout**: one JSON line, `{"schema":"testwalk.event/1","event":"fail","run":...,"tier":...,"test":...,
  "name":...,"file":...,"seconds":...,"message":...,"repro":"<shell command>","reproArgv":[...]}`. The run's
  result is still stdout's last line. `--events none` leaves stdout to the result alone.
- **stderr**: `FAIL unit calc.TestSub (0.00 s): got 1, want 0 — repro: go test -count=1 -run ^TestSub$ ./calc`.
- **BeagleTerm** (`--notify beagleterm`, `--notify beagleterm=<process>`, `notify "beagleterm" ["<process>"]` in
  the file, or `TESTWALK_NOTIFY=beagleterm`): a notice per failure (`beaglectl notice post`, keyed per run and
  test), and, when a process is named, a message to it (`beaglectl msg send`). Only when `beaglectl` is on PATH.
- **A command** (`--notify-command '<shell>'`, `notify-command "<shell>"`): run per event with the event's JSON on
  stdin and in `TESTWALK_EVENT`, beside `TESTWALK_EVENT_KIND`, `TESTWALK_TEST`, `TESTWALK_TIER` and
  `TESTWALK_REPRO`.

A hook that fails is named once on stderr and turned off for the run; it never fails the run.

The reproduction command is the driver's own when it gives one (`go test -run ^TestSub$ ./calc`), else
`testwalk --tier <tier> --select <test>`.

## Status in the terminal

A run tells the terminal it is in what it is doing ([OSC 7501](https://www.superlogical.com/rex/docs/build/program-status)) once it has run
for a second: `working` with the tier and, for a driver or models tier, how many of its tests or checks have finished, then

- `done` with the result. Failed tests are a result: `3 failed, 397 passed`.
- `error` when there is no verdict: a driver that died, a missing service, a busy host. The reason is in the run's own output only.
- `idle` when it was stopped (Ctrl-C, SIGTERM).

Tests kept from a run that was cut short count as finished from the start, and a test that runs again counts once. The reports go to `/dev/tty`, and
only when standard output is a terminal: a pipe, a file or a CI log never holds one.

testwalk does not pass on `OSC7577_TOKEN`, a secret the terminal gives to the program it starts.

## BeagleTerm's Checks panel

On a host with [BeagleTerm](https://github.com/standardbeagle/beagle-term), every run shows up in its Checks panel, with
nothing to configure and whoever started it: a person in a terminal, an agent, or a daemon's step with no terminal at
all. Each tier is a check named `testwalk <tier>`, running while the tier runs, then its counts, its failed tests by name,
and `file:line` for each failure whose report or stack trace names a file in the repository. The builds are one more
check, `testwalk build`, with the compiler's errors. `bctl check list --repo .` reads the same results.

- testwalk calls BeagleTerm's own command line: `~/.beagle-term/bctl`, else `beaglectl` or `bctl` on PATH. A host with none
  of them reports nothing.
- The result is kept by the BeagleTerm of the host the run is on. A window shows it when it is connected to that host.
- A run is listed under the checkout it ran in, so a git worktree's runs are under the worktree and not the main checkout.
- A setup step that fails (a service, a browser, the server) fails the check of the tier it was for. What only the run as a
  whole finds, such as its budget, is told on the last tier.
- The reporting never changes the run: not its output, its verdict or its exit. A call is given 5 s. A
  BeagleTerm that does not answer the first is not asked again; one that did answer is given up at the second failure.
- A run that is stopped ends its check as cancelled. One that is killed (`SIGKILL`) cannot; the next run on the host, or
  `testwalk reap`, does it, and so for a check whose end BeagleTerm did not answer. Its id is kept in the run's ledger
  (`~/.local/state/testwalk/test-runs`) until BeagleTerm shows the check no longer.
- `TESTWALK_CHECKS=off` turns it off, and `TESTWALK_CHECKS=verbose` says on stderr why BeagleTerm could not be told. A testwalk
  started by a test of another run reports nothing.
- What is sent has the run's secrets taken out, as its own answer has. BeagleTerm keeps 200 diagnostics and 100
  failed tests of a check; the counts are whole.
