// The statewalk driver for models/order.kdl. It binds each action to the orders package's exported API, the product's
// public surface here, and never reads its internals. statewalk_io.go beside it speaks to statewalk.
package main

import (
	"errors"
	"strings"

	"example.com/orders/orders"
)

var (
	store *orders.Store
	ids   map[string]int // model instance -> the store's id for it
)

func reset(Request) Reply {
	store, ids = orders.NewStore(), map[string]int{}
	return Ok()
}

func draft(r Request) Reply { // R1
	id, err := store.Draft(r.Actor, r.Role)
	if err == nil {
		ids[r.Instance] = id
	}
	return answer(err)
}

func act(r Request) Reply { // R2-R5
	id, ok := ids[r.Instance]
	if !ok {
		return Refused(string(orders.NotFound))
	}
	return answer(store.Act(id, r.Action, r.Role))
}

func answer(err error) Reply {
	var code orders.Refusal
	if errors.As(err, &code) {
		return Refused(string(code))
	}
	if err != nil {
		return Fault(err)
	}
	return Done()
}

func observe(r Request) Reply {
	id, ok := ids[r.Instance]
	if !ok {
		return State("None")
	}
	st, _ := store.Status(id)
	return State(strings.ToUpper(string(st[:1])) + string(st[1:]))
}

func main() {
	Serve(Driver{
		Name:    "orders-go",
		Actions: map[string]func(Request) Reply{"draft": draft, "submit": act, "approve": act, "reject": act, "revise": act, "cancel": act},
		Observe: observe,
		Reset:   reset,
	})
}
