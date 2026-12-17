---- MODULE JobClaim ----
\* A concurrent protocol, hand-written: two workers claim jobs from a shared queue. A worker reads a job's owner,
\* then writes its own name. Atomic = TRUE models a compare-and-set claim; FALSE the as-built read-then-write,
\* where both workers can read "nobody" before either writes, and both run the job.
EXTENDS Naturals
CONSTANT Atomic
VARIABLES owner, pc, runs

Workers == {"w1", "w2"}

Init == owner = "nobody" /\ pc = [w \in Workers |-> "read"] /\ runs = [w \in Workers |-> 0]

Read(w) ==
    /\ pc[w] = "read"
    /\ owner = "nobody"
    /\ IF Atomic THEN (owner' = w /\ pc' = [pc EXCEPT ![w] = "run"])
                  ELSE (owner' = owner /\ pc' = [pc EXCEPT ![w] = "write"])
    /\ UNCHANGED runs
Write(w) ==
    /\ pc[w] = "write"
    /\ owner' = w
    /\ pc' = [pc EXCEPT ![w] = "run"]
    /\ UNCHANGED runs
Run(w) ==
    /\ pc[w] = "run"
    /\ runs' = [runs EXCEPT ![w] = 1]
    /\ pc' = [pc EXCEPT ![w] = "done"]
    /\ UNCHANGED owner
\* Every worker finished or never got the job: the system rests here.
Done == (\A w \in Workers : pc[w] \in {"done", "read"}) /\ UNCHANGED <<owner, pc, runs>>

Next == (\E w \in Workers : Read(w) \/ Write(w) \/ Run(w)) \/ Done

\* The job runs once, whoever claims it.
RunsOnce == runs["w1"] + runs["w2"] <= 1
====
