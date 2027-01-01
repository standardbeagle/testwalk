---
title: Go
description: Run go test packages through testwalk's go driver.
---

```kdl
tier "unit" {
  driver "go" "./..."
}
```

The arguments are package patterns (default `./...`), then `--` and any `go test` flags:

```kdl
driver "go" "./internal/..." "./cmd/..." "--" "-race"
```

- **Lists** with `go test -list . -json`.
- **Runs** each batch as `go test -json -run '^(TestA|TestB)$' <pkg>`, reading results as `go test` prints them.
- **Relates** tests to a change through `go list -deps` and the tests' imports: change a package and the tests
  that import it, directly or not, run early.
- **Repro** for a failure is the plain command: `go test -count=1 -run '^TestSub$' example.com/m/calc`.

Since testwalk 0.9.0, packages run side by side, as `go test ./...` runs them. Each is booked with the cores and memory its last runs used,
so packages that mostly wait overlap. If packages of yours share a port, a socket or a file, say so: `slots 1` runs them in turn, and
`alone "**/internal/daemon"` runs only that one with nothing beside it.

A test's id is `<import path>.<TestName>`.
