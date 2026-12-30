# Design: load-aware batches, on one machine and across several

Status: design. Phase 1 (one machine) is being built; Phase 2 (several machines) is built after Phase 1 lands.
Nothing here is shipped yet; [scheduling.md](../scheduling.md) and [driver-protocol.md](../driver-protocol.md)
describe what is.

## The problem

Today a suite is one process. Under a scheduler that books a job's cores and memory up front (tman, a CI
runner, a shared box), that one process books the suite's whole peak, waits for a near-empty machine, and then
floods it. Splitting a suite across CI runners has been a loss before because every shard paid checkout,
restore and build again.

The goal: run a suite as small batches sized to the capacity that is free now, widen as capacity frees, narrow
under pressure, never the whole suite at once; optionally spread one suite's batches over several machines from
one queue, building once. Failure-first order (scheduling.md) holds throughout, and a fault in a machine fails
only that machine's batches, never the tests.

## Measurements behind it

Taken on one large .NET project (about 12,600 tests in 840 classes) and its statewalk models tier (about 13,000
scenarios in 38 models), on a 32-core Linux runner; a week of real fleet history replayed for the scheduling.

- **The suite is not CPU-bound.** The .NET suite ran 111 s wall for 204 s of test time at 0.77 cores mean, about
  2 at peak, 2.8 GB, while it booked 5 cores. Per class: p50 0.011 s, p90 0.4 s, max 36.6 s. The serial
  (`DisableParallelization`) collections total 8.4 s.
- **A batch has a fixed cost.** One `dotnet test --no-build` process costs about 2.5 s whatever it runs (1 test
  2.55 s, 50 tests 3.6 s, 500 tests 9.7 s; 0.4-1 GB). A per-test batch is almost all overhead; a class-packed
  batch of 15-30 s pays 10-15%. Two batch processes side by side on 4 cores took 69.5 s against 111 s for one.
- **Build once is cheap to ship.** Checkout 0.5 s, restore 2-6 s, cold build 113 s, incremental 12-30 s. The test
  output is 196 MB (71 MB compressed) and runs from a copied directory at the same speed. Tests that read the
  source tree (here 232 tests in 52 classes) also need a source snapshot (`git archive`, 68 MB, 0.5 s).
- **The models tier is one long serial run.** 606 s for 553 s of scenario time, one scenario at a time; two models
  were 68% of it.
- **Replay** of a week (152 suite runs among about 13,700 other jobs on four runners; per-batch inputs are
  estimates): suite p50/p90 wall today 156/638 s; batched on one machine under a single hold 123/458 s (warm
  build) to 213/498 s (cold); batched across the runners from one queue 123/268 s to 213/379 s; core-hours 44.2
  to 37.5; other jobs' waits essentially unchanged (suites were under 0.5% of booked core-seconds).

## Phase 1: one machine

1. **Batches by time.** Tests are packed into batches of a target duration (default about 20 s, longer in a suite that would make
   more than about four batches a slot: [performance.md](performance.md)) from the
   history's per-test seconds, cut from the failure-first order; a bucket boundary still ends a batch, so the
   early buckets report first. The unit is the driver's: the .NET driver packs whole test classes (where xUnit's
   fixtures and ordering live); a statewalk models tier batches by model, with a large model's scenarios split
   into chunks of about 30 s. A test with no history counts as long.
2. **Slots.** Several batches run at once, each in its own driver process.
3. **Isolation per batch.** Each batch gets its own `TMPDIR`, its own output directory and a batch id a project
   can use for instance names; coverage and other per-model files are written per batch and merged. A batch must
   be able to run on any machine, in any order, next to any other batch.
4. **Capacity.** Under a scheduler that books fixed amounts, testwalk takes one hold for the suite sized to what
   is free now, runs its batches as nested runs under it (nested runs book nothing), and releases and re-takes
   the hold between waves to widen or narrow. Without a scheduler: a configured slot count. Under tman a batch
   is admitted only if it ends before the machine's next promised start for a big job; batches are short and
   bounded, so they backfill and drain before a promise on their own.
5. **Void and drain.** A batch whose driver dies, is OOM-killed, makes no progress past a bound, or cannot start
   is void: its unreported tests are requeued, never recorded as failed. Several voids in a short window stop the
   machine taking batches, and the run ends with an infrastructure outcome, not a test failure.
6. **A statewalk model** of the batch lifecycle (queued, running, voided, requeued, done; slots; drain), with a
   driver against the real scheduler code.

