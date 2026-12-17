// The statewalk driver for models/order.kdl: JSON lines on stdin and stdout. It binds each action to the orders
// package's exported API, the product's public surface here, and never reads its internals.
package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"os"
	"strings"

	"example.com/orders/orders"
)

type request struct {
	ID       int    `json:"id"`
	Op       string `json:"op"`
	Action   string `json:"action"`
	Instance string `json:"instance"`
	Actor    string `json:"actor"`
	Role     string `json:"role"`
}

type reply map[string]any

var (
	store = orders.NewStore()
	ids   = map[string]int{} // model instance -> the store's id for it
)

func perform(r request) reply {
	if r.Action == "draft" { // R1
		id, err := store.Draft(r.Actor, r.Role)
		if err != nil {
			return refused(err)
		}
		ids[r.Instance] = id
		return reply{"result": "done"}
	}
	id, ok := ids[r.Instance]
	if !ok {
		return reply{"result": "refused", "code": string(orders.NotFound)}
	}
	if err := store.Act(id, r.Action, r.Role); err != nil { // R2-R5
		return refused(err)
	}
	return reply{"result": "done"}
}

func refused(err error) reply {
	var code orders.Refusal
	if errors.As(err, &code) {
		return reply{"result": "refused", "code": string(code)}
	}
	return reply{"result": "fault", "message": err.Error()}
}

func observe(r request) reply {
	id, ok := ids[r.Instance]
	if !ok {
		return reply{"result": "ok", "state": "None", "fields": map[string]any{}}
	}
	st, _ := store.Status(id)
	return reply{"result": "ok", "state": strings.ToUpper(string(st[:1])) + string(st[1:]), "fields": map[string]any{}}
}

func main() {
	in := bufio.NewScanner(os.Stdin)
	out := json.NewEncoder(os.Stdout)
	for in.Scan() {
		var r request
		if json.Unmarshal(in.Bytes(), &r) != nil {
			continue
		}
		var rep reply
		switch r.Op {
		case "hello":
			rep = reply{"result": "ok", "driver": "orders-go", "adapters": []string{"api"}}
		case "reset":
			store, ids = orders.NewStore(), map[string]int{}
			rep = reply{"result": "ok"}
		case "perform":
			rep = perform(r)
		case "observe":
			rep = observe(r)
		case "bye":
			rep = reply{"result": "ok"}
		default:
			rep = reply{"result": "unsupported", "message": r.Op}
		}
		rep["id"] = r.ID
		_ = out.Encode(rep)
		if r.Op == "bye" {
			return
		}
	}
}
