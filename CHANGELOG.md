# Changelog

## Unreleased

- **A Go test that only ran beside a race is no longer told as a failure or a flake.** With `-race`, Go fails every test that was running when
  a race was seen. The `go` driver now tells such a test as skipped and names the race; the race still fails the run
  ([docs/races.md](docs/races.md#races-nobody-modelled)).
- **`testwalk services up` no longer lowers a shared container's memory limit.** A limit above 2 GB that you or a project set with
  `docker update` stays, and `up` names it ([docs/config.md](docs/config.md#host-test-services)).
- **`testwalk fast` no longer passes unchecked when git cannot tell what changed.** With a `--base` that is no commit, outside git, before the
  first commit, or without a merge base with the remote, it now runs every fast check and says why
  ([docs/config.md](docs/config.md#testwalk-fast-the-checks-a-change-reaches)).
- **`--select` takes a test file or a folder.** `testwalk --select web/src/cart.test.ts` runs the tests in that file. An item that names an
  existing file or folder is now always a path: in a driver tier it no longer matches ids that contain it, unless the driver names no files.
- **A failed test's printed command runs it again in tiers with a `run` command too.** Declare `runner "vitest"` and `tests "web/**/*.test.ts"`
  in the tier, and testwalk writes the runner's filters for paths and names. It knows `dotnet`, `go`, `gtest`, `ctest`, `vitest`, `playwright`
  and `cargo`. A tier that owns none of the selection does not run ([docs/config.md](docs/config.md#what---select-takes)).
- **A selection starts only what it needs.** Services, the server, browsers and a tier's builds start only for tiers that hold a selected test.
  A driver tier that needs them is asked to list its tests before they are up.
- **A failed tier keeps its files.** Its reports, route records and whatever else it wrote beside them (a stack, a screenshot) are in
  `.testwalk/failed/<tier>/` after the run, and its line ends with that path. Git ignores the folder, and the tier's next failed run replaces it. Files that hold one of
  the run's secrets are left out, and so is what does not fit in 100 MB ([docs/config.md](docs/config.md#measurement-and-the-verdict)).

## 0.9.1 (2027-01-01)

- **`--fail-fast` stops on a small machine too.** In 0.9.0, once the history had measured the tests, batches could keep starting ahead of the
  failed test's retry. On two cores the retry could run last, so the whole tier ran before `--fail-fast` knew that the failure was real. A retry
  is now the next thing to start, also without `--fail-fast`: no batch starts while one waits. When every other slot is busy it runs in the slot
  where the test failed, and doesn't wait for another ([docs/scheduling.md](docs/scheduling.md#flakes-and-fail-fast)).

## 0.9.0 (2026-12-31)

- **Tests that mostly wait no longer hold a core.** On Linux testwalk measures the processor time and memory of each Go package and each
  `dotnet test`, and books the next run with that: groups that wait overlap, up to the memory, and computing ones stay within the cores.
  After a tier it names the groups that mostly waited (`139 s, 3 % processor`) and says how many cores were used. `summary.json` has
  both, and `testwalk history --json` has each test's `cores` and `memMb`
  ([docs/scheduling.md](docs/scheduling.md#what-a-batch-is-booked-with)).
- **The `go` driver runs packages side by side**, as `go test ./...` does. **If your packages share a port, a socket or a file, change your
  file:** `slots 1` runs them in turn as before, and the new `alone "<glob>"` runs only the ones that need it with nothing beside them. Two
  parts of one package never run at once, unless `side-by-side "<glob>"` allows it.
- **A quick Go test no longer waits behind its package's slow ones.** A package whose slow tests take 5 s or more together is run in two
  parts: ahead go its tests of 0.1 s or less, its new tests and its recent failures. That costs one more start of the package's test
  program. A driver of your own can allow it with `splits` ([docs/scheduling.md](docs/scheduling.md#batches),
  [docs/driver-protocol.md](docs/driver-protocol.md#list)).
- **A red run says how soon it told you.** Its record, `summary.json` and the result line have `firstFailureSeconds` and
  `lastFailureSeconds`, per tier and for the run: from the start of testwalk, builds and waiting included, until the first and the last
  failure were told. A flake is no failure, and a green run has none. `testwalk stats` shows their medians and over how many red runs
  ([docs/scheduling.md](docs/scheduling.md#the-runs)).
- **A program under test can open a socket or a named pipe in its batch's `TMPDIR`.** That directory was so deep below testwalk's own that
  the path of a socket in it passed the system's limit (107 bytes on Linux, 103 on macOS), and .NET programs aborted. It is now
  `tw-<8 characters>/<n>` right under the `TMPDIR` testwalk was started with, readable by you alone and removed with the run. If that one
  is itself too long, as the default on macOS is, testwalk says so with both lengths and uses `/tmp`. It is no longer inside `{batch.dir}`,
  except on Windows ([docs/scheduling.md](docs/scheduling.md#slots)).
- **Two `statewalk run` nodes of one model on two adapters are two tests**: `run models/chat.kdl (adapter acp) > <scenario>`. Both had one name,
  so a result of one stood for the other. A node with `--adapter` starts a new history under the new name.
- **testwalk itself takes a tenth of the time it took.** It is a native program on Linux and macOS (arm64): a run of one
  result takes 0.03 s and not 0.37 s. `dotnet tool install` picks the package; Windows, Alpine and other systems get the portable one. How close
  each part is to its limit is in [docs/design/performance.md](docs/design/performance.md).
- **A large .NET suite no longer runs itself again for every batch.** Past 400 tests a batch had no filter; it is now filtered by class.
- **Fewer, longer batches in a long suite and on a first run:** about four a slot where a tier has no `batch-target`
  ([docs/scheduling.md](docs/scheduling.md#batches)). A tier with one keeps it.
- **`testwalk init models --seams` writes pause points for Node, Python, Rust and C++ too**, into `models/seams`, each with a test that
  fails when a normal build contains one. A `SeamDirectory` in each stops a step in another process, with the same files as .NET's
  `Statewalk.Seams`, so driver and product can be in different languages ([docs/races.md](docs/races.md)).
- **A race found by `go test -race` or ThreadSanitizer is a failed result with a name and its report**, in the `go`, `gtest` and `ctest`
  drivers and in any tier's output. It is given to the test its stacks name, and a race outside every test is a result of its own. A
  race in a command's output now fails its tier also when the command exits 0
  ([docs/races.md](docs/races.md#races-nobody-modelled)).
- **testwalk keeps a record of every run, and `testwalk stats` compares two commits.** Each run adds one line to a file beside its
  history: commit, versions, machine, selection, result, each tier's counts and times, the models' counts and the peak memory (Linux).
  No test is named in it and it stays on the machine; `--no-history` writes none. `testwalk stats --since <ref|date>` shows each tier's
  runs, failures, median times and flakes, and a commit against `HEAD`. `testwalk stats --at <ref>` prints the commands that measure an
  older commit. `summary.json` has the line as `record` ([docs/scheduling.md](docs/scheduling.md#the-runs)).
- **A run that is told to stop never ends in an abort and a core dump.** tman removes a run's temporary directory as soon as the script around
  testwalk is dead; testwalk was still ending its driver, read a file in there, and crashed. Whatever goes wrong once a stop was asked for now
  counts as the stop: the run ends its processes, says what it left and exits 2, or 143 before its first build. It no longer waits 15 s
  for a Keycloak that does not answer: a stopped teardown has 5 s, and the ledger keeps the rest for `testwalk reap`.

## 0.8.0 (2026-12-30)

- **`testwalk --reached` runs only what a change reaches**, with builds and services: the tests that are new, failed recently or are
  related to the change, and the models of the modules it reaches. A changed file in no module runs everything and is named. The
  output says per tier how many tests and models were left out ([docs/config.md](docs/config.md#testwalk---reached-only-what-a-change-reaches)).
  A changed test or model file now also counts as a change to its module when a run orders its tests.
- **One node runs a model through every level of the application.** `statewalk "run" "models/order.kdl" "--binders" "models/binders.kdl"`, without `"--binder"`,
  runs the classes, the API and the UI as the model names them. Each scenario is a test with its level in its name, and the result says at which level the product
  first differs. A level that nothing drives fails the model, as an undriven model does. Needs statewalk 1.10.0; an older one is told so
  ([docs/config.md](docs/config.md#one-model-at-every-level)).
- **A page can be walked alone:** `"--page" "my-order"` on such a node, with `"--checkpoint"` to start from saved data. It counts for no level.
- **A failed scenario shows the smallest path that still fails**, which statewalk 1.10.0 finds by replaying it with fewer steps.

## 0.7.0 (2026-12-29)

- **testwalk runs on macOS, and on Windows without WSL.** Tiers, drivers and models run there, and a killed run leaves no process
  behind. `postgres` and `keycloak` services still need Linux; the limits are in
  [Install](https://dev.standardbeagle.com/testwalk/start/install/#where-it-runs).
- **A run stops the test services it started.** Two minutes after the last run that uses the host's Postgres or Keycloak has ended,
  killed runs included, testwalk stops the container; it used to stay up until something else on the host stopped it. A service you
  started yourself, with `testwalk services up` or `docker start`, stays up
  ([docs/config.md](docs/config.md#host-test-services)). Runs of testwalk 0.6.0 and earlier are not counted as users, so use one version on a host.
- **`testwalk init models` writes a driver kit for Python, Node and Go**, one file beside the driver: it reads statewalk's requests, calls
  your functions and answers for them, with a wait helper that names the last value it saw and a test clock that `clock` actions in a
  model move. The skeletons, `samples/members`, `samples/jobqueue` and the Go template are on the kits.
- **A test service that stops answering no longer aborts the run.** A Keycloak that took the connection and never answered at
  teardown ended testwalk with an unhandled exception after 100 s, and with no summary. The run now waits 15 s, ends with its
  summary, and keeps the realm in its ledger for `testwalk reap`.
- **A run whose Postgres or Keycloak has gone says so and ends early**, as `unreadable`, instead of failing every test that
  is left ([docs/config.md](docs/config.md#a-service-that-goes-away-during-a-run)).
- **A run killed at any moment keeps every batch that had ended.** Passed tests were written every 5 s; they are now also written when
  their batch ends, before the next one begins.
- **A time-out during a pause is no failure.** When a scheduler froze the run, the tests that had not reported
  before it run again, and so does a models tier's command ([docs/scheduling.md](docs/scheduling.md#a-run-that-was-paused)).
- **The result counts what was taken over** from a run that was cut short: `kept`, in the result line's `tests` and in each tier of
  `summary.json`, for a run that fails too.
- **A dead link on `PATH` no longer aborts the run.** A link whose target is gone, loops or can't be reached ended testwalk with an
  unhandled exception. It is now passed over, as a shell does, and the next `PATH` folder is searched.
- **The dotnet driver reports a theory whose cases are known only when it runs** (`DisableDiscoveryEnumeration = true`, or data xUnit
  can't serialize) as one test under its method's name. It used to fail a passing one with "dotnet test exited 0 without reporting this test".
- **The dotnet driver runs generic theories** (`Holds<T>(T value)`). Each used to fail with "without reporting this test", because the
  type arguments in a case's name were taken for part of the method's. In a solution, a test whose argument or message holds a line like
  `Exit code: 1` no longer makes passing theories fail.
- **Runs that start at the same time all clean up old Postgres templates.** A run stopped at a template another run had just dropped, and
  passed over one still being dropped, so old templates could outlive it. Runs now take turns, and what can't be dropped no longer keeps the rest.
- **A run keeps the Postgres template it has just built.** When three other templates of the project were started during its migrations, a
  run dropped its own and failed. An old template that can't be dropped after a build no longer fails the run either: the setup line says it.
- **Batches that restore NuGet packages at the same time no longer break each other.** Each batch has its own `TMPDIR`, and NuGet kept the
  locks of the shared package folder there, so a first run could fail with "Could not find file". Batches and the listing now share
  NuGet's default scratch folder through `NUGET_SCRATCH`, unless you or the tier set it.
- **A test service that is made again leaves no volume behind.** When `testwalk services up` replaces a container that was created but
  never started, it now removes the container's unnamed volume too, and the command it prints for a Keycloak with other settings has `-v`.
  Volumes that have a name are kept ([docs/config.md](docs/config.md#host-test-services)).

## 0.6.0 (2026-12-29)

- **An application model that nothing drives fails its tier.** `statewalk check` never starts the application, and a model that was only checked used to
  pass like a test of it. Each run now counts driven, undriven and concept models apart, in its output and as `models` in the result line, and names the actions
  a driver has no binding for beside their model. `kind="concept"` on a `model` node (statewalk 1.9.0) marks a model of a design, which needs no driver
  ([docs/config.md](docs/config.md#what-a-model-proves)).
- **To upgrade:** list the application models that have no driver yet, one `known-undriven "models/order.kdl"` each. They pass with a mark. The list may only get
  shorter: an addition fails, compared with the change's base commit in git, so CI needs that commit (`fetch-depth: 0`).
- **`testwalk init models` writes one `models` tier, which fails until the driver reaches your product.** It was a tier of checks that passed at once and a named-only `models-run`.
- **The test Keycloak can be its own https sign-in provider.** `{oidc.https_issuer}` (`TESTWALK_TEST_OIDC_HTTPS_ISSUER`) is the run's
  realm at an https address Keycloak reaches and trusts, so a test can have it import an OIDC provider with no internet. A
  Keycloak made by an earlier testwalk has to be made again for it
  ([docs/config.md](docs/config.md#host-test-services)).
- **`testwalk services up` no longer removes a Keycloak made with other settings**, which took the realms of runs in progress along.
  It keeps it and prints the two commands that make it again, for when no run uses it.
- **A run no longer fails now and then on a process it has just killed.** A leftover process that took its SIGKILL between two
  reads of `/proc` was reported as a leak. A process is a leak when the host refuses to let the run kill it.
- A leaked process is named with its parent and its command line, with what looks like a secret in it replaced by `***`.
- **`testwalk init models` starts any project.** `python` is a stack of its own (found by `pyproject.toml`, `setup.py`, `manage.py` or
  `requirements.txt`), and a project in Java, Ruby, PHP, Elixir or Swift gets the Python driver, which uses the product from outside.
- **The first run after `init models` needs no docker.** Without docker on PATH the `tlc` line is written as a comment;
  `statewalk check` explores the same states. A `tlc` node on a host without docker says so before anything starts, instead of
  ending as `unreadable`.
- **A missing program comes with the step that installs it** (statewalk, docker, setsid, Python, Node.js, Go and others), and on
  macOS and Windows testwalk says where its runs work and what works there already.
- **A tier whose tests were all skipped says why**, with the reason most of them give.
- `statewalk "run"` takes `"--binders"` with `"--binder"` in place of `"--driver"`.
- Errors name the test file they were read from, `testwalk.kdl` or `worktrack-test.kdl`.

## 0.5.0 (2026-12-26)

- **A `tlc` node limits TLC's memory: 1024 MB by default, half of it Java's heap; `"--memory" "2g"` gives it more.** Java took up to a
  quarter of the machine before, so models running side by side could fill it. A run that needs more is `unreadable` and says so.

## 0.4.0 (2026-12-26)

- **A run tells the terminal how far it is** (OSC 7501), once it has run for a second: the tier and how many of its tests or model
  checks have finished, then the result. Nothing is written when standard output is not a terminal
  ([docs/scheduling.md](docs/scheduling.md#status-in-the-terminal)).
- `OSC7577_TOKEN`, a secret of the terminal, is no longer passed on to builds, tests and drivers.

## 0.3.0 (2026-12-26)

- **`testwalk kills <folder>`: which test catches which fault.** It reads the reports of runs made with and without
  faults (and what `statewalk explain --json` said of their traces), ranks the tests by the faults only they catch and
  then by faults added per second, and measures the ranking by leaving out one fault at a time. It runs and deletes nothing.
- **`--expect-violation` on `statewalk "check"` and `statewalk "tlc"` nodes**: the node passes while the model breaks an
  invariant and fails once it holds, so a model with its protection taken out runs beside the protected one. A word
  after the flag names the invariant that must break. A deadlock or a truncated exploration does not count (#11, #21).
- **A driver tier runs in batches sized by time, not one per bucket.** The failure-first order is cut into batches of
  about `batch-target` (default 20 s; `--batch-target` on the command line) from the history's seconds per test; a
  bucket boundary still ends a batch, and a test with no history counts as long. A driver may list a `group` per test
  (driver protocol, backward compatible), the unit its tool runs together; a group is never split. The dotnet driver
  groups by test class, the go driver by package.
- **Parallel slots for drivers that announce `parallel`** (the dotnet driver does). Each batch runs in a driver
  process of its own, several at once (`--slots`, `slots`, default half the cores), with its own `TMPDIR`,
  `TESTWALK_BATCH` and `TESTWALK_BATCH_DIR` (`{batch}`, `{batch.dir}` in driver arguments and `env`), made and removed
  by testwalk. A failed test's flake retry runs in another slot's process.
- **A batch whose driver dies, is killed, stalls (`batch-stall`, default 10 min) or cannot start is void, not
  failed**: its unreported tests run again in another slot. Three voids within ten minutes stop the tier with an
  infrastructure outcome (`unreadable`), never a test failure. A driver may say `void` on `done` when its tool was
  killed from outside; the dotnet driver does on exit 137.
- **A driver tier that `needs` a service runs its batches in turn** unless it names `slots`, as a models tier does: its tests
  may count on being alone with it.
- **A test reported more than once in one run (built for two frameworks) passes only when every report does**, in a retry
  too; before, the last report decided. A driver marks such a test with `repeats`; the
  dotnet, ctest (one name in two directories) and Playwright (one test in several projects) drivers do. A failed try that
  Playwright runs again (its config's own `retries`) is not a report: the test's last try is.
- **Tests left out after a failure that no result shows make the tier `unreadable`**, never a pass.
- **Waiting for tman's admission does not count as a tier's time**, nor the host's load during it as the tier's load.
- **A models tier runs each model as a batch, the models side by side** (in slots, as a driver tier does), each with
  its own directory and name (`{batch.dir}`, `{batch}`, `TMPDIR`, `TESTWALK_BATCH`). A model's nodes still run in
  order in one slot. A tier that `needs` a service runs its models in turn unless it names `slots`.
- **The batch lifecycle is a statewalk model** (`models/batches.kdl`), driven through the real queue by
  `models/BatchesDriver` in the test suite.
- **Slots from tman when it is there.** Inside a tman run the slots fit what that run holds; on its own beside tman,
  testwalk takes one hold sized to the free room (`tman hold --wait --pid`), runs its batches under it, widens or
  narrows it between waves and releases it at the end. Without tman (or with `TESTWALK_TMAN=off`), nothing changes.
- **A run that was cut short is gone on from with `--resume`** (or `TESTWALK_RESUME=1`). Each test of a driver tier that
  passes is noted on disk within seconds, so a run that is stopped or killed, or whose host goes down, leaves what it had
  proved. A next run of the same inputs (the tree with its uncommitted changes, the checkout, the host, the tools, the
  tiers and selection) runs only the rest, says so in its result and names each such test in its report. Failed, skipped
  and flaky tests run again; a run that came to its end leaves nothing; tiers judged by their requests (`route-p95`,
  `per-call`, `query-cost`) run whole; the time already spent counts in the tier's budget. `--no-history` notes nothing.
  The scheduler that stopped a run may ask for the same when it starts it again: `TMAN_RESTART`, set to anything.
- **A driver may name a test's `inputs`** (driver protocol, backward compatible): a digest of what its result depends on that
  testwalk cannot see. `--resume` runs a proved test again when they differ from what they were.
- **A running suite gives room back when it is asked.** A scheduler names a file in `TMAN_ROOM_FILE` and writes there what the
  run may use now (`{"cores": 4, "memMb": 2048, "now": false}`). Between two pieces, or at once with `now`, the run goes on
  in fewer slots, or waits in none; when it is given room again it goes on. What had reported stands, only the rest of a
  piece stopped in the middle runs again, and none of it counts as a void. A driver tier's pieces are its batches, a models
  tier's its models' commands: one stopped in the middle runs again whole, one that runs a container (`tlc`, `kw verify`) comes
  to its end first. A `run` tier is one command and gives nothing back.
  0 cores or 0 MB is no room; anything above is at least one slot. The time without room, or frozen, is not the tier's; a tier
  that had less room than it could use is only warned about its budget, and not measured again. While a tier follows the file
  it says so beside it, in a file with the extension `follows` (`{"pid": 123, "startTicks": 456}`), so that only a run that
  would answer is asked.
- **What becomes of a model's commands when its room is taken is a statewalk model** (`models/giveway.kdl`), driven through the
  real models tier by `models/GiveWayDriver`.
- **A piece stopped in the middle takes with it all that its tests started**, a process in a session of its own too (a server a
  test runs with `setsid`). Before, only its process group ended, and the rest held its memory until the run's end.
- **`batch-stall` counts only time the run really had**: a run that was frozen, or whose machine slept, is not taken for
  silent when it goes on.
- **The kept results are a statewalk model** (`models/kept.kdl`), driven through the real notes by `models/KeptDriver`.
- **A failed VSTest assertion keeps its Expected and Actual lines.** The `dotnet` driver ended a failure at the first
  line that was not indented, and VSTest indents only the first line of a message, so the event and the report held
  `Assert.Equal() Failure` and nothing of what differed. (#3)
- **`testwalk init models go --seams` writes Go pause points** into the project's `internal/seams`: the guarded
  `seams.At` call, `Arm`, `Settle` and `Release` for a driver built with `-tags statewalk`, and a test that builds the
  module's programs and fails when a normal build holds a point's name or a symbol of the package. (#20)
- **What a driver leaves running no longer holds up the run or the next batch.** A process that a test left behind in a
  session of its own and that holds the driver's stderr is waited for 5 s at most, then ended with the run; before, the
  run waited for as long as it lived. What a crashed driver left in its process group is killed before the next batch
  starts, not at the run's end.
- **One slow answer from BeagleTerm no longer stops a run's reporting.** After a single call over 5 s, the run told it
  nothing more, and the check then open showed as running for good. The end is now told again, and reporting stops only
  at the second failure.
- **A killed run's check is ended even when BeagleTerm could not be told at once.** The reap deleted the only record of it,
  so it showed as running for good. The run's ledger now keeps it until BeagleTerm has ended it.
- **A build that passed shows no errors in the Checks panel.** A line it printed in the shape of a go error
  (`gen.go:1: wrote 3 types`) was listed as one.

## 0.2.7 (2026-12-22)

- **Every run shows up in BeagleTerm's Checks panel**, however it was started, on a host that has BeagleTerm: a check per
  tier (`testwalk <tier>`) with its state, counts, failed tests by name and `file:line` for each failure that names a file
  in the repository, and one for the builds with the compiler's errors. The run's output, verdict and exit do not change.
  `TESTWALK_CHECKS=off` turns it off (docs/scheduling.md, "BeagleTerm's Checks panel").
- **A command stopped by a signal exits 143 instead of crashing.** `testwalk services up`, stopped by SIGINT or SIGTERM
  while it waited for a service, aborted with a core dump. It now says it was stopped and exits with the code a stopped
  run already uses (#40).

## 0.2.6 (2026-12-21)

- **A `statewalk` node's model may be a glob** (`statewalk "check" "models/*.kdl"`), and `{model}` in its other words
  is each model's name (`"--out" "{reports}/features/{model}"`). The node stands for one per matching file, with the
  test ids written-out nodes have, so a project whose models share a directory names each kind of node once and a
  branch that adds a model no longer edits the test file. Files a node writes beside the reports are named by its
  slot (`<line>`, or `<line>-<model>` for a glob's), so the models of one glob never share one.

- **A tier's `env "TESTWALK_KW"` names the kw its `kw` nodes run.** Only the caller's environment was read, so a tier
  that builds kw and names it reported `'kw' is not on this host's PATH`.

## 0.2.5 (2026-12-18)

- **A reap survives a directory it cannot remove.** A dead run's directory holding files a container wrote as root
  (statewalk's TLC, before statewalk ran it as the caller) made every later run on the host crash in its first reap.
  The directory is now a survivor: named, its ledger kept, and the run goes on (#15, #25).
- **The `tlc` node's container runs as the caller** (`--user <uid>:<gid>`), so it can never leave the caller anything
  it cannot remove.

## 0.2.4 (2026-12-17)

- **No realm sweep where no Keycloak is expected.** A run of a project that uses no Keycloak no longer asks the host's
  Keycloak to sweep stale run realms, so a stopped one prints nothing. `testwalk reap` still sweeps, and when it
  cannot reach Keycloak it says so once and names `testwalk services up`.

## 0.2.3 (2026-12-17)

- **testwalk's own names.** The env contract is `TESTWALK_TEST_*` (and `TESTWALK_KEEP_OUTPUT`, `TESTWALK_INPUT`,
  `TESTWALK_REPO`); state lives under `~/.config/testwalk`, `~/.local/state/testwalk` and `~/.cache/testwalk`; new host
  services are `testwalk-test-pg<major>` and `testwalk-test-kc<major>`; `testwalk init` writes `tests/Testwalk.Testing`
  and `tests/testwalk-testing`; a test host reports query counts in `x-testwalk-query-cost`. The earlier names keep
  working (docs/config.md, "Migrating from worktrack"): every variable is handed under both, read under either; an
  existing services file, its containers, ledgers, Playwright store and adapter copies are used where they are.

## Unreleased

- **The members sample reads as an adapter should.** `driver.py` is one function per action and an `observe`; the
  JSON-lines loop is `statewalk_io.py`. `members.mmd` is the model's diagram, held to the model by a test, and the
  README, the tutorial and the demo film all draw it.
- **The members sample has people.** Sally owns the team and Jeff is the member she invites, removes and restores,
  in the model, the tests and every quoted run. `app.py` serves Sally's page at `/`, where the bug can be clicked
  through, and lists members at `GET /members`.

## 0.2.2 (2026-12-17)

What tman's and BeagleTerm's runs on 0.2.1 found.

- **Selecting a run selects what it reads.** `--select "run <model>"`, or one of its scenarios, also runs the `gen`
  node that writes its scenarios. A failed scenario's repro is `testwalk --tier <tier> --select '<scenario>'`, quoted,
  and works as printed.
- **Coverage has a fixed place.** `.testwalk/coverage/<tier>/<model>.json` in the repository, printed by the run;
  `.testwalk/` ignores itself in git.
- **`{repo}`**, the repository's root, in a tier's `run`, `select`, `env`, `build` and model nodes.
- **Teardown never crashes a run.** A run that made no database never loads the database driver, so a tool updated
  under a running process cannot fail its teardown; a teardown that throws keeps its ledger and says so, never exit 134.

## 0.2.1 (2026-12-17)

What BeagleTerm's adoption found.

- **A build that fails on its code runs once.** Only a failure whose output names the host (a lock, the network, the
  disk, or a `testwalk-host-fault:` line) runs again; a compiler's error is always the code's.
- **A failed scenario says what differed.** Its finding, live event and JUnit failure carry statewalk's
  expected/observed table and the shortest path; every tier's finding now carries its report's failure message.
- **A driver fault ends only its own node.** The rest of the models tier runs, and what did not run is listed
  `NOT RUN` and skipped; with no product failure the tier is `unreadable`, naming them.
- **statewalk's coverage is kept** beside the tier's reports (`statewalk-coverage-<line>.json`).

## 0.2.0 (2026-12-17)

Verification moves left: models and TLC on every commit, kw apps in the models tier, and a starter kit per stack.

- **kw and TLC in the models tier.** `kw "check"|"verify"|"conform"|"diff"` runs kw on a kw app: a broken claim
  fails with the op sequence that breaks it; `diff` summarises the deploy window, exposure and authorization changes
  and fails only on its `--fail-on`. `tlc "<module.tla>"` runs TLC on hand-written TLA+ in a labelled, read-only
  container, one test per `--config`; `--expect-violation` pins an as-built defect.
- **`testwalk fast` and the pre-commit hook.** Only the static model checks (and `fast #true` tiers) a change
  reaches, no build; `--staged` for a hook, which `testwalk hook install` writes.
- **`testwalk init models`.** A starter lifecycle model, a driver skeleton for .NET, Node, Go, Rust or C++ (Python),
  and the `models` and `models-run` tiers; a kw app gets `kw check` and `kw verify`.
- **Starter kits.** `templates/` holds a .NET + React, Go, C++ and kw project, each with a lifecycle model, a driver
  over its public surface, unit tests and a `testwalk.kdl`; CI runs every one.
- **TLC's exit is its own.** A `tlc` container reports TLC's exit on a line of its own, so TLC's 75 (a spec error) is
  never read as tman stopping the run.
- **What tman's adoption found.** The .NET (VSTest) driver reads a test's duration from the last bracket on its
  line, so a cut theory name (`[10"···)`) is no longer lost. A tier takes its own `env` and `build` nodes, and a models tier `statewalk "gen"`, so `--tier unit`
  no longer builds the models' driver. The result line counts its tests (`tests`). The docs name `tlc <model>` ids
  and the `./test` shim that works (`tman init --shims` over an alias).
- **Open source.** Dual-licensed MIT OR Apache-2.0; CONTRIBUTING, SECURITY, a code of conduct, issue and pull
  request templates; the package carries a description, tags, an icon and the repository's URL, and installs from
  nuget.org (`dotnet tool install -g Testwalk`). `samples/members` is a team-members app with a restore bug its unit
  tests miss and its models tier finds. A docs site lives under `site/`.
- **A cargo driver.** `driver "cargo"` (args: `cargo test` flags, default `--workspace`) builds the test targets, lists each executable's tests, runs them directly with `--exact` and streams each result; its graph relates a changed file to its workspace package and every package depending on it.

- **Adopted orphans are reaped as they end.** The runner is a child subreaper, so a job a test's shell left behind
  became its child, and a killed one stayed a zombie until the teardown: its pid and group still answered
  `kill(pid, 0)`, failing a test that checks a job it killed is gone (agnt's
  `TestAwaitChildExitEndsWhenAJobOutlivesTheAgent`). Each SIGCHLD now reaps the ended children the runner did not
  start.

## 0.1.0 (2026-12-16)

The first release: worktrack's test runner, standalone, with drivers, failure-first scheduling and live
notification.

- **The engine, moved.** worktrack's `worktrack test` (tiers, builds, per-run Postgres and Keycloak, the warm
  server, the ledger that survives a kill, load-scaled time lines, query cost, bundle sizes, the credentials
  scan, the adapters) runs as `testwalk`, with the same `worktrack-test.kdl`, verdicts, exit codes and result
  JSON. A repository outside worktrack names its file `testwalk.kdl`.
- **Drivers.** `driver "<name>"` and `driver-command` hand a tier's tests to a driver over a JSON-lines
  protocol (`hello`, `list`, `run` with streamed `event`s, `graph`, `bye`). Built in: `dotnet` (Microsoft.Testing.Platform
  and VSTest), `go`, `gtest`, `ctest`, `vitest`, `playwright`.
- **Failure-first scheduling.** Unknown tests, then recent failures, then tests related to the change (the
  driver's graph or the module map), then known flakes, then the rest longest first; ranked by P(fail) per
  second from a bounded, self-pruning history per repository (`testwalk history`). `--fail-fast` and `fail-fast`.
- **Flakes.** A failed driver test runs again alone (`flake-retries`); passing labels it a flake, disclosed
  and remembered, not failing the tier.
- **Live notification.** Each failure is told the moment it is known, with its reproduction command: a
  `testwalk.event/1` JSON line on stdout, a line on stderr, BeagleTerm (`--notify beagleterm`, when `beaglectl` is
  on PATH) and any command (`--notify-command`).
- **The `models` tier.** `statewalk "check"|"tlc"|"run"` nodes run statewalk and join its results to the
  run's verdict and stream.
- **Packaging.** A .NET global tool, `Testwalk`.
