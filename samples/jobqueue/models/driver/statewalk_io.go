// statewalk's side of a Go driver: the JSON lines on stdin and stdout. Nothing here knows the product.
//
// `testwalk init models` wrote it beside the driver's main.go; it is yours to change. A driver is one function per
// action, Reset and Observe. Each takes the request and answers one of the replies below. A panic is answered as a
// fault, which is never a verdict on the product. Logs go to stderr: stdout is the protocol.

package main

import (
	"bufio"
	"encoding/json"
	"fmt"
	"os"
	"regexp"
	"runtime/debug"
	"strconv"
	"sync"
	"time"
)

// Request is one line from statewalk. Expect is what the model predicts will change.
type Request struct {
	ID       int               `json:"id"`
	Op       string            `json:"op"`
	Protocol int               `json:"protocol"`
	Model    string            `json:"model"`
	Adapter  string            `json:"adapter"`
	Fixture  string            `json:"fixture"`
	Machine  string            `json:"machine"`
	Action   string            `json:"action"`
	Instance string            `json:"instance"`
	Actor    string            `json:"actor"`
	Role     string            `json:"role"`
	Args     map[string]string `json:"args"`
	Expect   []struct {
		Machine, Instance, From, To string
	} `json:"expect"`
	ClockBy string `json:"clockBy"`
	ClockTo string `json:"clockTo"`
}

// Reply answers one request. The functions below make the usual ones.
type Reply struct {
	ID           int              `json:"id"`
	Result       string           `json:"result"`
	Code         string           `json:"code,omitempty"`
	Uncoded      bool             `json:"uncoded,omitempty"` // a refusal whose code the driver cannot see
	Message      string           `json:"message,omitempty"`
	State        string           `json:"state,omitempty"`
	Fields       map[string]any   `json:"fields,omitempty"` // observed data, or the values the model declares with `report`
	Artifacts    []map[string]any `json:"artifacts,omitempty"`
	Driver       string           `json:"driver,omitempty"`
	Adapters     []string         `json:"adapters,omitempty"`
	Capabilities []string         `json:"capabilities,omitempty"`
}

// Ok says reset has brought the fixture back.
func Ok() Reply { return Reply{Result: "ok"} }

// State is what Observe answers: the state the instance is in.
func State(name string) Reply { return Reply{Result: "ok", State: name} }

// Done says the product performed the action.
func Done() Reply { return Reply{Result: "done"} }

// Refused says the product refused the action, with its own code.
func Refused(code string) Reply { return Reply{Result: "refused", Code: code} }

// Unsupported says there is no way to try this here: reported as not checked, never as passed.
func Unsupported(message string) Reply { return Reply{Result: "unsupported", Message: message} }

// Fault says the driver or its surroundings broke.
func Fault(err error) Reply { return Reply{Result: "fault", Message: err.Error()} }

// WaitUntil reads until holds(value) and returns that value. After limit it returns an error with the last value seen.
func WaitUntil[T any](what string, limit time.Duration, read func() T, holds func(T) bool) (T, error) {
	end := time.Now().Add(limit)
	for {
		value := read()
		if holds(value) {
			return value, nil
		}
		left := time.Until(end)
		if left <= 0 {
			return value, fmt.Errorf("waited %v for %s; last seen: %+v", limit, what, value)
		}
		if left > 20*time.Millisecond {
			left = 20 * time.Millisecond
		}
		time.Sleep(left)
	}
}

// Clock is a test clock: give the product clock.Now for its time.Now, Set it in Reset, and serve with
// Advance: clock.Advance.
//
// A product that acts on the time by itself needs an Advance of your own, which calls this one and then waits until the
// product has acted. So does a model with `clock to="..."`: Set the clock to the instant it names.
type Clock struct {
	mu  sync.Mutex
	now time.Time
}

func (c *Clock) Now() time.Time {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.now
}

func (c *Clock) Set(now time.Time) {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.now = now
}

