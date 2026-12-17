# checkout-retry: a double charge that survives the retry fix

A TLA+ spec of a shop's checkout calling its own payments endpoint, and a `testwalk.kdl` that runs TLC over it.
No app runs here: this is the case where the protocol is the thing to check, and TLC checks every way its
requests and responses can interleave.

## The checkout

The checkout calls `POST /charges` with an `Idempotency-Key` header and retries if no response arrives in time. The
endpoint deduplicates by that key:

```ts
async function charge(req) {
  const key = req.header("Idempotency-Key");
  const seen = await db.oneOrNone("SELECT response FROM idempotency_keys WHERE key = $1", [key]);
  if (seen) return seen.response;                       // a retry of a charge already made
  const response = await gateway.charge(req.body);
  await db.none("INSERT INTO idempotency_keys (key, response) VALUES ($1, $2)", [key, response]);
  return response;
}
```

A response can be lost (a dropped connection, a proxy timeout), and the client's timeout can fire while the first
request is still being processed. So a retry can reach the server before, during or after the first attempt.

## What goes wrong

The first version of the client made the key inside its retry loop:

```ts
for (let attempt = 1; attempt <= 2; attempt++) {
  const key = crypto.randomUUID();
  // ...
```

Every retry carried a new key, the endpoint could not tell it was a retry, and a customer whose first request was
slow was charged twice. The team moved the key above the loop, so every retry of one checkout carries the same key.
`as-built.cfg` is the first client; `fixed.cfg` is the client after that change.

Customers are still charged twice after the change, less often. When the retry reaches the server while the first
request is between its `SELECT` and its `INSERT`, both requests find the key unused, and both charge the card.
The endpoint's own tests send one request at a time, so they never see it.

## The spec

`Checkout.tla` has the client (send, time out and retry, receive, give up), the network (a response can be lost)
and the endpoint, with each request's look-up and its charge as separate steps, since other requests can run
between them. `KeyPerAttempt` says which client it is. The property is one line:

```tla
ChargedAtMostOnce == charges <= 1
```

## Run it

You need docker (TLC runs in a container) and testwalk ([install](https://dev.standardbeagle.com/testwalk/start/install/)).

```sh
testwalk
```

The sample ships with the bug, so the run fails. TLC finds the double charge in the first client, which the run
expects (see below), and finds it again with the fixed client:

```
models  tlc Checkout.tla: 1 passed, 0 failed, 0 not checked (found as expected: invariant ChargedAtMostOnce is violated)
FAIL models tlc Checkout.tla (fixed.cfg): invariant ChargedAtMostOnce is violated, shortest trace of 6 states:
  1. Initial: seen={} sent=1 phase=<<"sent", "unsent">> client="waiting" charges=0;
  2. Retry: seen={} sent=2 phase=<<"sent", "sent">> client="waiting" charges=0;
  3. Check: seen={} sent=2 phase=<<"checked", "sent">> client="waiting" charges=0;
  4. Check: seen={} sent=2 phase=<<"checked", "checked">> client="waiting" charges=0;
  5. Charge: seen={1} sent=2 phase=<<"answered", "checked">> client="waiting" charges=1;
  6. Charge: seen={1} sent=2 phase=<<"answered", "answered">> client="waiting" charges=2
models  tlc Checkout.tla: 0 passed, 1 failed, 0 not checked
```

(The trace is one line in the output; it is split here to read.) The client times out and retries before the first
request is looked up. Both look-ups find no key, and both requests charge.

## The fix

The look-up has to claim the key, so the second request finds it taken. In the spec that is one line of the
endpoint's `Check` step, in `Checkout.tla`:

```diff
     /\ phase' = [phase EXCEPT ![t] = IF KeyOf(t) \in seen THEN "replayed" ELSE "checked"]
-    /\ UNCHANGED seen
+    /\ seen' = seen \cup {KeyOf(t)}
```

In the endpoint it is an insert that fails on a key already there, before the charge:

```ts
const claimed = await db.oneOrNone(
  "INSERT INTO idempotency_keys (key) VALUES ($1) ON CONFLICT DO NOTHING RETURNING key", [key]);
if (!claimed) return replayOrInProgress(key);           // the stored response, or 409 while the first is running
```

Run `testwalk` again and TLC finds no double charge in 37 distinct states:

```
models  tlc Checkout.tla: 1 passed, 0 failed, 0 not checked (found as expected: invariant ChargedAtMostOnce is violated)
models  tlc Checkout.tla: 1 passed, 0 failed, 0 not checked (37 distinct states, no error)
```

## Why the first client stays in the run

`as-built.cfg` runs with `--expect-violation`, so its test passes while TLC finds the double charge and fails once
TLC no longer does. The first client really does double charge whatever the endpoint does, since its retries
carry different keys, so this test fails only if the spec stops being able to find that bug: an edit that weakens
the property or leaves out a step would show up here first.
