//go:build statewalk

package seams

import (
	"testing"
	"time"
)

// step runs f in a goroutine and returns the channel its end closes.
func step(f func()) <-chan struct{} {
	done := make(chan struct{})
	go func() {
		defer close(done)
		f()
	}()
	return done
}

func TestAnArmedPointParksAndAnUnarmedOneDoesNot(t *testing.T) {
	defer Reset()
	Arm("test.first", 1)
	done := step(func() {
		At("test.other")
		At("test.first")
		At("test.first")
	})

	parked := Settle(done, 10*time.Second)
	if parked.Parked == nil || parked.Parked.Point != "test.first" {
		t.Fatalf("want a park at test.first, got %+v", parked)
	}
	if waiting := Settle(done, 50*time.Millisecond); !waiting.Blocked {
		t.Fatalf("a parked step went on by itself: %+v", waiting)
	}
	parked.Parked.Release()
	parked.Parked.Release()
	if ended := Settle(done, 10*time.Second); !ended.Ended {
		t.Fatalf("want the end, since one arrival was armed; got %+v", ended)
	}
}

func TestResetForgetsAnArrivalNobodySettled(t *testing.T) {
	defer Reset()
	Arm("test.unseen", 1)
	old := step(func() { At("test.unseen") })
	for deadline := time.Now().Add(10 * time.Second); ; time.Sleep(time.Millisecond) {
		mu.Lock()
		parked := len(pending)
		mu.Unlock()
		if parked == 1 {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("the step never parked")
		}
	}

	Reset()
	<-old
	if ended := Settle(step(func() {}), 10*time.Second); !ended.Ended {
		t.Fatalf("the last scenario's arrival came back: %+v", ended)
	}
}

func TestResetReleasesWhatIsParkedAndDisarms(t *testing.T) {
	defer Reset()
	Arm("test.reset", -1)
	old := step(func() { At("test.reset") })
	parked := Settle(old, 10*time.Second)
	if parked.Parked == nil {
		t.Fatalf("want a park, got %+v", parked)
	}

	Reset()
	if ended := Settle(old, 10*time.Second); !ended.Ended {
		t.Fatalf("Reset left the step parked: %+v", ended)
	}
	parked.Parked.Release()
	if ended := Settle(step(func() { At("test.reset") }), 10*time.Second); !ended.Ended {
		t.Fatalf("Reset left the point armed: %+v", ended)
	}
}
