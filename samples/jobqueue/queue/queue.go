// Package queue is a small in-process job queue with leases, the kind a service keeps in front of its workers.
//
// A worker leases the next queued job and holds it for TTL. It acks the job when the work is done. A worker that
// does not ack in time loses the lease: the job goes back to the queue and another worker can lease it. A worker
// holds one lease at a time.
package queue

import (
	"errors"
	"fmt"
	"sync"
	"time"
)

var (
	ErrEmpty        = errors.New("empty")         // no job is ready to lease
	ErrBusy         = errors.New("busy")          // the worker already holds a live lease
	ErrLeaseExpired = errors.New("lease_expired") // the lease ran out before the ack; the job may be someone else's now
	ErrNotFound     = errors.New("not_found")
	ErrDuplicate    = errors.New("duplicate")
)

// Lease is what a worker holds while it works on a job. It hands the same value back to Ack.
type Lease struct {
	ID      string
	JobID   string
	Worker  string
	Expires time.Time
}

type state int

const (
	queued state = iota
	leased
	done
)

type job struct {
	id      string
	state   state
	lease   string    // the current lease's ID while leased
	expires time.Time // the current lease's deadline while leased
}

type Queue struct {
	mu      sync.Mutex
	ttl     time.Duration
	now     func() time.Time
	jobs    map[string]*job
	order   []string          // jobs in the order they were enqueued
	leases  map[string]*Lease // every lease handed out, by ID
	acked   map[string]bool   // leases that were acked
	holding map[string]string // worker -> the ID of the last lease it took
	seq     int
}

// New makes a queue whose leases last ttl. now is the clock; pass time.Now outside tests.
func New(ttl time.Duration, now func() time.Time) *Queue {
	return &Queue{ttl: ttl, now: now, jobs: map[string]*job{}, leases: map[string]*Lease{}, acked: map[string]bool{}, holding: map[string]string{}}
}

func (q *Queue) Enqueue(id string) error {
	q.mu.Lock()
	defer q.mu.Unlock()
	if _, ok := q.jobs[id]; ok {
		return ErrDuplicate
	}
	q.jobs[id] = &job{id: id}
	q.order = append(q.order, id)
	return nil
}

// ready says whether a job can be leased: it is queued, or its lease has run out.
func (q *Queue) ready(j *job) bool {
	return j.state == queued || (j.state == leased && !q.now().Before(j.expires))
}

// Lease hands the worker the oldest ready job.
func (q *Queue) Lease(worker string) (Lease, error) {
	q.mu.Lock()
	defer q.mu.Unlock()
	if id, ok := q.holding[worker]; ok && q.live(q.leases[id]) {
		return Lease{}, ErrBusy
	}
	for _, id := range q.order {
		j := q.jobs[id]
		if !q.ready(j) {
			continue
		}
		q.seq++
		l := &Lease{ID: fmt.Sprintf("lease-%d", q.seq), JobID: id, Worker: worker, Expires: q.now().Add(q.ttl)}
		j.state, j.lease, j.expires = leased, l.ID, l.Expires
		q.leases[l.ID] = l
		q.holding[worker] = l.ID
		return *l, nil
	}
	return Lease{}, ErrEmpty
}

// Ack marks the lease's job done.
func (q *Queue) Ack(l Lease) error {
	q.mu.Lock()
	defer q.mu.Unlock()
	j, ok := q.jobs[l.JobID]
	if !ok {
		return ErrNotFound
	}
	// The job must still be leased, and the lease still live: a worker that took too long has lost the job.
	if j.state != leased || !q.now().Before(j.expires) {
		return ErrLeaseExpired
	}
	j.state = done
	q.acked[l.ID] = true
	return nil
}

func (q *Queue) live(l *Lease) bool {
	return l != nil && !q.acked[l.ID] && q.now().Before(l.Expires)
}

// Status is a job's state as an operator's dashboard shows it: "queued", "leased" or "done".
func (q *Queue) Status(id string) (string, error) {
	q.mu.Lock()
	defer q.mu.Unlock()
	j, ok := q.jobs[id]
	switch {
	case !ok:
		return "", ErrNotFound
	case j.state == done:
		return "done", nil
	case q.ready(j):
		return "queued", nil
	default:
		return "leased", nil
	}
}

// LeaseStatus says what became of a lease: "active", "expired" or "acked".
func (q *Queue) LeaseStatus(id string) (string, error) {
	q.mu.Lock()
	defer q.mu.Unlock()
	l, ok := q.leases[id]
	switch {
	case !ok:
		return "", ErrNotFound
	case q.acked[id]:
		return "acked", nil
	case q.live(l):
		return "active", nil
	default:
		return "expired", nil
	}
}
