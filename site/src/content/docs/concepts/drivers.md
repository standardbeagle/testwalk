---
title: Drivers
description: A driver lists, runs and relates one language's tests over JSON lines, so testwalk can order them and report each failure live.
---

A **driver** is a small program that knows one test tool. testwalk talks to it over JSON lines on stdin and
stdout:

1. `hello`: what the driver can do.
2. `list`: every test, with a stable id and its file.
3. `graph`: which tests the changed files reach (optional).
4. `run`: run these ids, in this order. The driver sends one `event` per test the moment the tool reports it.
5. `bye`.

testwalk decides the order ([failure-first](/testwalk/concepts/failure-first/)) and judges the results. The
driver only lists, runs and relates.

## Built in

```kdl
tier "unit" { driver "dotnet" "tests/App.UnitTests" }
tier "go"   { driver "go" "./..." }
tier "cpp"  { driver "gtest" "build/tests/unit_tests" "--compile-commands" "build/compile_commands.json" }
tier "web"  { driver "vitest" "web" }
tier "e2e"  { driver "playwright" "e2e" }
tier "rust" { driver "cargo" }
```

| driver | lists with | runs with | relates by |
|---|---|---|---|
| `dotnet` | `dotnet test --list-tests` | Microsoft.Testing.Platform or VSTest filters | the C# namespace graph |
| `go` | `go test -list` | `go test -json -run` | `go list -deps` |
| `gtest` | `--gtest_list_tests` | `--gtest_filter` | includes, via `compile_commands.json` |
| `ctest` | `ctest --show-only=json-v1` | `ctest -R` | none |
| `vitest` | `vitest list --json` | `vitest run` with testwalk's reporter | relative imports |
| `playwright` | `playwright test --list` | `playwright test` with testwalk's reporter | relative imports |
| `cargo` | `cargo test --no-run`, then each executable's `--list` | each test executable with `--exact` | `cargo metadata` workspace dependencies |

Each guide has a full example: [.NET](/testwalk/drivers/dotnet/), [Go](/testwalk/drivers/go/),
[GoogleTest and CTest](/testwalk/drivers/gtest-ctest/), [Vitest and Playwright](/testwalk/drivers/vitest-playwright/),
[Rust](/testwalk/drivers/rust/).

After 0.8.0, the `dotnet` and `go` drivers run their batches side by side. In a tier, `alone "<glob>"` names the groups (Go packages, .NET
test classes) that need the machine to themselves, and `slots 1` runs everything in turn.

## Your own

Any program that speaks the protocol is a driver:

```kdl
tier "custom" {
  driver-command "python3" "tools/driver.py"
}
```

See [Write your own driver](/testwalk/drivers/custom/) and the [protocol reference](/testwalk/reference/driver-protocol/).

## What you get from a driver tier

- The tests likeliest to fail run first.
- Each failure is reported as it happens, with the command that runs that test alone.
- A failed test runs again alone (`flake-retries`, default 1). If it passes then, it is labelled a flake,
  remembered, and does not fail the tier.
- A test the driver was asked to run and never reported fails ("never reported this test"), so a package
  that did not build cannot pass by silence.
