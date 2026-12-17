---- MODULE Mutex ----
\* The tlc node's sample: two processes share a lock. With Guarded TRUE a process takes the lock only when it
\* is free; with Guarded FALSE it takes it anyway, and MutualExclusion breaks.
EXTENDS Naturals
CONSTANT Guarded
VARIABLES pc, lock

Procs == {1, 2}

Init == pc = [p \in Procs |-> "idle"] /\ lock = 0

Take(p) == pc[p] = "idle" /\ (~Guarded \/ lock = 0) /\ lock' = p /\ pc' = [pc EXCEPT ![p] = "critical"]
Leave(p) == pc[p] = "critical" /\ lock' = 0 /\ pc' = [pc EXCEPT ![p] = "idle"]

Next == \E p \in Procs : Take(p) \/ Leave(p)

MutualExclusion == ~(pc[1] = "critical" /\ pc[2] = "critical")
====
