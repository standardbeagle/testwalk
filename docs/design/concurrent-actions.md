# Design: actions started at once

Status: design. Nothing here is built. A statewalk scenario runs one step at a time; to force one order of two steps
today, use [pause points](../races.md).

## The problem

A model says what each action does from each state. A scenario sends one action, waits for its reply, observes, and
compares. So it never sees what a person's double click, two tabs or a retry does: two requests in the product at the
same moment. Pause points cover this when somebody has named the steps that can race and put a point between them.
Starting actions at once needs neither. It finds less per run, because the machine picks the order, but it works on a
product whose code nobody has touched, through its API or its pages.

With several actions in flight, two things the runner relies on no longer hold:

- there is no single next world to compare with, because the product may take the actions in any order;
- a reply can be lost, and then nobody knows whether the action took effect.

## A group

A group is a step that holds two or three actions, each with its instance, actor, role and arguments, as `Do` has now:

```
When Together
  | approve | o1 | manager |
  | cancel  | o1 | owner   |
```

The runner sends the group, waits until every action has a reply or is given up, observes every instance once, and
judges replies and observation together. It never observes while it still waits for an action of the group: that would be
a read racing the writes. The one exception is an action that was given up and may still land, below.

Three is the limit. The orders to try grow as n!, and a race between more than three actions nearly always shows with
two or three.

An `environment` action (time passing, a process ending) is not allowed in a group at first. Its effect often has no
reply of its own, so there is nothing to say when it was over.

## Which orders are allowed

**A group passes when at least one order of its actions, run one at a time through the model, gives exactly what was
seen: every action's reply, and the observed world after them all.** This is linearizability, with the model as the
sequential specification.

For an order, the runner starts from the world before the group and takes the actions one by one:

| The product replied | The model, at that place in the order, must |
|---|---|
| `done` | allow the action; its effects and the reported fields go into the next world |
| `refused` | forbid the action, with the same code when both name one; the world stays as it is |
| nothing (`unknown`, below) | either |

An order whose replies all agree gives a final world. The order is allowed when that world equals the observed one,
data included.

So for `approve` and `cancel` on a pending order, where each is forbidden after the other:

| Replies | Observed | Verdict |
|---|---|---|
| approve `done`, cancel `refused` | Approved | pass: approve came first |
| approve `refused`, cancel `done` | Cancelled | pass: cancel came first |
| both `done` | Approved | fail: in either order the model forbids the second |
| both `refused` | Pending | fail: whichever came first was allowed |
| approve `done`, cancel `refused` | Cancelled | fail: the reply and the world tell different stories |

Four rules follow:

- **Every action counts once.** An order that leaves out an answered action, or takes it twice, is not an order.
- **Every order of the group is a candidate.** The driver starts all actions before it waits for any, so none is known
  to have ended before another began. If the machine did run them one after another, the check accepts an order that
  could not have happened. It can then miss a fault, and never reports one that is not there.
- **The model must allow the group's actions separately, not together.** An action that is forbidden in every order may
  be in a group: it must be refused.
- **Invariants are checked on the observed world**, as after any step. The worlds between the actions were never seen,
  so nothing is claimed about them.

If several orders are allowed they end in the same observed world, so the scenario goes on from that world. Where two
orders agree on everything observed but differ in something the model tracks and the product does not show, the runner
keeps both worlds, and a later step passes when it agrees with one of them. A step that agrees with none fails, and the
report names the group as the place where the worlds parted.

## How a lost reply is judged

An action has a lost reply when its request may have reached the product and no answer came back: a connection that
broke, a deadline that passed, a page that closed. The driver answers `unknown` for it. That is a new reply, not a
`fault`: a fault says the driver could not do its work, and ends the scenario as an error.

`unknown` gives the action three possible fates, and the runner tries each at every place in the order:

1. it took effect: the model must allow it there, and its effects are applied;
2. the product refused it: the model must forbid it there, and the world is unchanged;
3. it never reached the product: the world is unchanged, whatever the model says.

