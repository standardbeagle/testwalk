// Package orders is the starter kit's product: purchase orders a customer drafts and a manager decides. Its rules
// live here, written apart from models/order.kdl, so the model can catch the code disagreeing with the spec.
package orders

import "fmt"

// Refusal is the code a refused action answers with: the contract's refusal codes.
type Refusal string

const (
	Forbidden         Refusal = "forbidden"          // the role may not take the action
	InvalidTransition Refusal = "invalid_transition" // the order's state does not allow it
	NotFound          Refusal = "not_found"
)

func (r Refusal) Error() string { return string(r) }

// Status is an order's state as a caller sees it.
type Status string

const (
	Draft     Status = "draft"
	Submitted Status = "submitted"
	Approved  Status = "approved"
	Rejected  Status = "rejected"
	Cancelled Status = "cancelled"
)

type order struct {
	status Status
	owner  string
}

// Store keeps orders in memory. A real product puts them behind a route; the rules are the same.
type Store struct {
	orders map[int]*order
	next   int
}

func NewStore() *Store { return &Store{orders: map[int]*order{}} }

// Draft creates an order for a customer (R1).
func (s *Store) Draft(actor, role string) (int, error) {
	if role != "customer" {
		return 0, Forbidden
	}
	s.next++
	s.orders[s.next] = &order{status: Draft, owner: actor}
	return s.next, nil
}

// moves is the lifecycle: for each verb, the role that may take it and the states it leaves from (R2-R5).
var moves = map[string]struct {
	role string
	from map[Status]Status
}{
	"submit":  {"customer", map[Status]Status{Draft: Submitted}},
	"approve": {"manager", map[Status]Status{Submitted: Approved}},
	"reject":  {"manager", map[Status]Status{Submitted: Rejected}},
	"revise":  {"customer", map[Status]Status{Rejected: Draft}},
	"cancel":  {"customer", map[Status]Status{Draft: Cancelled, Rejected: Cancelled}},
}

// Act takes verb on order id as role, or answers the refusal.
func (s *Store) Act(id int, verb, role string) error {
	o, ok := s.orders[id]
	if !ok {
		return NotFound
	}
	m, ok := moves[verb]
	if !ok {
		return fmt.Errorf("no action %q", verb)
	}
	if role != m.role {
		return Forbidden
	}
	to, ok := m.from[o.status]
	if !ok {
		return InvalidTransition
	}
	o.status = to
	return nil
}

// Status reads an order's state.
func (s *Store) Status(id int) (Status, bool) {
	o, ok := s.orders[id]
	if !ok {
		return "", false
	}
	return o.status, true
}
