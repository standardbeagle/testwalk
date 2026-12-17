package queue

import (
	"errors"
	"testing"
	"time"
)

type clock struct{ t time.Time }

func (c *clock) now() time.Time          { return c.t }
func (c *clock) advance(d time.Duration) { c.t = c.t.Add(d) }

func setup(t *testing.T) (*Queue, *clock) {
	t.Helper()
	c := &clock{t: time.Date(2026, 1, 1, 9, 0, 0, 0, time.UTC)}
	q := New(30*time.Second, c.now)
	if err := q.Enqueue("j1"); err != nil {
		t.Fatal(err)
	}
	return q, c
}

func status(t *testing.T, q *Queue, id string) string {
	t.Helper()
	s, err := q.Status(id)
	if err != nil {
		t.Fatal(err)
	}
	return s
}

func TestLeaseThenAckFinishesTheJob(t *testing.T) {
	q, _ := setup(t)
	l, err := q.Lease("w1")
	if err != nil {
		t.Fatal(err)
	}
	if got := status(t, q, "j1"); got != "leased" {
		t.Fatalf("after lease: %s", got)
	}
	if err := q.Ack(l); err != nil {
		t.Fatal(err)
	}
	if got := status(t, q, "j1"); got != "done" {
		t.Fatalf("after ack: %s", got)
	}
}

func TestALeasedJobIsNotLeasedTwice(t *testing.T) {
	q, _ := setup(t)
	if _, err := q.Lease("w1"); err != nil {
		t.Fatal(err)
	}
	if _, err := q.Lease("w2"); !errors.Is(err, ErrEmpty) {
		t.Fatalf("second lease: %v", err)
	}
}

func TestAWorkerHoldsOneLeaseAtATime(t *testing.T) {
	q, _ := setup(t)
	_ = q.Enqueue("j2")
	if _, err := q.Lease("w1"); err != nil {
		t.Fatal(err)
	}
	if _, err := q.Lease("w1"); !errors.Is(err, ErrBusy) {
		t.Fatalf("second lease for w1: %v", err)
	}
}

func TestAnExpiredLeaseGoesBackToTheQueue(t *testing.T) {
	q, c := setup(t)
	if _, err := q.Lease("w1"); err != nil {
		t.Fatal(err)
	}
	c.advance(31 * time.Second)
	if got := status(t, q, "j1"); got != "queued" {
		t.Fatalf("after expiry: %s", got)
	}
	if _, err := q.Lease("w2"); err != nil {
		t.Fatalf("w2 cannot lease the expired job: %v", err)
	}
}

func TestAckAfterTheLeaseExpiredIsRefused(t *testing.T) {
	q, c := setup(t)
	l, _ := q.Lease("w1")
	c.advance(31 * time.Second)
	if err := q.Ack(l); !errors.Is(err, ErrLeaseExpired) {
		t.Fatalf("late ack: %v", err)
	}
	if got := status(t, q, "j1"); got != "queued" {
		t.Fatalf("after a refused ack: %s", got)
	}
}

func TestAckingTwiceIsRefused(t *testing.T) {
	q, _ := setup(t)
	l, _ := q.Lease("w1")
	if err := q.Ack(l); err != nil {
		t.Fatal(err)
	}
	if err := q.Ack(l); !errors.Is(err, ErrLeaseExpired) {
		t.Fatalf("second ack: %v", err)
	}
}

func TestLeaseStatusFollowsTheLease(t *testing.T) {
	q, c := setup(t)
	_ = q.Enqueue("j2")
	a, _ := q.Lease("w1")
	b, _ := q.Lease("w2")
	_ = q.Ack(a)
	c.advance(31 * time.Second)
	for id, want := range map[string]string{a.ID: "acked", b.ID: "expired"} {
		if got, _ := q.LeaseStatus(id); got != want {
			t.Fatalf("%s: %s, want %s", id, got, want)
		}
	}
}
