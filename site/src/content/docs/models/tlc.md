---
title: TLC on TLA+
description: Model-check a statewalk model, or your own TLA+ spec, with TLC as a test tier.
---

## From a statewalk model

```kdl
tier "models" {
  statewalk "tlc" "members.kdl"
}
```

statewalk exports the model to TLA+ and runs TLC in a container (`eclipse-temurin:21-jre`, `--rm`,
`--network none`). A TLC finding fails the test `tlc members.kdl`, named in the failure. Needs docker. When
testwalk runs inside [tman](https://github.com/standardbeagle/tman), the container carries the run's label, so
it is removed even if the run is killed.

## Hand-written TLA+

A concurrent protocol written by hand in TLA+ (a daemon's restart, a lock, an index under concurrent writes) runs
as a `tlc` node:

```kdl
tier "models" {
  tlc "models/tla/DaemonProtocol.tla"                                         // DaemonProtocol.cfg beside it
  tlc "models/tla/DaemonProtocol.tla" "--config" "models/tla/DaemonProtocol_install.cfg"
  tlc "models/tla/IndexConsistency.tla" "--config" "models/tla/as-built.cfg" "--expect-violation"
}
```

TLC runs in a container with the module's directory mounted read-only, no network, no capabilities, and `--rm`.
Each config is its own test. A violation fails it with TLC's shortest trace; a spec TLC cannot parse fails it
naming why; a container that never ran makes the tier `unreadable`.

`--expect-violation` pins a known defect in an as-built model: the test passes while TLC still finds the
violation, and fails once it no longer does, so a fix that lands is noticed and the pin retired.

`--workers` sets TLC's workers (default 1), `--image` another image, `--memory` what the container may use (`2g`; default `1024m`, half of it Java's heap); any other word goes to TLC (`-deadlock`).
The repository's [`samples/tla`](https://github.com/standardbeagle/testwalk/tree/main/samples/tla) holds a mutex
spec with a guarded and an unguarded config.
