# Security policy

## Supported versions

Security fixes go into the latest release. testwalk is pre-1.0, so there are no long-term support branches.

## Reporting a vulnerability

Please report it privately, not in a public issue. Use GitHub's private reporting: the repository's
**Security** tab, then **Report a vulnerability**. You will get an answer within a week.

Include what you ran, what happened, and what an attacker gains. A `testwalk.kdl` or driver that reproduces it
helps most.

## What counts

testwalk runs the commands a repository's `testwalk.kdl` names, starts containers, and creates databases and
Keycloak realms for each run. Running a repository's tests runs that repository's code, so a hostile
`testwalk.kdl` is out of scope, just as a hostile `Makefile` is. These are in scope:

- a secret (a database or realm password, a client secret) reaching a command line, a log, a report or the
  result JSON;
- one run reading or dropping another run's database, role or realm;
- teardown that removes something no run created;
- a driver or report file that makes testwalk write outside the run's report directory.
