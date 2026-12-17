# Starter kits

One small project per stack with verification wired in from the first commit: a lifecycle model of its one entity
(a purchase order a customer drafts and a manager decides), a driver that drives the product through the model's
scenarios over its public surface, unit tests, and the `testwalk.kdl` that runs them all failure-first. CI runs every
kit on each change to testwalk.

| kit | product | unit tests | models |
|---|---|---|---|
| `dotnet-react` | ASP.NET Core minimal API, React screen | `driver "dotnet"`, `driver "vitest"` | statewalk check, tlc, run over HTTP |
| `go` | a Go package | `driver "go"` | statewalk check, tlc, run over the package API |
| `cpp` | a CMake library and its command surface | `driver "ctest"` (GoogleTest) | statewalk check, tlc, run over the CLI; `tlc` on a hand-written TLA+ protocol with an as-built config pinned by `--expect-violation` |
| `kw` | a kw app | (kw's own) | `kw check`, `kw verify` of its claims; `kw diff` at land |

Start from one:

```
cp -r templates/go ~/work/myapp && cd ~/work/myapp && git init
testwalk                  # everything, failure-first
testwalk hook install     # each commit runs what it reaches: testwalk fast --staged
```

Then rename the entity, model your own lifecycles (`testwalk init models --name <entity>` adds another), and keep each
model's rules citing the spec (`R1`..). See track's `v2/workflows/guides/verification-first.md` for which check runs
at which stage.
