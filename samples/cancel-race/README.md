# cancel-race: a cancel and a completion that both win

A small .NET jobs service where a person can cancel a job while a worker is finishing it, and the testwalk setup
that finds the race between the two. The model makes each side of the race a machine and each read or write of
the job one step. The adapter forces every interleaving the model names through the real code, at pause points
that only a test build compiles in.

## The app

`Jobs` holds a `JobStore` (a dictionary here, a table in a real service) and the two callers that change a job:

- `Worker.Complete` runs when a worker has finished a job's work. It reads the job, and if the job is still
  running it saves it as completed with the result.
- `Canceller.Cancel` runs when a person presses Cancel. It reads the job, and if the job is still running it saves
  it as cancelled and tells the person so.

Each one reads the job, decides, and writes it back. Each call to the store is atomic on its own, and nothing
makes the read and the write atomic together.

## What goes wrong

When the two overlap, both read the job as running, and both write. The second write is made from a copy read
before the first write, and it replaces it:

- the person is told "cancelled", and the job ends up completed, so its result is delivered or billed after all;
- or the worker is told its result was saved, and the job ends up cancelled, so the result is gone.

`JobStore.Save` writes whatever copy it is given. It never checks that the row is still the one the copy was
read from.

The five unit tests in `Jobs.Tests` pass: complete, cancel, cancel then complete, complete then cancel, and a check
that a normal build carries no pause point. Every one runs the two calls one after the other. A test that starts
both at once seldom lands in the window between a read and its write, which is a few instructions wide, so it
passes nearly every time and fails on some CI run nobody can reproduce.

