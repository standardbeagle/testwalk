# The driver protocol (version 1)

A tier with a driver hands the listing, ordering and running of its tests to a program that knows the
language's test tool. testwalk decides the order (see [scheduling.md](scheduling.md)) and judges the
results; the driver only lists, runs and relates. Any program in any language can be a driver: it reads
JSON lines on stdin and writes JSON lines on stdout. testwalk ships built-in drivers for .NET, Go,
GoogleTest, CTest, Vitest and Playwright (`testwalk driver <name>` serves them).

```kdl
tier "unit" {
  driver "go" "./..."                       // a built-in driver and its arguments
}
tier "custom" {
  driver-command "python3" "tools/driver.py" // any program that speaks the protocol
  flake-retries 1                            // a failed test runs again alone this many times (0 to 5; default 1)
}
```

A driver tier takes no `run` and no `select`: the driver runs its tests and testwalk selects among the ones it
lists. Its results are written as one JUnit file, so `reports` is `junit` whether or not the tier says so, and
`floor`, `budget`, `per-call` and the rest judge it as any JUnit tier. Its arguments take the tier's
placeholders (`{reports}`, `{pg.host}`, ...). The driver starts through the run's ledger like every process of
the run: in its own process group, named in the ledger before it starts, with the tier's env contract.

## Framing

- One JSON object per line, UTF-8, on the driver's stdin (requests) and stdout (replies). Nothing else goes on
  stdout: a driver's diagnostics go to stderr, which testwalk keeps as the tier's output.
- Every request carries an integer `id`; every reply to it carries the same `id`. testwalk sends one request at
  a time and waits for its last reply before the next.
- Any request may be answered `{"id":N,"op":"error","message":"..."}`, and one the driver does not know
  `{"id":N,"op":"unsupported"}`. Either, a reply that is not JSON, or a driver that exits mid-request, ends the
  tier `unreadable` (the driver's fault, never the change's), quoting the end of the driver's stderr.
- A driver never waits on a timer. It waits on its test tool's output.

## Requests

### hello

```json
{"id":1,"op":"hello","protocol":1,"root":"/abs/repo","args":["./..."]}
{"id":1,"op":"hello","driver":"go","version":"0.2.5","protocol":1,"capabilities":["list","run","graph","parallel"]}
```

`args` are the built-in driver's arguments from the tier (empty for `driver-command`, whose arguments are its
command line). `capabilities` must include `list` and `run`; `graph` and `parallel` are optional.

