# testwalk's own cost, and its limits

What testwalk adds to the tests it runs, how low that can go, and how close it is. The figures are from `bench/bench.py`,
run by hand (never by a push or a merge; `bench.py --help` says how). A comparison holds only within one machine.

**Machine of every figure below:** build3, AMD Ryzen 9 9955HX, Linux, .NET 10.0.16, limited to 4 cores; a shared runner with
a load of 20 to 60 on 32 threads, so each figure of testwalk's own cost is a median of rounds, with its limit measured in the same rounds.

## The limits

A run that computes should reach 50% of its limit, one that waits 80%.

| what | binding resource | limit | kind |
|---|---|---|---|
| one tier with a report | one core: nothing in it can overlap | an empty .NET program + the tier's command alone + one pass over its report | compute |
| N small `check` nodes | the slots' cores | an empty .NET program + one start of statewalk + N x (CPU of one check past its start) / slots | compute |
| a real suite | cores, or the longest test | the larger of (summed test time / cores) and the longest test, after the build | compute when the tests' CPU is at least half their time, else waiting |

The derivations:

- **One tier.** The run must start a runtime, run the command, and read what the command wrote. An empty .NET program is the least a
  framework-dependent tool can cost; the command and the pass over the report (a C parser's) are measured alone.
- **Checks.** Each check's own work past the start of its process has to be done; the start has to be paid once, not once per check.
- **A suite.** No schedule beats the work divided by the cores, nor its longest piece. The tool that runs the tests has a start of its
  own, which this limit leaves out: it is part of the gap, and named below.

## Before: where the time went

Where a run of one result spent its time (a timeline of its processes and file opens, and the runtime's own list of what it compiled):

- **Compiling itself.** Nearly all of it. Even with its own code compiled ahead (ready-to-run), 1,330 methods were compiled during the run:
  458 of them JSON serialization built by reflection, about 320 the async methods' state machines, which a framework-dependent
  image cannot hold.
- **Git, ten processes one after another**, about 90 ms: the repository's identity, the commit, the status, then six for the base.
- **The history**, parsed at the start of every run though only a driver's tier is ordered by it, and again when it is written.
- **`statewalk --version`** after the last tier, for the run's record.

Where the suites spent theirs:

- **A first run made a batch of every class**, because a test without a history counted as a whole batch (20 s): 44 starts of
  `dotnet test` for 440 tests that take 8 s together.
- **A batch of more than 400 tests ran the whole suite.** Past that the .NET driver gave `dotnet test` no filter and ignored the results
  beyond the batch, so in a large project nearly every batch repeated all of it.
- **`dotnet test` itself** starts once to list and once per batch: MSBuild's evaluation, the test console, the test host.

## Before and after

| what | before | limit | ratio | after | limit | ratio |
|---|---|---|---|---|---|---|
| one tier, 1 result | 0.381 s | 0.029 s | 8% | 0.033 s | 0.026 s | 79% |
| one tier, 5,000 results | 0.432 s | 0.032 s | 7% | 0.056 s | 0.030 s | 54% |
| one tier, 50,000 results | 1.255 s | 0.082 s | 7% | 0.282 s | 0.082 s | 29% |
| one tier, 50,000 results, `--no-history` | 0.663 s | 0.102 s | 15% | 0.150 s | 0.081 s | 54% |
| 20 small checks, 4 slots | 1.363 s | 0.606 s | 44% | 0.790 s | 0.552 s | 70% |

Before is commit 271ad77 as it was packed until 0.8.0; after is this change's native program. Both ran in one session, one after the other, under a load of 49.
testwalk's own suite was measured the same way; its rounds ran under a load that rose from 38 to 60, against the new one.

| what | before | limit | ratio | after | limit | ratio |
|---|---|---|---|---|---|---|
| testwalk's fast tests (443), first run | 61.5 s, 44 batches | 2.4 s | 4% | 19.9 s, 10 batches | 3.2 s | 16% |
| testwalk's fast tests, history known | 10.5 s, 1 batch | 3.3 s | 32% | 13.9 s, 1 batch | 4.8 s | 35% |
| a large .NET suite (20,818 tests), first run | | | | 231 s, 9 batches | 196 s | 85% |
| a large .NET suite, history known | stopped after 240 s with 1,581 tests done, 53 batches | | | 278 s, 11 batches | 238 s | 86% |

With the class filter alone, and still 20 s a batch, the large suite took 367 s in 50 batches (54%).

What was removed:

- **The JIT.** testwalk is published as a native program for Linux and macOS (arm64). Windows, Alpine and every other system get the
  portable one, which still compiles as it runs: on Windows the SDK gives a native tool no `.exe`, so programs that start it would not
  find it.
- **Reflection** for JSON, which a native program cannot have, and which the build now refuses.
- **Git processes**: the commit and the state of the tree come from one, and what does not depend on another answer is asked beside it.
- **The history** where no tier is ordered by it, the whole report in memory, and a background garbage collector.
- **Starts of the test tool**: about four batches a slot where a tier has no `batch-target`, and a filter for every batch.

## What stays short of the target, and why

- **50,000 results with the history on.** Over half of that run reads and rewrites the 50,000 remembered tests, which the limit leaves
  out. With `--no-history` the same run reaches the target. Adding each run to the end of a file and folding it in now and then would
  avoid most of it; at 5,000 results, a more usual size, it is not needed.
- **A suite of a few seconds under `dotnet test`.** testwalk's own is one batch already. What is left is `dotnet test` starting twice, to
  list and to run, about 1.3 s and 1.2 s on a quiet machine for a limit of 2 s. Starting it on the built assembly and not on the project saves
  0.3 s and passes over settings the project may hold. Remembering the list would save one start, but the cases of a theory can
  change without the assembly changing, and a test missing from the list would not be run. The same tests come first.
- **A shared statewalk process** for the small `check` nodes is not used. They reach the target without it, and one process for each node
  keeps a crash to its own node.