func (c *Clock) Advance(r Request) Reply {
	if r.ClockBy == "" {
		to := r.ClockTo
		if to == "" {
			to = "no stated time"
		}
		return Unsupported("no advance is bound for clock to " + to)
	}
	by, err := Duration(r.ClockBy)
	if err != nil {
		return Fault(err)
	}
	c.Set(c.Now().Add(by))
	return Done()
}

var isoDuration = regexp.MustCompile(`^P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?)?$`)

// Duration reads the ISO 8601 duration a model's clock moves by, such as P7D or PT31S. Months and years have no fixed length.
func Duration(text string) (time.Duration, error) {
	var sum time.Duration
	stated := false
	parts := isoDuration.FindStringSubmatch(text)
	for i, unit := range []time.Duration{7 * 24 * time.Hour, 24 * time.Hour, time.Hour, time.Minute, time.Second} {
		if parts == nil || parts[i+1] == "" {
			continue
		}
		n, err := strconv.ParseFloat(parts[i+1], 64)
		if err != nil {
			return 0, err
		}
		sum += time.Duration(n * float64(unit))
		stated = true
	}
	if !stated {
		return 0, fmt.Errorf("not a duration in weeks, days, hours, minutes and seconds: %s", text)
	}
	return sum, nil
}

// Driver is what a project writes. Actions maps the model's action names to their functions. Advance is optional: with
// it the driver says it can move the product's clock. Adapters is ["api"] when left out.
type Driver struct {
	Name     string
	Actions  map[string]func(Request) Reply
	Observe  func(Request) Reply
	Reset    func(Request) Reply
	Advance  func(Request) Reply
	Adapters []string
}

// Serve answers statewalk until it says bye. When it returns, stop what the driver started.
func Serve(d Driver) {
	in := bufio.NewReader(os.Stdin)
	out := json.NewEncoder(os.Stdout)
	for {
		line, ended := in.ReadBytes('\n')
		if text := string(line); len(line) > 0 && text != "\n" && text != "\r\n" {
			var r Request
			var reply Reply
			if err := json.Unmarshal(line, &r); err != nil {
				reply = Fault(fmt.Errorf("not a request: %w", err))
			} else {
				reply = d.answer(r)
			}
			reply.ID = r.ID
			if err := out.Encode(reply); err != nil {
				_ = out.Encode(Reply{ID: r.ID, Result: "fault", Message: err.Error()})
			}
			if r.Op == "bye" {
				return
			}
		}
		if ended != nil {
			return
		}
	}
}

func (d Driver) answer(r Request) (reply Reply) {
	defer func() {
		if broke := recover(); broke != nil {
			fmt.Fprintf(os.Stderr, "driver: %s failed: %v\n%s", r.Op, broke, debug.Stack())
			reply = Fault(fmt.Errorf("panic: %v", broke))
		} else if reply.Result == "" {
			reply = Fault(fmt.Errorf("the binding answered %+v, which is not a reply", reply))
		}
	}()
	switch r.Op {
	case "hello":
		if r.Protocol != 1 {
			return Fault(fmt.Errorf("this driver speaks protocol 1, not %d", r.Protocol))
		}
		hello := Reply{Result: "ok", Driver: d.Name, Adapters: d.Adapters}
		if hello.Adapters == nil {
			hello.Adapters = []string{"api"}
		}
		if d.Advance != nil {
			hello.Capabilities = []string{"clock"}
		}
		return hello
	case "reset":
		return d.Reset(r)
	case "perform":
		if act, ok := d.Actions[r.Action]; ok {
			return act(r)
		}
		return Unsupported(fmt.Sprintf("%s.%s is not bound yet: bind it to the product's public surface", r.Machine, r.Action))
	case "advance":
		if d.Advance != nil {
			return d.Advance(r)
		}
		return Unsupported("this driver cannot move the product's clock")
	case "observe":
		return d.Observe(r)
	case "bye":
		return Ok()
	}
	return Fault(fmt.Errorf("unknown op %s", r.Op))
}
