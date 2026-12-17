package orders

import (
	"errors"
	"testing"
)

func TestADraftIsSubmittedThenApproved(t *testing.T) {
	s := NewStore()
	id, _ := s.Draft("cara", "customer")
	if err := s.Act(id, "submit", "customer"); err != nil {
		t.Fatal(err)
	}
	if err := s.Act(id, "approve", "manager"); err != nil {
		t.Fatal(err)
	}
	if st, _ := s.Status(id); st != Approved {
		t.Fatalf("status %s", st)
	}
}

func TestACustomerCannotApprove(t *testing.T) {
	s := NewStore()
	id, _ := s.Draft("cara", "customer")
	_ = s.Act(id, "submit", "customer")
	if err := s.Act(id, "approve", "customer"); !errors.Is(err, Forbidden) {
		t.Fatalf("got %v", err)
	}
}

func TestASubmittedOrderCannotBeCancelled(t *testing.T) {
	s := NewStore()
	id, _ := s.Draft("cara", "customer")
	_ = s.Act(id, "submit", "customer")
	if err := s.Act(id, "cancel", "customer"); !errors.Is(err, InvalidTransition) {
		t.Fatalf("got %v", err)
	}
}
