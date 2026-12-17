---
title: kw
description: Check a kw app's claims as a test tier.
---

:::note
kw is not public yet. This page is for teams that already use it.
:::

A kw app's statechart is its model. `kw` nodes run kw (`kw` on `PATH`, or the program `TESTWALK_KW` names) on the
app's source:

```kdl
tier "models" {
  kw "check" "teams.app.kw"                       // the compiler's refusals
  kw "verify" "teams.app.kw" "--bound" "Room=1"   // TLC over every reachable state: each claim, and deadlock
}
tier "models-land" {
  named-only
  kw "conform" "teams.app.kw"
  kw "diff" "teams.app.kw" "--against" "gen/runtime/manifest.json" "--fail-on" "destructive-gated"
}
```

- `check` and `conform` pass on exit 0 and fail with kw's diagnostic.
- `verify` fails a broken claim with the shortest sequence of operations that breaks it, as it does a reachable
  deadlock. kw's own host faults (docker unavailable, the TLC image missing) make the tier `unreadable`, not
  failed.
- `diff` is a land-time check. It passes with a summary of the deploy window, exposure and authorization changes,
  and fails only on what its `--fail-on` names: `requires-drain`, `destructive-gated`, `exposure`,
  `authorization` or `mcp-breaking`.

The full rules are in [testwalk.kdl](/testwalk/reference/config/#kw-nodes).
