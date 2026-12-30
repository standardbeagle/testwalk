# Contributing to testwalk

Thanks for helping. Bug reports with a small `testwalk.kdl` that shows the problem are the most useful thing
you can send; pull requests are welcome too.

## What you need

- .NET SDK 10 (`global.json` pins `10.0.100`, rolling forward to later feature bands).
- git, and on Linux util-linux `setsid` (testwalk puts each run in its own process group).
- Docker, for the integration tests: they use a shared Postgres 18 and Keycloak 26 on your machine.
- The toolchains of the drivers you touch: Go 1.24 or later, CMake and a C++ compiler with GoogleTest, Node 22
  or later, Python 3 for the models samples, and [statewalk](https://github.com/standardbeagle/statewalk) on
  `PATH` for the models tier's tests.

## Build and test

```sh
dotnet build Testwalk.slnx
dotnet run --project src/Testwalk -- services up    # once per machine: the shared Postgres 18 and Keycloak 26
dotnet test Testwalk.slnx
```

`services up` starts two long-lived containers (`testwalk services status` shows them). Each test run makes
its own database, roles and realm inside them and drops them afterwards, so runs never see each other.

The suite starts processes and containers. Containers a test starts carry the label `tman.run=$TMAN_RUN_ID`
when it runs under [tman](https://github.com/standardbeagle/tman), and are removed by the test either way.

## Making a change

- Keep a pull request to one behaviour. Say what it did before and what it does after.
- Add or change a test that fails without your change.
- A new flag, KDL node, verdict or driver operation changes the docs: `docs/config.md`,
  `docs/driver-protocol.md` or `docs/scheduling.md`, and the matching page under `site/src/content/docs/`.
- Add a line to `CHANGELOG.md` under the next version if users will notice.
- Warnings are errors (`TreatWarningsAsErrors`). `dotnet build` must be clean.

## Writing a driver

A driver is any program that speaks the JSON-lines protocol in
[docs/driver-protocol.md](docs/driver-protocol.md). The built-in ones live in
`src/Testwalk.Core/Drivers/`, and each has a sample project under `samples/` that its tests run against.
A new language needs both.

## CI runners

A push to a pull request runs the build and the fast tests (`ci.yml`), a few minutes on a GitHub-hosted runner. The
whole suite runs at the merge (`merge.yml`), and its result is the check `merge-gate`. A release runs the suite for
its tag.

Pull requests from branches of this repository merge in batches. When yours is reviewed and its own checks are green,
add the label `merge-ready` instead of merging it. The queue tests it together with others and moves main to exactly
what was tested. A pull request that breaks something loses the label and gets a comment that says why.

For a pull request from a fork, a maintainer's `merge-ready` runs the suite for it alone, on GitHub-hosted runners
(`ubuntu-latest`), which have docker, so the integration tests run there too. A push after that needs the label again,
and the branch has to be up to date with main. Tags and pull requests from branches of this repository run it on the project's
self-hosted runners. Two things keep a fork off those machines, and neither
depends on the workflow files, which a fork's pull request can edit:

- Every self-hosted runner runs a job-started hook that fails any job whose event comes from a fork.
- Workflows from outside contributors wait for a maintainer's approval before they run.

The `runs-on:` expressions in `.github/workflows/` send an honest fork pull request to hosted runners so it
works. They do not stop a dishonest one.

Releases (`publish.yml`) run only for a `v*` tag pushed to this repository, in the `production` environment, which is
limited to v* tags. A tag publishes without a further approval. Publishing uses nuget.org trusted publishing: no API key is
stored. The job trades its GitHub OIDC token for a one-hour key that nuget.org grants only to this repository's
`publish.yml` in the `production` environment.

The tool is one package for each platform and one that names them. `packages.yml` packs them and installs the tool on each
system, for a release and for a pull request that changes how it is packed.

## Licence

testwalk is dual-licensed under MIT or Apache-2.0, at your option. Unless you say otherwise, a contribution you
submit for inclusion is licensed the same way, without any additional terms or conditions.
