# Failure-first scheduling

A driver tier runs its likely failures first, so a red change is known, and reported, in seconds rather than
at the end of the suite. testwalk lists the tier's tests through its driver, places each in a bucket, ranks
within the bucket, and runs the buckets in order, one `run` request each.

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

Within buckets 1 to 5 a test is ranked by its chance of failing per second it takes: a quick test likely to
fail runs before a slow one. The order is a pure function of the history and the change, so the same inputs
give the same order.

**The chance of failing** is read from the test's recent results, newest weighing most: each result counts
0.7 times the one after it, a flake counts as a failure, and a prior of one tenth of a failure in two tenths of
a run keeps it off 0 and 1. A test with no history is given 0.5 and one second.

## The change

The changed files are what differs between the base and the working tree, committed or not, plus untracked
files git does not ignore. The base is `--base <ref>`, else the merge base with `origin/HEAD` (or
`origin/main`, `origin/master`), else `HEAD`. Outside git the change is empty and history alone orders.

## The history

One JSON file per repository under `~/.local/state/testwalk/history/`, keyed by the repository's root commit,
so every clone and worktree of a project shares it (outside git, by the repository's path). For each tier
and test id it keeps the last 20 results (`P` pass, `F` fail, `S` skip, `K` a flake), a moving mean of its
seconds, its file, when it was last seen and last failed, and its flake mark.

It bounds and prunes itself: a test not seen for 45 days is dropped, and past 50,000 records the least
recently seen go. A run merges what it saw under an exclusive lock and writes the file whole (a temporary
file renamed over it), so two runs of one repository keep each other's results. A history that does not
read starts afresh; history is advice, never a reason to fail a run. A flake mark clears after 30 passes in a
row.

Every tier feeds the history, a tier with no driver too (from its reports, once it ends), so a project that
adds a driver to a tier starts with what it already knows.

`testwalk history [--tier <name>] [--json]` prints it, likeliest to fail first. `--no-history` runs without
reading or writing it; `--no-schedule` runs a driver tier in its driver's listed order.

## Flakes and fail-fast

A failed test runs again alone, `flake-retries` times (default 1; 0 turns it off). One that passes is a flake:
told as a `flake` event, disclosed in the result, marked in the history, and it does not fail the tier.

`--fail-fast` (or `fail-fast` at the top of the file) ends a driver tier after the batch that held its first
failure that is not a flake: the buckets after it do not run, and the tier's line says how many tests were
left. Tiers already end the run at the first that does not pass.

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
