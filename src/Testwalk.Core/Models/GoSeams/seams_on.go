//go:build statewalk

package seams

import (
	"sync"
	"time"
)

// Enabled is true only in a build with the statewalk tag.
const Enabled = true

// Parked is one arrival at an armed point, held until Release or Reset.
type Parked struct {
	Point string
	gate  chan struct{}
}

var (
	mu      sync.Mutex
	armed   = map[string]int{}       // point -> arrivals still to park; negative: every arrival
	held    = map[*Parked]struct{}{} // parked and not released
	pending []*Parked                // parked and not yet returned by Settle, oldest first
	arrival = make(chan struct{}, 1) // something was added to pending
)

// At parks the calling goroutine when point is armed, until the driver releases it.
func At(point string) {
	mu.Lock()
	n := armed[point]
	if n == 0 {
		mu.Unlock()
		return
	}
	if n > 0 {
		armed[point] = n - 1
	}
	p := &Parked{Point: point, gate: make(chan struct{})}
	held[p] = struct{}{}
	pending = append(pending, p)
	mu.Unlock()
	select {
	case arrival <- struct{}{}:
	default:
	}
	<-p.gate
}

// Arm parks the next n arrivals at point; a negative n parks every arrival, and 0 none.
func Arm(point string, n int) {
	mu.Lock()
	defer mu.Unlock()
	armed[point] = n
}

// Release lets the parked goroutine go on. Releasing it again does nothing.
func (p *Parked) Release() {
	mu.Lock()
	defer mu.Unlock()
	if _, ok := held[p]; ok {
		delete(held, p)
		close(p.gate)
	}
}

// Reset disarms every point and releases everything parked: what a driver's reset calls between two scenarios. The
// released steps run on; wait for the end of each before the next Arm, or one of them parks at the new scenario's point.
func Reset() {
	mu.Lock()
	defer mu.Unlock()
	clear(armed)
	pending = nil
	for p := range held {
		delete(held, p)
		close(p.gate)
	}
}

// Outcome is how a step settled. Exactly one of the three holds: it parked at an armed point, it ended, or neither
// happened within the window, so it waits for something (a lock that a parked step holds, for example).
type Outcome struct {
	Parked  *Parked
	Ended   bool
	Blocked bool
}

// Settle waits until the step whose end closes done parks or ends, or until window is over. An arrival belongs to the
// step that was started or released last, so a driver lets only one step go at a time and settles it before the next.
//
// A step that settled as Blocked goes on by itself once the one it waits for lets go, so from then on two steps run and
// Settle can return the other one's park, even when done is closed. Arm a different point for each of the two and tell
// them apart by Parked.Point.
func Settle(done <-chan struct{}, window time.Duration) Outcome {
	timer := time.NewTimer(window)
	defer timer.Stop()
	for {
		if p := next(); p != nil {
			return Outcome{Parked: p}
		}
		var over Outcome
		select {
		case <-arrival:
			continue
		case <-done:
			over = Outcome{Ended: true}
		case <-timer.C:
			over = Outcome{Blocked: true}
		}
		if p := next(); p != nil {
			return Outcome{Parked: p}
		}
		return over
	}
}

func next() *Parked {
	mu.Lock()
	defer mu.Unlock()
	if len(pending) == 0 {
		return nil
	}
	p := pending[0]
	pending = pending[1:]
	return p
}
