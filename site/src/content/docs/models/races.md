---
title: Finding races with pause points
description: Model each thread as a machine, prove the model sees the bug, and drive every interleaving through the real code with pause points that never ship.
---

A lifecycle model follows one entity through the states a person sees. A race model is about the code's own
protections: two requests, a sweep and a runner, a poller and a timer, all touching one record or one lock. Its
bugs are the interleavings nobody wrote a test for, because a test cannot make them happen on purpose: they show
up as one failure in a hundred runs, on a busy machine, and vanish under a debugger.

The approach that finds them has four parts, and each is a check that fails until the code is right:

1. a **model** where each thread or process is a machine and each atomic step is one action, with the property that
   must hold as an invariant;
2. an **`unprotected/` variant** of the model, with the protection taken out, which `statewalk check` and TLC must
   fail on the interleaving the bug report describes: the proof the model can see the bug;
3. **pause points** in the real code at each step's boundary, which a driver uses to force every interleaving the
   model generates, exactly, through the real code;
4. **proof the pause points are absent** from every build that ships.

Two worked examples, both public:

- **tman** ([standardbeagle/tman#50](https://github.com/standardbeagle/tman/pull/50), merged). Several tman
  processes write one run's outcome: the run's own runner, `tman kill`, and the sweep every tman command runs. A
  sweep that read a run before its runner wrote "killed" saved its stale copy afterwards, so a killed run ended as
  exit 130 instead of 75, 4 times in 93. The models are `tests/Statewalk/models/race-*.kdl`; the seams are
  `Seams.cs` under `#if TMAN_STATEWALK_SEAMS`; `SeamsCompiledOutTests` proves a normal build has none.
- **BeagleTerm** ([standardbeagle/beagle-term#411](https://github.com/standardbeagle/beagle-term/pull/411), an
  open pull request at the time of writing). Seven races in the daemon's fleet handling (a lease restored after a
  restart raced by renewals, a lease granted to a terminal that is exiting, two overlapping polls of one machine,
  ...), found by code review and each fixed. Race models confirmed them: five are driven through eight pause points
  under `#if STATEWALK_SEAMS` and a `Statewalk` build configuration, a sixth (two daemons saving one file) is checked
  by statewalk and TLC only, and the remaining fixes are held by unit tests that fail before the fix. Each model has
  an `unprotected/` variant; on main with only the pause points added (no fixes), the driven scenarios fail on the
  same interleavings.

The pause-point machinery both projects built by hand is now a package, `Statewalk.Seams`, beside
Statewalk.DriverKit. It ships with statewalk 1.2.0, the next release; until that is on nuget.org, build it from
source (`dotnet pack src/Statewalk.Seams` in the statewalk repository) into a local feed. Go and C++ use the same pattern with build tags and `#ifdef` (below).

## 1. Model the threads, not the feature

Each concurrent actor is a **machine**: a request on its own thread, the sweep, the runner, the poller, a timer's
tick. Declare two instances when two of the same kind can race (two requests, two sweeps); a guard can tell them
apart with `self == pA` (statewalk 1.2).

Each **action is one atomic step**: whatever the code does without another actor being able to run in the middle.
The usual ones:

- a lock held from acquire to release (everything inside is one step);
- a compare-and-swap, or a write under a lock after a fresh read;
- a rename (the atomic publish of a staged file);
- a timer firing, a process exiting, a signal arriving (`environment=#true`: nobody's request, it happens);
- a read the code acts on later: model the read and the later write as **two** actions, with a state between them
  that holds what was read (`Holding`). That state is where every stale-copy bug lives.

The **invariant** is the property the protection exists for, stated over the shared thing: "a killed run never ends
as exit 130" (`Lost` is unreachable), "no lease is held by a gone terminal", "the later-started poll's picture
wins". Name the bad outcome as a state (`Lost`, `Orphaned`) so the invariant reads `count(Run, Lost) == 0`.

From tman's `race-outcome.kdl`, the sweep, a process that read the store and has yet to judge what it read:

```kdl
machine "Sweep" {
    state "Absent" unborn=#true
    state "Holding" observe="paused just after reading the store, holding r1 as it was then"
    state "Done" terminal=#true
    instance "s1" initial="Absent"
    instance "s2" initial="Absent"

    action "read" creates=#true {
        move from="Absent" to="Holding"
        roles "caller"
        requires "r1 in (Running, Killing, Orphan)" bound=#true
    }
    // The protection: judge r1 again under the record lock, and never over a finished run.
    action "resume" {
        move from="Holding" to="Done"
        roles "caller"
        effect instance="r1" from="Orphan" to="Killed"
    }
}
```

Keep the model small: two of each actor, the one shared record. statewalk explores every interleaving of every
action, so three requests and two records is usually already too many to read the counterexamples.

## 2. Prove the model can see the bug: `unprotected/`

A model that passes proves nothing until you have seen it fail. Copy it to `models/unprotected/<name>.kdl` and take
the protection out: drop the guard, merge the two steps the lock keeps apart, let `resume` write over a finished
run. `statewalk check` must now report the invariant broken, with the shortest path, and that path must be the
interleaving from the bug report:

```
statewalk check models/unprotected/race-outcome.kdl
invariant no-lost-kill broken: start → killHeld → read s1 → runnerWrites → resume s1
```

Run both variants in the models tier. The protected one must pass, and the unprotected one must keep failing, which
`tlc --expect-violation` (for TLA+) and a check that expects a violation express:

```kdl
tier "races" {
  named-only
  statewalk "check" "models/race-outcome.kdl"
  statewalk "tlc" "models/race-outcome.kdl"
  tlc "models/unprotected/RaceOutcome.tla" "--expect-violation"
  statewalk "gen" "models/race-outcome.kdl" "--out" ".statewalk/race-outcome"
  build "dotnet" "build" "tests/Statewalk/Driver" "-p:StatewalkSeams=true"
  statewalk "run" "models/race-outcome.kdl" ".statewalk/race-outcome" "--driver" "dotnet run --no-build --project tests/Statewalk/Driver"
}
```

When the unprotected variant stops failing, the model has drifted from the bug and no longer guards against it.

## 3. Drive each interleaving through the real code

statewalk generates a scenario per transition, per pair of transitions and per refusal. In a race model each step
is "let this actor run to its next step", so the driver needs a way to stop an actor between steps and let it go on.
That is a **pause point**: a named call at a step's boundary in the product's code.

### .NET: Statewalk.Seams

```xml
<!-- The product's project. A build with -p:StatewalkSeams=true keeps the points; every other build drops them.
     1.2.0 is the next statewalk release; until it is published, pack it from source into a local feed. -->
<PackageReference Include="Statewalk.Seams" Version="1.2.0" PrivateAssets="all" />
```

```csharp
using Statewalk.Seams;

var record = store.Read(id);
Seams.At("reap.loaded");          // between the read and the judgement: where a stale copy can form
store.ChangeIfStill(id, record, Judge);
```

`Seams.At` is `[Conditional("STATEWALK_SEAMS")]`: in a build that does not define the symbol the compiler removes
the call and its argument, and the product assembly references nothing of the package. The package's build targets
define the symbol when the build sets `StatewalkSeams=true`, and leave the package's assembly out of every other
build's output.

The driver, in process (it hosts the product's handlers, as BeagleTerm's does):

```csharp
using var seams = new SeamControl();          // one per scenario; disposing lets every parked actor go
seams.Arm("pA", "poll.started");
seams.Arm("pB", "poll.started");

var a = seams.Run("pA", () => poller.PollAsync());   // runs as actor pA: an AsyncLocal tag follows its awaits
var b = seams.Run("pB", () => poller.PollAsync());

await seams.SettleAsync("pA", a);   // Parked at poll.started
await seams.SettleAsync("pB", b);   // Parked at poll.started
seams.Go("pB");                     // the model's step: pB lands first
var settled = await seams.SettleAsync("pB", b);   // Ended
```

- Only threads tagged with an armed actor stop. Work the scenario did not start, and a previous scenario's threads,
  run straight through.
- `SettleAsync` answers **Parked** (at which point), **Ended**, or **Blocked**: neither within 400 ms
  (`SeamControl.Settle`). Blocked is the model's "waits on the lock": in code that holds the protection the actor
  stays blocked however long one looks, and in code that lacks it the actor parks or ends well inside the window,
  which is the mismatch the scenario reports. Parking and ending are signalled, so a verdict never rests on a sleep.
- A parked actor that is never let go fails after `Bound` (20 s) as a driver fault, never a hang.

Across processes (tman's case: each actor is its own `tman` process), `SeamDirectory` does the same through files:

```csharp
using var seams = new SeamDirectory(Path.Combine(scenarioDir, "seams"));
var sweep = Start("tman", ["list"], seams.EnvironmentFor("s1"));   // STATEWALK_SEAMS_DIR and _ACTOR
seams.Arm("s1", "reap.loaded");
await seams.SettleAsync("s1", sweep);     // Parked, Ended or Blocked, on the directory's change events
seams.Go("s1");
```

### Go: build tags

```go
// seams_on.go
//go:build statewalk_seams

package seams

// At parks the calling goroutine when the driver armed point (see the driver's protocol).
func At(point string) { hook(point) }
```

```go
// seams_off.go
//go:build !statewalk_seams

package seams

// At is a no-op the compiler inlines away; no point's name survives in the binary.
func At(string) {}
```

The driver builds with `go build -tags statewalk_seams`; the shipped build has no tag. Tag goroutines with a
`context.Context` value for the actor (Go has no goroutine-local state), and pass it to `At(ctx, point)`.

### C++: a macro

```cpp
// seams.h
#ifdef STATEWALK_SEAMS
void statewalk_seam(const char* point);   // defined in seams.cpp, compiled only with the define
#define SEAM(point) statewalk_seam(point)
#else
#define SEAM(point) ((void)0)
#endif
```

`SEAM("index.swap");` at each step boundary. Only the driver's build target adds `-DSTATEWALK_SEAMS` and compiles
`seams.cpp` (a thread-local actor name, a mutex and a condition variable per armed point). Key the actor on a
`thread_local` set when the driver starts each actor's thread.

## 4. Prove the pause points are not shipped

The pause points are a debugging tool with the power to stop the product, so a release must not contain them,
not even switched off. A test holds every normal build to that.

.NET, over the assembly a normal build makes (the one the unit tests load):

```csharp
[Fact]
public void A_normal_build_carries_no_pause_point() =>
    SeamsAbsence.Assert(typeof(Poller).Assembly.Location, ["poll.started", "poll.printed", "reap.loaded"]);
```

It fails when the assembly references `Statewalk.Seams` (an assembly or a type reference) or holds any of the points'
names, as metadata (UTF-8) or as a string literal (UTF-16). Run the same check over the published binaries in
packaging (BeagleTerm's `scripts/verify-package.ps1` does).

Go: `go build ./cmd/app && ! strings app | grep -q 'poll.started'`, as a test that builds without the tag.

C++: `nm -C app | grep -q statewalk_seam && exit 1`, plus `strings app | grep` for the points' names, over the
release target.

## What the driven runs found

- tman: the stale-copy save (exit 130 for a kill), an admission written over a waiter's own end, a `--replace`
  that killed nothing, and a lock unlinked between a claim's open and its flock. Each one's unprotected model fails
  on the interleaving from the incident.
- BeagleTerm: seven fleet races, found by code review. For the five driven models, on main with only the pause
  points added, the driven scenarios fail on the same interleavings the unprotected models print, and pass with the
  fixes; the other fixes are held by a check-and-TLC-only model or by unit tests that fail before the fix.

See also: [the models tier](/testwalk/concepts/models/), statewalk's
[Statewalk.Seams README](https://github.com/standardbeagle/statewalk/blob/main/src/Statewalk.Seams/README.md).
