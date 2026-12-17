---- MODULE Checkout ----
\* A shop's checkout charges a card through its own payments endpoint, and retries when that call times out.
\* The endpoint deduplicates by idempotency key: it looks the key up, charges the card if the key is new, and
\* records the key with the result. A response can be lost, and a timeout can fire while the first request is
\* still being processed, so a retry may reach the server before, during or after the first attempt.
\*
\* KeyPerAttempt TRUE is the client as first written: it makes a new key inside the retry loop (as-built.cfg).
\* KeyPerAttempt FALSE is the client after its fix: one key for the whole checkout (fixed.cfg).
EXTENDS Naturals

CONSTANTS KeyPerAttempt, MaxTries

Tries == 1..MaxTries

VARIABLES
    client,   \* "waiting" for a response, "paid" (a response arrived) or "gave_up" (every try timed out)
    sent,     \* how many tries the client has sent
    phase,    \* each try at the server: "unsent", "sent", "checked", "replayed", "answered", "lost", "received"
    seen,     \* the keys the server has recorded
    charges   \* how many times the card was charged

vars == <<client, sent, phase, seen, charges>>

KeyOf(t) == IF KeyPerAttempt THEN t ELSE 1

Init ==
    /\ client = "waiting"
    /\ sent = 1
    /\ phase = [t \in Tries |-> IF t = 1 THEN "sent" ELSE "unsent"]
    /\ seen = {}
    /\ charges = 0

\* The client's call timed out (or seems to have): it sends the next try.
Retry ==
    /\ client = "waiting"
    /\ sent < MaxTries
    /\ sent' = sent + 1
    /\ phase' = [phase EXCEPT ![sent + 1] = "sent"]
    /\ UNCHANGED <<client, seen, charges>>

\* The server looks the key up. A key it has recorded gets the recorded result back, with no charge.
Check(t) ==
    /\ phase[t] = "sent"
    /\ phase' = [phase EXCEPT ![t] = IF KeyOf(t) \in seen THEN "replayed" ELSE "checked"]
    /\ UNCHANGED seen
    /\ UNCHANGED <<client, sent, charges>>

\* The server charges the card and records the key with the result.
Charge(t) ==
    /\ phase[t] = "checked"
    /\ charges' = charges + 1
    /\ seen' = seen \cup {KeyOf(t)}
    /\ phase' = [phase EXCEPT ![t] = "answered"]
    /\ UNCHANGED <<client, sent>>

Replay(t) ==
    /\ phase[t] = "replayed"
    /\ phase' = [phase EXCEPT ![t] = "answered"]
    /\ UNCHANGED <<client, sent, seen, charges>>

\* The response never reaches the client (a dropped connection, a proxy timeout).
Lose(t) ==
    /\ phase[t] = "answered"
    /\ phase' = [phase EXCEPT ![t] = "lost"]
    /\ UNCHANGED <<client, sent, seen, charges>>

Receive(t) ==
    /\ phase[t] = "answered"
    /\ client = "waiting"
    /\ client' = "paid"
    /\ phase' = [phase EXCEPT ![t] = "received"]
    /\ UNCHANGED <<sent, seen, charges>>

GiveUp ==
    /\ client = "waiting"
    /\ sent = MaxTries
    /\ \A t \in Tries : phase[t] \in {"lost", "received"}
    /\ client' = "gave_up"
    /\ UNCHANGED <<sent, phase, seen, charges>>

\* Nothing is left in flight: the run is over, not stuck.
Finished ==
    /\ client # "waiting"
    /\ \A t \in Tries : phase[t] \in {"unsent", "answered", "lost", "received"}
    /\ UNCHANGED vars

Next ==
    \/ Retry
    \/ \E t \in Tries : Check(t) \/ Charge(t) \/ Replay(t) \/ Lose(t) \/ Receive(t)
    \/ GiveUp
    \/ Finished

\* The customer pays once, however the requests and responses interleave.
ChargedAtMostOnce == charges <= 1
====
