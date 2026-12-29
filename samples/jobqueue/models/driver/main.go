// The adapter between models/jobqueue.kdl and the queue package: one function per action, one to read a state.
// It drives the package's exported API, the surface a service built on it calls, and never its internals. The
// queue's clock is a test clock, which the kit moves when the model says time passes.
//
// statewalk_io.go beside it is testwalk's driver kit for Go: statewalk's side, the same for every adapter.
package main

import (
	"errors"
	"time"

	"example.com/jobqueue/queue"
)

const ttl = 30 * time.Second

var (
	clock  Clock
	q      *queue.Queue
	leases map[string]queue.Lease // the lease each worker (w1, w2) last took, as the worker holds it
)

func reset(Request) Reply {
	clock.Set(time.Date(2026, 1, 1, 9, 0, 0, 0, time.UTC))
	q = queue.New(ttl, clock.Now)
	leases = map[string]queue.Lease{}
	return Ok()
}

func enqueue(job string) error { return q.Enqueue(job) }

func lease(worker string) error {
	l, err := q.Lease(worker)
	if err == nil {
		leases[worker] = l
	}
	return err
}

// ack hands back the lease the worker holds, live or not, as a worker that finished late would.
func ack(worker string) error { return q.Ack(leases[worker]) }

// on is an action on the request's instance; the error the queue answers is its refusal.
func on(act func(instance string) error) func(Request) Reply {
	return func(r Request) Reply {
		if err := act(r.Instance); err != nil {
			return Refused(err.Error())
		}
		return Done()
	}
}

// The queue's word for each state, as the model names it.
var jobStates = map[string]string{"queued": "Queued", "leased": "Leased", "done": "Done"}
var workerStates = map[string]string{"active": "Holding", "expired": "Lapsed", "acked": "Idle"}

func observe(r Request) Reply {
	if r.Machine == "Job" {
		s, err := q.Status(r.Instance)
		if errors.Is(err, queue.ErrNotFound) {
			return State("None")
		}
		return State(jobStates[s])
	}
	l, ok := leases[r.Instance]
	if !ok {
		return State("Idle")
	}
	s, _ := q.LeaseStatus(l.ID)
	return State(workerStates[s])
}

func main() {
	Serve(Driver{
		Name:    "jobqueue-go",
		Actions: map[string]func(Request) Reply{"enqueue": on(enqueue), "lease": on(lease), "ack": on(ack)},
		Observe: observe,
		Reset:   reset,
		Advance: clock.Advance, // expire: the time a lease lasts goes by
	})
}
