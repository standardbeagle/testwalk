// The adapter between models/jobqueue.kdl and the queue package: one function per action, one to read a state.
// It drives the package's exported API, the surface a service built on it calls, and never its internals. The
// queue's clock is a test clock the adapter moves when the model says time passes.
//
// main at the bottom is statewalk's side: JSON lines on stdin and stdout, the same for every adapter.
package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"os"
	"time"

	"example.com/jobqueue/queue"
)

const ttl = 30 * time.Second

var (
	now    time.Time
	q      *queue.Queue
	leases map[string]queue.Lease // the lease each worker (w1, w2) last took, as the worker holds it
)

func reset() {
	now = time.Date(2026, 1, 1, 9, 0, 0, 0, time.UTC)
	q = queue.New(ttl, func() time.Time { return now })
	leases = map[string]queue.Lease{}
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

// expire lets the time a lease lasts go by.
func expire(by time.Duration) { now = now.Add(by) }

var actions = map[string]func(instance string) error{"enqueue": enqueue, "lease": lease, "ack": ack}

// The queue's word for each state, as the model names it.
var jobStates = map[string]string{"queued": "Queued", "leased": "Leased", "done": "Done"}
var workerStates = map[string]string{"active": "Holding", "expired": "Lapsed", "acked": "Idle"}

func observe(machine, instance string) string {
	if machine == "Job" {
		s, err := q.Status(instance)
		if errors.Is(err, queue.ErrNotFound) {
			return "None"
		}
		return jobStates[s]
	}
	l, ok := leases[instance]
	if !ok {
		return "Idle"
	}
	s, _ := q.LeaseStatus(l.ID)
	return workerStates[s]
}

// statewalk's side of the adapter.

type request struct {
	ID       int    `json:"id"`
	Op       string `json:"op"`
	Machine  string `json:"machine"`
	Action   string `json:"action"`
	Instance string `json:"instance"`
	ClockBy  string `json:"clockBy"`
}

type reply map[string]any

func answer(r request) reply {
	switch r.Op {
	case "hello":
		return reply{"result": "ok", "driver": "jobqueue-go", "adapters": []string{"api"}, "capabilities": []string{"clock"}}
	case "reset":
		reset()
		return reply{"result": "ok"}
	case "advance":
		by, err := isoDuration(r.ClockBy)
		if err != nil {
			return reply{"result": "fault", "message": err.Error()}
		}
		expire(by)
		return reply{"result": "done"}
	case "perform":
		act, ok := actions[r.Action]
		if !ok {
			return reply{"result": "unsupported", "message": r.Action}
		}
		if err := act(r.Instance); err != nil {
			return reply{"result": "refused", "code": err.Error()}
		}
		return reply{"result": "done"}
	case "observe":
		return reply{"result": "ok", "state": observe(r.Machine, r.Instance), "fields": map[string]any{}}
	case "bye":
		return reply{"result": "ok"}
	}
	return reply{"result": "unsupported", "message": r.Op}
}

// isoDuration reads the seconds form statewalk sends for a clock step, such as PT31S.
func isoDuration(s string) (time.Duration, error) {
	if len(s) < 3 || s[:2] != "PT" {
		return 0, errors.New("unsupported clock step " + s)
	}
	return time.ParseDuration(s[2:len(s)-1] + "s")
}

func main() {
	reset()
	in := bufio.NewScanner(os.Stdin)
	out := json.NewEncoder(os.Stdout)
	for in.Scan() {
		var r request
		if err := json.Unmarshal(in.Bytes(), &r); err != nil {
			continue
		}
		rep := answer(r)
		rep["id"] = r.ID
		_ = out.Encode(rep)
		if r.Op == "bye" {
			return
		}
	}
}
