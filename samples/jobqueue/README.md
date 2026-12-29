# jobqueue: a late ack that finishes another worker's job

A job queue with leases, written in Go, and the testwalk setup that finds a bug in how it accepts acks. Everything
here is Go: the queue, its unit tests and the adapter statewalk drives it through.

## The app

`queue` is the kind of in-process queue a service keeps in front of its workers, and the same rules as a
Postgres `SKIP LOCKED` table or a cloud queue's visibility timeout:

- a worker leases the oldest ready job and holds it for 30 seconds;
- it acks the job when the work is done, and the job is finished;
- a worker that has not acked in 30 seconds loses the lease, the job goes back to the queue, and another worker
  can lease it.

A worker that took too long must not be able to finish the job anyway. Its ack has to be refused, because by then
the job is queued again or another worker holds it.

## What goes wrong

`Ack` checks that the job is still leased and that the lease has not run out:

```go
if j.state != leased || !q.now().Before(j.expires) {
	return ErrLeaseExpired
}
```

`j.expires` is the deadline of the job's current lease, which is not necessarily the caller's. When worker 1
runs past its 30 seconds and worker 2 leases the job, the job is leased again with a fresh deadline. Worker 1's
late ack passes both checks and marks the job done while worker 2 is still working on it. Worker 2's own ack is
then refused, so its result is thrown away, and whatever worker 1 wrote is what the job ends with.

The seven unit tests in `queue/queue_test.go` pass. One of them checks this case: an ack after the lease expired is
refused. It passes because nobody leased the job again before the late ack, so the job is still queued and the
first check refuses it.

## The model

`models/jobqueue.kdl` has two machines. The job is `Queued`, `Leased` or `Done`. Each of two workers is `Idle`,
`Holding` a live lease, or `Lapsed`: it still has its lease in hand, and the lease has run out. Thirty seconds
passing is an environment action, `expire`, which the adapter carries out by moving the queue's test clock. `ack`
has no move from `Lapsed`, so the model expects a lapsed worker's ack to be refused with `lease_expired`.

```
lease  (Idle | Lapsed) -> Holding    when j1 is Queued;  j1 Queued -> Leased
ack    Holding -> Idle                                   j1 Leased -> Done
expire j1 Leased -> Queued                               every Holding worker -> Lapsed
```

`statewalk check` explores the model's 12 reachable states. `statewalk gen` writes one scenario for each of its 8
transitions and 14 pairs of transitions, each reached by the shortest route, and 12 refusal scenarios, 34 in all;
with `--refusals`, the run also tries every action the model forbids after each step.

## The adapter

`models/driver/main.go` has one function per action. Each one calls the queue's exported API, the way a service
built on the package would, and `observe` reads a job's status and each worker's lease status back:

```go
func lease(worker string) error {
	l, err := q.Lease(worker)
	if err == nil {
		leases[worker] = l
	}
	return err
}

// ack hands back the lease the worker holds, live or not, as a worker that finished late would.
func ack(worker string) error { return q.Ack(leases[worker]) }
```

`expire` is not a function here. The queue is made with the kit's test clock, `queue.New(ttl, clock.Now)`, and the
driver is served with `Advance: clock.Advance`, which moves that clock by the time the model states.

The JSON-lines loop statewalk talks to is `statewalk_io.go` beside it, the driver kit `testwalk init models` writes for Go.

## Run it

You need Go 1.22 or later, testwalk and statewalk ([install](https://dev.standardbeagle.com/testwalk/start/install/)).

```sh
testwalk
```

The sample ships with the bug, so the run fails. The `unit` tier passes; the `models` tier fails 4 of its 34
scenarios, each on a lapsed worker's ack that the queue accepted. An excerpt:

```
unit  7 tests  0.00 s  wall 2.47 s  ok
models  statewalk check models/jobqueue.kdl: 1 passed, 0 failed, 0 not checked
models  statewalk gen models/jobqueue.kdl: 1 passed, 0 failed, 0 not checked
FAIL models run models/jobqueue.kdl > refusals when j1=Leased, w1=Lapsed, w2=Holding (0.02 s): accepted-forbidden:
  the product performed ack on w1 as svc, which the model forbids (state: w1 is Lapsed and ack has no move from it);
  path: enqueue on j1 as svc → lease on w1 as svc → expire on j1 as svc → lease on w2 as svc → ack on w1 as svc
  (expect refused)
models  statewalk run models/jobqueue.kdl: 30 passed, 4 failed, 0 not checked
```

The path is the bug in four steps: worker 1 leases the job, its lease runs out, worker 2 leases the job, and
worker 1 acks. The four failures are two worlds, each reached by two scenarios: worker 1 lapsed while worker 2
holds the job, and the same with the workers swapped. The refusal scenarios start in those worlds, and the pair
scenarios "expire, then lease" end in them.

## The fix

The ack must come from the job's current lease. One condition in `Ack`, in `queue/queue.go`:

```diff
-	if j.state != leased || !q.now().Before(j.expires) {
+	if j.state != leased || j.lease != l.ID || !q.now().Before(j.expires) {
```

Run `testwalk` again and every scenario passes:

```
models  statewalk run models/jobqueue.kdl: 34 passed, 0 failed, 0 not checked
```

In a SQL-backed queue the same fix is the lease token in the `WHERE` clause of the update that finishes the job.

## Without testwalk

```sh
go test ./...
statewalk check models/jobqueue.kdl
statewalk gen models/jobqueue.kdl --out out/features
statewalk run models/jobqueue.kdl out/features --driver "go run ./models/driver" --refusals
```
