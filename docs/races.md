# Finding races with pause points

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
Statewalk.DriverKit, on nuget.org since statewalk 1.2.0. `testwalk init models <language> --seams`
writes the same for Go, Node, Python, Rust and C++ (below).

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
`--expect-violation` says, with the invariant that must break after it (a `tlc` node for a TLA+ module takes the flag
alone):

```kdl
tier "races" {
  named-only
  statewalk "check" "models/race-outcome.kdl"
  statewalk "tlc" "models/race-outcome.kdl"
  statewalk "check" "models/unprotected/race-outcome.kdl" "--expect-violation" "no-lost-kill"
  statewalk "gen" "models/race-outcome.kdl" "--out" ".statewalk/race-outcome"
  build "dotnet" "build" "tests/Statewalk/Driver" "-p:StatewalkSeams=true"
  statewalk "run" "models/race-outcome.kdl" ".statewalk/race-outcome" "--driver" "dotnet run --no-build --project tests/Statewalk/Driver"
}
```

When the unprotected variant stops breaking its invariant, the node fails: the model has drifted from the bug and no
longer guards against it.

## 3. Drive each interleaving through the real code

statewalk generates a scenario per transition, per pair of transitions and per refusal. In a race model each step
is "let this actor run to its next step", so the driver needs a way to stop an actor between steps and let it go on.
That is a **pause point**: a named call at a step's boundary in the product's code.

### .NET: Statewalk.Seams

```xml
<!-- The product's project. A build with -p:StatewalkSeams=true keeps the points; every other build drops them. -->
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

### Go, Node, Python, Rust and C++: `testwalk init models <language> --seams`

testwalk writes the pause points into your repository, as files of yours to change:

| Language | A pause point | Written to | Kept by | The test that a normal build holds none |
|---|---|---|---|---|
| Go | `if seams.Enabled { seams.At("a.b") }` | `internal/seams` | `go build -tags statewalk` | `go test ./internal/seams` |
| Node, TypeScript | the comment `// seam: a.b` | `models/seams` | `node --import ./models/seams/register.mjs app.mjs` | `node --test models/seams/statewalk_seams.test.mjs` |
| Python | the comment `# seam: a.b` | `models/seams` | `python3 models/seams/statewalk_seams.py app.py` | `python3 models/seams/test_statewalk_seams.py` |
| Rust | `statewalk_seams::seam!("a.b");` | `models/seams`, a crate | `--features statewalk` | `cargo test --manifest-path models/seams/Cargo.toml --test absence` |
| C++ | `STATEWALK_SEAM("a.b");` | `models/seams`, a header | `-DSTATEWALK_SEAMS` | `models/seams/absence_test.cpp`, built and given your programs |

Put the point on a line of its own between two steps that can race. The driver, in the same process, arms a point,
starts the step, waits until it settles and lets it go. In Python:

```python
import statewalk_seams as seams
seams.install()                          # before the product is imported
from shop import orders

seams.arm("orders.approve.read")
step = pool.submit(orders.approve, 7)
outcome = seams.settle(step)             # "parked", "ended" or "blocked", as for .NET
if outcome.kind == "parked":
    outcome.parked.release()
```

The head of each file shows the same for its language, and how to add it to your build.

- **Python and Node have no compile step**, so a point there is a comment. Only the driver's process turns it into a call,
  as it loads the source. Run the driver on the sources: a bundle may have dropped the comments. Node needs 22.15 or later.
- **Async code.** In a Python coroutine write `# seam-async: a.b`. In a Node function that is not async write
  `// seam-sync: a.b`, which stops the whole thread, so only a driver in another process can let it go. A Rust point
  stops its whole thread: give a driven async program a worker thread per actor.

**A step in another process.** The Node, Python, Rust and C++ files have a `SeamDirectory` too, with the files and
variables of .NET's, so a driver in one language can stop a program in another. In Python:

```python
folder = seams.SeamDirectory(path)
folder.arm("a1", "orders.approve.read")
step = subprocess.Popen([sys.executable, seams.__file__, "app.py", "approve", "7"], env=folder.environment_for("a1"))
folder.settle("a1", step)
folder.go("a1")
```

A step that nobody lets go does not hang the run: in the driver's own process it fails after 20 seconds in Python, Rust
and C++, and another process continues after two minutes. Go's files have no such folder: drive Go steps in the
driver's own process.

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

Go, Node, Python, Rust and C++: run the test that `--seams` wrote, from the table above. It looks for every point's name
in what your normal build makes, so give each point a dotted name that appears nowhere else, and put your release's build
flags, folder or programs where the test says.

## Races nobody modelled

Pause points cover the orders you name. A race detector finds unguarded access in whatever your tests run: put
`go test -race`, or tests built with ThreadSanitizer, in a tier.

testwalk reads the detector's reports and makes each race a failed result with a name, such as
`data race at cache.go:41 and cache.go:58`, with both stacks:

- The `go` driver (with `"--" "-race"`) and the `gtest` driver give a race to the test its stacks name, even when the
  tool printed it under another test or called the test passed. A race of no test is a result of its own.
- Go also fails every test that was running when a race was seen. When such a test printed no other failure, and every race of
  its package belongs to another test, the `go` driver tells it as skipped, not failed: `caught beside data race: ...` in the results.
  The run still fails by the race itself, and the next run runs the skipped test again. This is decided when the package has ended.
- The `ctest` driver adds the race to its failed test. ctest shows no output of a test that passed, so keep
  ThreadSanitizer's exit code (66) as it is.
- In a tier with a plain command, every race in the command's output fails the tier, also when the command exits 0. A
  report counts when its `WARNING:` starts a line: one behind a prefix, as `docker compose` prints it, is not seen. A test
  that prints a whole sample report counts as a race too, so keep such output quiet.

No retry clears a race: run alone, a test may have nothing left to race with, and its pass would prove nothing.

## What the driven runs found

- tman: the stale-copy save (exit 130 for a kill), an admission written over a waiter's own end, a `--replace`
  that killed nothing, and a lock unlinked between a claim's open and its flock. Each one's unprotected model fails
  on the interleaving from the incident.
- BeagleTerm: seven fleet races, found by code review. For the five driven models, on main with only the pause
  points added, the driven scenarios fail on the same interleavings the unprotected models print, and pass with the
  fixes; the other fixes are held by a check-and-TLC-only model or by unit tests that fail before the fix.

See also: [the models tier](config.md#the-models-tier), statewalk's
[Statewalk.Seams README](https://github.com/standardbeagle/statewalk/blob/main/src/Statewalk.Seams/README.md).
