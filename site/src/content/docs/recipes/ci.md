---
title: CI
description: Run testwalk in GitHub Actions or any CI, keep its history between runs, and read its result.
---

testwalk needs nothing from the CI system beyond a Linux machine, .NET 10 and your toolchains. Its exit code is
the verdict, so any CI reads it.

## GitHub Actions

```yaml
name: test
on: [push, pull_request]
permissions:
  contents: read
jobs:
  test:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          fetch-depth: 0            # the merge base orders related tests first
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
      - run: dotnet tool install -g Testwalk
      - name: keep testwalk's history between runs
        uses: actions/cache@v4
        with:
          path: ~/.local/state/testwalk/history
          key: testwalk-history-${{ github.run_id }}
          restore-keys: testwalk-history-
      - run: testwalk --events none > result.json
      - if: always()
        run: cat result.json
```

- `fetch-depth: 0` gives testwalk the merge base, so tests related to the pull request's change run first.
- Caching `~/.local/state/testwalk/history` carries the failure-first order from run to run. Without it every
  run starts with no history, which is safe, just slower to go red.
- `--events none` keeps stdout to the single result line. Failures still print to stderr as they happen, so
  they show in the job log live.

Add `dotnet tool install -g Statewalk` for a models tier, and Go, Node or CMake setup steps for their drivers.
GitHub's Ubuntu runners have docker, which `postgres`, `keycloak` and `statewalk tlc` need.

Since testwalk 0.9.0, that directory also holds a file with one line per run, which
[`testwalk stats`](/testwalk/reference/cli/#testwalk-stats) reads. To compare CI runs on your own machine, let the job keep its
`summary.json` and [add its record to your file](/testwalk/reference/config/#the-record-of-a-run-on-another-machine).

## Any CI

```sh
dotnet tool install -g Testwalk
export PATH="$PATH:$HOME/.dotnet/tools"
testwalk
```

Exit 0 is a pass and 1 a failure. 2 means the run could not be judged (a driver fault, a crash, a stop signal):
treat it as an infrastructure problem to retry, not a red change. The [verdicts](/testwalk/concepts/tiers/)
page lists every code.

## Only what a change reaches

```sh
testwalk --base origin/main            # order by what changed since main
testwalk --tier unit --fail-fast       # one tier, stop at the first real failure
```
