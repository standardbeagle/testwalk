# customer-panel: a slow answer shows the wrong customer

A React hook from a support inbox's side panel, its Vitest unit tests, and the testwalk setup that finds the
order of responses that breaks it. The hook is TypeScript; the adapter is a Vitest file that uses statewalk's
[React-hooks driver kit](https://github.com/standardbeagle/statewalk/tree/main/drivers/react-hooks).

## The app

A support agent works through an inbox. The side panel shows the customer whose conversation is open: their plan,
their open tickets, their notes. The panel's header takes the customer's name from the inbox; everything under
it comes from `useCustomer(id)`, which fetches `/api/customers/:id`. When the agent opens the next conversation,
the hook fetches the next customer and keeps the last one on screen while it loads.

## What goes wrong

The agent opens Alice's conversation, then Bob's, before Alice's request has answered. Bob's request answers
first and the panel shows Bob. Then Alice's answer arrives and the panel switches to Alice's plan and tickets,
under Bob's name in the header. The agent replies to Bob about Alice's account. Closing the panel while a request
is out has a smaller form of the same bug: the answer updates a component that is gone.

The hook was written to handle this. It makes an `AbortController` for each customer and aborts it when the
customer changes or the panel closes:

```ts
const controller = new AbortController();
// ...
fetch(`/api/customers/${encodeURIComponent(id)}`)
  .then(...)
return () => controller.abort();
```

The fetch is never given the controller's signal, so the abort cancels nothing.

The four unit tests in `src/use-customer.test.ts` pass. Their fetch mock answers each request as soon as it is
made, so requests always answer in the order they were sent.

## The model

`models/use-customer.kdl` has two machines. `Hook` is the panel: open (`mount`) on the first customer, then
another customer selected (`rerender`), then closed (`unmount`). `Request` is each fetch, which the API answers
(`resolve`) or fails (`reject`) whenever the scenario says. Selecting another customer makes the first request
`Superseded`; closing the panel makes every open request `Orphaned`. An answer to either changes nothing.

`shown` is the request whose customer the panel shows. Two of the kit's lifetime fields are declared at 0:
`lateUpdates` (state updates after the panel closed) and `stale` (the panel shows an older answer than one
received since).

`statewalk check` explores the model's 49 reachable states. `statewalk gen` writes one scenario for each of its 14
transitions and 39 pairs of transitions, each reached by the shortest route, and the run uses those 53; the kit
leaves a hook model's refusal scenarios out unless asked.

## The adapter

`models/use-customer.model.test.ts` tells the kit how to call the hook and how to read it:

```ts
setup: (kit) => kit.installFetch({ respond: customerFor }), // every fetch is request rN, held until answered
hook: ({ id }) => useCustomer(id),
props: (_args, prev) => ({ id: prev ? 'bob' : 'alice' }), // open on alice, then select bob
observe: ({ phase, result }) => {
  const request = (result?.customer as { request?: number } | undefined)?.request;
  return { state: phase, shown: request ?? null, fields: { shown: request ? `r${request}` : 'none', /* ... */ } };
},
```

The kit renders the hook with `@testing-library/react`, holds each fetch until the scenario answers it, and
counts state updates after unmount through a mocked `react` module. statewalk starts the Vitest file as its
driver through the kit's CLI (see `testwalk.kdl`).

## Run it

You need Node 20 or later, testwalk and statewalk ([install](https://dev.standardbeagle.com/testwalk/start/install/)).

```sh
testwalk
```

`testwalk.kdl` runs `npm install` first. The sample ships with the bug, so the run fails:

```
unit  4 tests  0.31 s  13/s  wall 4.49 s  ok
models  statewalk check models/use-customer.kdl: 1 passed, 0 failed, 0 not checked
FAIL models run models/use-customer.kdl > resolve r2: Pending -> Resolved, then resolve r1: Superseded -> Ignored
  (0.06 s): data-mismatch: h1.shown expected 'r2', observed 'r1', h1.stale expected 0, observed 1;
  path: mount on h1 as agent → rerender on h1 as agent → resolve on r2 as api → resolve on r1 as api
models  statewalk run models/use-customer.kdl: 22 passed, 31 failed, 0 not checked
```

The path is the story above: open on Alice (r1), select Bob (r2), Bob's answer arrives, then Alice's. The panel
shows r1, Alice, and the kit's `stale` check counts it. The 31 failures are three forms of the one missing abort:
Alice's answer shown after Bob's, Alice's answer or error shown while Bob is still loading, and state updates
after the panel closed (`h1.lateUpdates expected 0, observed 1`).

## The fix

Give the fetch the signal. One line in `src/use-customer.ts`:

```diff
-    fetch(`/api/customers/${encodeURIComponent(id)}`)
+    fetch(`/api/customers/${encodeURIComponent(id)}`, { signal: controller.signal })
```

An aborted fetch rejects with an `AbortError`, which the hook already ignores. Run `testwalk` again:

```
models  statewalk run models/use-customer.kdl: 53 passed, 0 failed, 0 not checked
```
