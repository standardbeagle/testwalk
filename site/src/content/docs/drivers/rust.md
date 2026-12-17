---
title: Rust (cargo)
description: Run Rust tests through testwalk's cargo driver.
---

```kdl
tier "unit" {
  driver "cargo"
}
```

The arguments are `cargo test` flags (default `--workspace`), for example `driver "cargo" "-p" "my-crate"`.

- **Lists** with `cargo test --no-run --message-format json`, then each test executable's `--list --format terse`.
- **Runs** each test executable directly with `--exact` filters, reading its `test x ... ok` lines as they print.
  Doc tests are not run by this driver.
- **Relates** a changed file to its workspace package and every workspace package that depends on it, through
  `cargo metadata`.

testwalk does not install a toolchain: `cargo` must be on `PATH`.