## Phase 2: several machines

testwalk owns a multi-machine run's queue, report and history. An outside fleet tool (BeagleTerm's fleet view,
for one) supplies the machine list and health and shows progress; testwalk stays fully usable without it.

1. **One coordinator: the testwalk process that started the run.** It holds the batch queue in failure-first
   order, the one report and the one history write, and journals each batch as it settles (`run.json`,
   `batches.jsonl` in the run's reports) so `testwalk resume <run>` carries a stopped run on. Nothing else holds
   state: a worker that dies loses only its batch, which is requeued.
2. **Machines come from a provider.** Built in: a static list (`hosts` in testwalk.kdl, or `--hosts`) over ssh,
   or local slots only (Phase 1). Pluggable: `machines-command "<cmd>"`, re-run every wave, prints one JSON line
   per machine (`host`, `transport`, free cores and memory, healthy, setup fingerprint). **The provider decides
   membership**: a machine joins only while the provider lists it as free; testwalk never assumes a machine.
3. **Workers.** `testwalk worker`, started on a machine over the transport's stdio (`ssh host testwalk worker`,
   or a local process). It speaks the driver protocol plus `hello` (version), `fetch` (the build), `env` (the pin
   check) and `run`. No listening port and no network service. Each worker takes its own hold on its own machine
   from that machine's scheduler, sized from what it reports free; each machine's scheduler judges its own
   admission and promises, and the coordinator never books for another machine.
4. **Version check.** A worker whose testwalk version differs from the coordinator's refuses at `hello` with a
   version mismatch, naming both versions, and the machine does not join. A worker never half-works on another
   version's protocol.
5. **Build once, ship by hash.** The build key is the commit, a digest of the dirty tree, the SDK version and the
   runtime identifier. The first worker builds, or **reuses a matching build from an earlier run on that machine
   (exact key)**. Joiners fetch the build (output plus source snapshot) from the coordinator over the same stdio,
   cached under `~/.cache/testwalk/builds/<key>`. **The stream is bounded and verified**: a fetch has size caps
   (per file and in total, refused before allocating past them), and the fetched build is checked against its
   content hash before any of it runs; a mismatch discards it and the machine does not join. A worker that joins
   late takes only batches still queued; one that leaves early finishes or abandons its batch, and an abandoned
   batch is requeued.
6. **Pinned environment.** A batch carries the tier's env contract plus its own `TMPDIR`, output directory and
   batch id. At `env` the worker reports a setup fingerprint (SDK, runtime, OS and kernel major, and a setup id if
   the provider gives one); a mismatch with the build key's SDK or runtime keeps the machine out. Differing setups
   therefore show as "not joined", never as test failures.
7. **Machine faults against test failures.** A batch is void on a worker death, OOM, no progress past a bound, a
   dead transport, or refused connections and dead services the driver reports. Several voids or failures within
   a window on one machine drain it: no new batches, and its queued work moves elsewhere. A failed test is retried
   on a different machine: if it passes there it is recorded as an infrastructure fault against the first machine,
   never as a test failure and never as a flake mark in the history; if it fails on two machines it is a real
   failure. A run whose machines all drained ends as an infrastructure outcome (stopped, no verdict), never red.
8. **Progress.** The event stream gains `batch` events (queued, running, voided, requeued, done; machine and
   seconds) and `machine` events (joined, refused with its reason, drained). `--notify` hooks map them for an
   outside view; without one it is stdout JSON and stderr lines, as today.
9. **Models.** The Phase 1 lifecycle model gains the machine lifecycle (joining, ready, draining, gone), the fetch
   (none, fetched, verified, refused) and the cross-machine retry verdict, with invariants: no batch is counted
   twice or lost, a voided batch is never counted failed, a fail-then-pass across machines is infrastructure, and
   an unverified build never runs.

## Decisions

- Reuse a matching build from an earlier run on the same machine, by exact key: yes.
- The provider decides membership; a machine joins only while the provider says it is free.
- The worker stdio carries builds, so it is bounded: size caps, and a hash check before a fetched build is used.
- `testwalk worker` refuses on a version mismatch with the coordinator.
- One hold per suite per machine, batches nested under it, re-taken between waves; no growable hold is needed
  from the scheduler (release and re-book peaked at a few bookings a minute per machine in the replay). A
  scheduler's "free for a run of length T" figure is what the batch sizer reads when it exists.

## Related

- The fleet scheduling design this works under: tman's scheduling design (standardbeagle/tman PR #81).
