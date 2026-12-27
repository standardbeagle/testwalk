# testwalk

testwalk runs your app through each action and each pair of actions its lifecycle model allows, and reports each one where the app ends in a different state from the one the model predicts.

testwalk checks your running app against a model of its lifecycle. It drives the app through each transition and
each pair of transitions the model allows, each reached by the shortest route from the start, compares what the app shows with what the model says after each step,
and fails with the shortest path that reproduces a mismatch. It runs beside your existing tests, in any language,
and reports each failure the moment it happens, with the command that reproduces it.

```sh
dotnet tool install -g Testwalk
dotnet tool install -g Statewalk        # for the models tier
git clone https://github.com/standardbeagle/testwalk
cd testwalk/samples/members && testwalk
```

- **Lifecycle models**: statewalk models in KDL, TLC on TLA+, scenarios generated for each transition, each pair of
  transitions and refusal probes, run against your app through a small driver in any language.
- **Likeliest failures first**: drivers for .NET, Go, GoogleTest, CTest, Vitest, Playwright and Rust, ordered by
  history and by what your change reaches.
- **Live failures** on stderr and as JSON lines, flakes retried and labelled, per-run Postgres and Keycloak, and one
  verdict.

Linux (WSL2 on Windows, a Linux container or VM on a Mac), .NET 10. Docs: https://dev.standardbeagle.com/testwalk/ · Source: https://github.com/standardbeagle/testwalk