The second and third leave the same world, so the runner tries two branches: **applied**, or **not applied**. The
observation decides between them. An order with a lost reply is allowed when one of its branches ends in the observed
world. Values that the lost reply would have reported (a new id, a price) are taken from the observation, and are listed
as not checked.

What a lost reply never does:

- **It does not excuse the others.** Every answered action must still agree with the order.
- **It does not excuse the world.** An action applied by half ends in a world that neither branch gives, and fails. So does
  one applied twice, when twice differs from once: a second payment shows, a second approval of the same order does not.
- **It does not count as covered.** The action's transition is listed as not checked, since no reply was seen.

### A request that lands late

A request with a lost reply can still be on its way when the runner observes. If it lands after that, the world changes
under a later step, and that step is blamed for it.

The driver therefore says with `unknown` whether the request is **over**: it knows the product will do nothing more
with it (the server's log or a request id says it ended, the process that carried it is gone).

- Over: one observation decides, as above.
- Not over: the action stays open. The runner keeps both possibilities, and after each later step accepts a world with the
  action applied by then, or without it. An open action can be applied once. It closes only when no order without it
  explains what was seen: a world that fits both, because another action set the same value, proves nothing.

An action still open when the scenario ends has no verdict of its own. The scenario passes if everything seen agrees,
and the result says that the action's end was not seen. `reset` must not start the next scenario while such a request
can still reach it: a driver that cannot make sure of that must give each scenario its own data.

### A retry

A client that sends the same action again after a lost reply is the common case, and has its own fault: applied twice.
It is modelled as a group of two actions that carry the same idempotency key as an argument. The model
says what the second one does (`done` with no effect, or refused), and the rules above need nothing new.

## Failing, and failing again

A failure lists the replies, the observed world, and for each order the first thing that disagrees:

```
together approve o1, cancel o1 from Pending: no order gives what was seen
  replies: approve done, cancel done; observed: o1 Approved
  approve, cancel: cancel is forbidden in Approved, and was done
  cancel, approve: approve is forbidden in Cancelled, and was done
```

A group's outcome depends on timing, so a second run may pass. That does not make the first a flake: no order explains
what was seen, and the product did it. The runner therefore never lets a later pass clear a group's failure. It replays
the group a fixed number of times and says how often it failed. testwalk's retry must treat such a failure the same way:
rerun to measure, not to clear.

A pass says that the orders which happened were right. The report gives the number of times each group ran, and which
orders were told apart, never "every order". Where a group fails or matters, the next step is a race model with pause
points, which forces each order.

## What changes, and where

Almost all of it is in statewalk, which owns scenarios, the protocol and the verdict:

- **The model** has nothing new. Its actions already say everything an order needs.
- **`gen`** gets a fourth file, `together.feature`: for each reachable world, each pair of allowed actions of which at
  least one changes whether the other is allowed, or what it does. Two actions that do not affect each other are left
  out.
- **The protocol** gets one request, `together`, with the list of actions, and one reply, with the list of their replies
  in the same order. One request still has one reply, so a driver's loop does not change. A driver lists `together` in
  the capabilities of its `hello`; for one that does not, these scenarios are not checked. `unknown`, with `over`, is
  allowed only in this reply at first.
- **The kits** (`Statewalk.DriverKit`, and testwalk's for Python, Node and Go) start each action's handler, wait for all
  of them, and answer. The handlers are those of `perform`. A handler that keeps state between calls must be safe to run
  twice at once, which the kit's comment has to say.

In testwalk, `statewalk "run"` nodes need no new syntax. The retry rule above and the kits are the only work.

## Not decided here

- Whether a group of actions through a browser can overlap at all: one page takes one click at a time, so it needs a
  page per actor.
- How many times to run each group. It should come from measured detection on a product with a known race, such as
  `samples/cancel-race` without its fix, not from a guess.