`parallel` says a fresh driver may be sent `run` after `hello` alone, with no `list` first, and that several such
drivers may run at once in one tree. testwalk then lists through one driver and runs each batch in a driver process
of its own, several at once ([scheduling.md](scheduling.md#slots)), each batch with its own `TMPDIR`, `TESTWALK_BATCH`
and `TESTWALK_BATCH_DIR`. A driver that keeps state between `list` and `run` (a map from id to binary, say) must not
announce it; it then runs every batch in turn in the one process that listed them, as before.

### list

```json
{"id":2,"op":"list"}
{"id":2,"op":"list","tests":[{"id":"example.com/m/calc.TestAdd","name":"TestAdd","file":"calc/calc_test.go","suite":"example.com/m/calc","group":"example.com/m/calc"}]}
```

`id` is unique within the tier and stable across runs (the history is keyed by it); `run` takes it, and
`--select` matches it (an item equal to the id or the name, or contained in the id). `file` is the test's
source, relative to the repository root, when the driver knows it: a test in a changed file is run first, and
`--select` with a file or folder that exists selects by it alone ([config.md](config.md#what---select-takes)).
With a selection, a tier that needs a service or a browser is listed before those are up, and its `env` and
variables have no value of theirs yet; a driver without `parallel` is then started and asked to list again when its tests run.
`group` is optional: the unit the driver's tool runs together at no extra cost (a .NET test class, a Go package).
testwalk keeps a group in one batch (see [scheduling.md](scheduling.md#batches)); a test with no
`group` is a unit of its own. A driver that sends no `group` works as before, with every test its own unit.
`"splits":true` is optional: the group may be cut in two, its quick tests ahead of its slow ones, because that costs only one more start
of the tool. The group is cut only when each of its tests says so. The Go driver sends it for every test.
`"repeats":true` is optional: the tool may report this test more than once in one run, for example once for each
framework it is built for. It then passes only when every report does.
`inputs` is optional: a digest of what the test's result depends on that testwalk cannot see. `--resume`
([scheduling.md](scheduling.md#going-on-from-a-run-that-was-cut-short)) runs a test that had passed again when it differs.

### graph

```json
{"id":3,"op":"graph","changed":["calc/calc.go","README.md"]}
{"id":3,"op":"graph","related":["example.com/m/calc.TestAdd"]}
```

The listed tests the changed files reach (by import, include or dependency). Sent only to a driver that
announced `graph`, and only when the change touched something.

### run

```json
{"id":4,"op":"run","ids":["example.com/m/calc.TestSub","example.com/m/calc.TestAdd"],"reports":"/tmp/.../unit/reports"}
{"id":4,"op":"event","test":"example.com/m/calc.TestSub","outcome":"fail","seconds":0.004,"message":"calc_test.go:12: got 1, want 0","output":"...","repro":["go","test","-count=1","-run","^TestSub$","example.com/m/calc"]}
{"id":4,"op":"event","test":"example.com/m/calc.TestAdd","outcome":"pass","seconds":0.001}
{"id":4,"op":"done","exitCode":1}
```

Run the ids, in the given order as far as the tool allows, and send each test's `event` the moment the tool
reports it: testwalk tells a failure as soon as its event arrives. `outcome` is `pass`, `fail` or `skip`;
`seconds`, `message`, `output` and `repro` (the argv that runs the test alone) are optional; a skip's `message` says why, in the results. `"final":true` on a
`fail` says that no later pass takes it back, so testwalk does not retry it (a detected race). A test that was
asked for and never reported must be reported `fail` (a package that did not build, a binary that crashed), unless
the tool was killed from outside before it got there: then `done` carries `"void":"<why>"` (the built-in .NET
driver says so when `dotnet test` exits 137, SIGKILL, as the OOM killer and a memory limit kill), and testwalk runs
the unreported tests again rather than failing them.
testwalk records a test with no event as failed, with the message `driver <name> never reported this test`,
and tells it as a `fail` event. `done` ends the request; its `exitCode` is the tool's, for the
record (the verdict comes from the events). `reports` is a directory the driver may write to (the built-in
JavaScript drivers put their reporter there).

A driver may also say what each part of the request took, once the part has ended (since 0.9.0; an older testwalk refuses the line, so
send it only when you know who asks):

```json
{"id":4,"op":"cost","tests":["example.com/m/calc.TestSub","example.com/m/calc.TestAdd"],"seconds":139.2,"processorSeconds":4.1,"memMb":210,"stall":0.02}
```

`tests` are those that one tool process ran, `seconds` its time by the clock, `processorSeconds` the processor time of its whole process
tree, `memMb` the most memory that tree held (optional), and `stall` the share of that time in which work on the host waited for a processor
(optional). testwalk books the group with it in the next run ([scheduling.md](scheduling.md#what-a-batch-is-booked-with)). The built-in
drivers send it on Linux.

testwalk sends one `run` per batch: the failure-first order cut into batches of about the tier's `batch-target`
(20 s unless it says otherwise) from the history's seconds per test, a bucket boundary ending a batch, a group
kept together unless it `splits` ([scheduling.md](scheduling.md#batches)). Then one `run` per failed test, alone, for each flake retry:
to a `parallel` driver in another slot's process when another slot is idle.

A batch whose driver exits mid-request, faults, answers `error`, says `void`, or sends no event for the tier's
`batch-stall` (10 minutes unless it says otherwise) is **void**, not failed: its unreported tests are queued again,
for another slot ([scheduling.md](scheduling.md#void-and-drain)). Before a single batch has run (`hello`, `list`,
`graph`), a driver fault still ends the tier `unreadable`.

### bye

```json
{"id":9,"op":"bye"}
```

No reply. The driver exits. testwalk then closes its stdin and, past that, the run's teardown ends its group.

## What testwalk does with the results

- Each event's test is remembered in the repository's history (outcome, seconds, file), which orders the next
  run.
- A failure is told at once: a JSON line on stdout (`testwalk.event/1`), a line on stderr, and the hooks.
- A failed test is run again alone (`flake-retries`). One that passes then is a flake: told as a `flake` event,
  disclosed in the result, marked in the history, and it does not fail the tier. One that fails every time
  fails the tier, named with its message.
- The tier's results become `testwalk-driver.xml` (JUnit, one testcase per test id) in the tier's reports, which
  the caller receives as every tier's reports.

## Built-in drivers

| driver | arguments | lists with | runs with | graph |
|---|---|---|---|---|
| `dotnet` (parallel) | the test project or solution, then `dotnet test` flags | `dotnet test --list-tests` (group: the test class) | `dotnet test --no-build --filter-method ...` (Microsoft.Testing.Platform, per `global.json`) or `--filter FullyQualifiedName=...` (VSTest), live from its per-test lines | namespace graph of the repository's C# |
| `go` (parallel since 0.9.0) | package patterns (default `./...`), then `--` and `go test` flags | `go test -list . -json` (group: the package) | `go test -json -run '^(A\|B)$' <pkg>` | `go list -deps` and test imports |
| `gtest` | test binaries, `--compile-commands <file>` | `--gtest_list_tests` (+ JSON for files) | `--gtest_filter=A.B:C.D`, live from `[ OK ]`/`[ FAILED ]` lines | includes, resolved with `compile_commands.json` |
| `ctest` | build directory (default `build`), then ctest flags | `ctest --show-only=json-v1` | `ctest -R '^(a\|b)$' --output-on-failure`, live from its progress lines | none |
| `vitest` | project directory, then vitest flags | `vitest list --json` | `vitest run` with testwalk's reporter | relative imports |
| `playwright` | project directory, then playwright flags | `playwright test --list --reporter=json` | `playwright test` with testwalk's reporter | relative imports |
| `cargo` | `cargo test` flags (default `--workspace`), e.g. `-p my-crate` | `cargo test --no-run --message-format json`, then each test executable's `--list --format terse` | each test executable directly with `--exact` filters, live from its `test x ... ok` lines (doc tests are not run) | `cargo metadata`: the file's workspace package and every workspace package depending on it |

A tier with no driver runs whole, as before, judged from its reports; its tests are still remembered, and its
failures are told when the tier ends.
