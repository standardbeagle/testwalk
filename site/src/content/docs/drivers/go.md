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

A test's id is `<import path>.<TestName>`.