This is the bug fixed in [tman PR #50](https://github.com/standardbeagle/tman/pull/50): a sweep read a run's
record, the run was killed and recorded exit 75, and the sweep then saved its stale copy over it as exit 130.
[BeagleTerm PR #411](https://github.com/standardbeagle/beagle-term/pull/411) closed seven races of the same shape
in a fleet manager. Both drove their race models through pause points built by hand; this sample uses the
packaged kit they became, [Statewalk.Seams](https://github.com/standardbeagle/statewalk/tree/main/src/Statewalk.Seams).

## The model

`race.kdl` has three machines. The job is `Running`, `Completed` or `Cancelled`. The worker and the canceller are
each one side of the race:

```
read   Working | Idle -> Read            when j1 is Running
save   Read -> Saved | Confirmed         j1 Running -> Completed | Cancelled;  the other side, if it has read, -> Stale
save   Stale -> Lost | TooLate           its copy is out of date: the store refuses it, and it is told so
```

`Stale` looks like `Read` from outside (both are parked after their read); the model tells them apart by what the
save does next. Two invariants say that what each side was told is what the job says:

```kdl
invariant "a-confirmed-cancel-holds" "canceller is Confirmed => j1 is Cancelled"
invariant "a-saved-result-holds" "worker is Saved => j1 is Completed"
```

`race.kdl` is the design with the protection in it: a save from a stale copy is refused. `statewalk check` and
TLC both pass it. `unprotected/race.kdl` is the same model with the protection taken out, which is the code as it
is: a stale save writes over the other side's write. Both checkers find the interleaving that breaks it:

```
VIOLATION invariant a-confirmed-cancel-holds in j1=Completed, worker=Saved, canceller=Confirmed
  shortest path: init → read on worker → read on canceller → save on canceller → save on worker
```

`cd unprotected && testwalk` runs those two checks.

## The pause points

The product code marks the step between each read and its write:

```csharp
var job = store.Get(id);
if (job.State != JobState.Running) return Completion.Cancelled;
Seams.At("complete.read");
return store.Save(job with { State = JobState.Completed, Result = result }) ? ...
```

`Seams.At` is `[Conditional("STATEWALK_SEAMS")]`. The compiler drops the call and its argument from every build
that does not define the symbol, so Debug and Release carry no pause point, not even a disabled check. Only the
driver's build, `-c Seams`, defines it. The unit test `A_normal_build_carries_no_pause_point` reads the normal
build's assembly and fails if it references the kit or holds either point's name. The guide to the technique is
[Finding races with pause points](https://dev.standardbeagle.com/testwalk/models/races/).

## The adapter

`Driver/Program.cs` runs each side as an actor of a `SeamControl`. A side's `read` starts its call and lets it run
to its pause point; its `save` lets it go and waits for its answer:

```csharp
private async Task<Reply> ReadAsync(string side)
{
    _seams.Arm(side, Points[side]);
    var work = _seams.Run(side, async () => side == "worker"
        ? new Worker(_store).Complete("j1", "42 rows").ToString()
        : new Canceller(_store).Cancel("j1").ToString());
    var parked = _seams.UntilParkedAsync(side, Points[side]);
    await Task.WhenAny(parked, work, Task.Delay(Bound));   // parked at its point, or answered: refused
    ...
}

private async Task<Reply> SaveAsync(string side)
{
    _seams.Go(side);
    await Task.WhenAny(work, Task.Delay(Bound));            // its answer
    ...
}
```

So the scenario "worker reads, canceller reads, canceller saves, worker saves" happens in the real code in exactly
that order, every run, with no sleeps and no load. No step waits on a clock for its answer: each side's call has no
lock to block on, so it parks or it answers, and a slow machine only makes that later. `Bound` (30 s) only turns a
hung call into a driver fault, never a verdict, and the test `A_slow_machine_changes_no_verdict` starts every call a
second late and gets the same result. `observe` reads the job from the store and each side's state from its call:
not started, parked, or the answer it returned.

## Run it

You need the .NET 10 SDK, docker for TLC, testwalk and statewalk
([install](https://dev.standardbeagle.com/testwalk/start/install/)), and statewalk's `Statewalk.DriverKit` and
`Statewalk.Seams` packages. They are not on nuget.org yet: pack them into `nupkg/` beside your clones, where the
repository README's "Try it" puts the other packages, and the sample finds them there.

```sh
dotnet pack statewalk/src/Statewalk.DriverKit -c Release -o nupkg   # beside your clones, once
dotnet pack statewalk/src/Statewalk.Seams -c Release -o nupkg
cd testwalk/samples/cancel-race
testwalk
```

The sample ships with the bug, so the run fails. The unit tests pass, both checkers pass the model, and the
scenarios that save from a stale copy fail:

```
unit  5 tests  0.09 s  55/s  wall 20.97 s  ok
models  statewalk check race.kdl: 1 passed, 0 failed, 0 not checked
models  tlc tla/cancel_race.tla: 1 passed, 0 failed, 0 not checked (10 distinct states, no error)
FAIL models run race.kdl > save worker: Stale -> Lost (0.03 s): state-mismatch: j1 expected Cancelled, observed
  Completed, worker expected Lost, observed Saved; path: read on worker as sys → read on canceller as sys →
  save on canceller as sys → save on worker as sys
models  statewalk run race.kdl: 18 passed, 6 failed, 0 not checked
```

The failing scenario is the race in four steps: both sides read the job as running, the cancel is written and the
person is told it is cancelled, and then the worker writes its stale copy. The model expected the worker's save to
be refused (`Lost`) and the job to stay cancelled; the code saved the result over the cancel. The six failures
are that overlap in either order, each reached by three scenarios: the stale save itself, the pair of saves that
ends in it, and the refusal checks of the world after it.

## The fix

`JobStore.Save` refuses a copy whose version is not the stored one. One line:

```diff
     var stored = _rows[changed.Id];
+    if (stored.Version != changed.Version) return false;
     _rows[changed.Id] = changed with { Version = stored.Version + 1 };
```

Both callers already handle a refused save: the worker reports the job cancelled and drops its result, and the
canceller tells the person the job had already finished. Run `testwalk` again and every scenario passes:

```
models  statewalk run race.kdl: 24 passed, 0 failed, 0 not checked
```

In a SQL store the same fix is `UPDATE jobs SET ... WHERE id = @id AND version = @version`, and a refused save is
an update that changed no rows.
