# testwalk configuration

testwalk reads `testwalk.kdl` at the repository root, read strictly; a run hands every process the env contract
(`TESTWALK_TEST_*`, below) and keeps its state under `~/.config/testwalk`, `~/.local/state/testwalk` and
`~/.cache/testwalk`. What testwalk adds (drivers, failure-first scheduling, live notification, the `models` tier) is in
"Additions" at the end, and in [driver-protocol.md](driver-protocol.md) and
[scheduling.md](scheduling.md).

## The configuration file

A project that writes its own test harness (a tier runner, a provisioning script and a test host,
easily several hundred lines) tends to get the same things wrong: a database and realm made and
dropped per run, cleanup that survives a kill, tests in the wrong tier, reports in a place nothing
reads, rate arithmetic, and an app that connects to Postgres as the superuser. `testwalk` owns that
once, for every project. The project declares its tiers as data and writes tests.

The project keeps its tests, its framework and assertions (xUnit, Vitest, Playwright, nextest,
CTest), its migrations, and, when it hosts its app in-process (to inject a clock or fault points),
that host. The runner owns the rest: one build, per-run test services, the warm server, tier order,
report collection, measurement against floors and budgets, teardown on every way out including a
kill, and the verdict. Code: `src/Testwalk.Core/Engine/`.

### The project's file

`testwalk.kdl` at the repository root, read strictly: an unknown node, a
missing argument or a placeholder naming a service the file does not declare is refused with its line, before anything runs.

```kdl
budget "2m"                  // every tier together, wall clock; build and setup excluded
setup-budget "15s"           // provisioning and the server's start
tolerance 10                 // a time is a finding past 10x its load-scaled line (the default; a tier may declare its own)
build "dotnet" "build" "App.sln" "-c" "Release"
build "npm" "--prefix" "src/App.Web" "run" "build"

postgres "18" {
  migrate "dotnet" "src/App.Api/bin/Release/net10.0/App.Api.dll" "migrate"   // reads TESTWALK_TEST_PG_OWNER_URL
  schema "src/App.Api/Migrations/**"
  app-role "app"
}
keycloak "26" {
  realm "tests/realm.json"
}
serve "dotnet" "src/App.Api/bin/Release/net10.0/App.Api.dll" "serve" {
  ready "/health"
  ready-every "50ms"         // the back-off between readiness probes
  stop-grace "5s"            // SIGTERM, then SIGKILL if it has not exited by then
  env "APP_PORT" "{app.port}"
  env "APP_DB" "{pg.app_url}"
  env "APP_OIDC_ISSUER" "{oidc.issuer}"
}

tier "unit" {
  run "dotnet" "test" "--project" "tests/App.UnitTests" "-c" "Release" "--no-build" "--ignore-exit-code" "8" "--report-xunit-trx" "--results-directory" "{reports}"
  select "--filter-method" "{select}"
  reports "trx"
  floor 1000
  budget "5s"
}
tier "integration" {
  needs "postgres" "keycloak" "serve"
  run "dotnet" "test" "--project" "tests/App.IntegrationTests" "-c" "Release" "--no-build" "--filter-not-trait" "Tier=Scenario" "--ignore-exit-code" "8" "--report-xunit-trx" "--results-directory" "{reports}"
  select "--filter-method" "{select}"
  reports "trx"
  floor 30
  budget "20s"
  route-p95 "50ms"
  query-cost
}
tier "scenario" {
  needs "postgres" "keycloak" "serve"
  run "dotnet" "test" "--project" "tests/App.IntegrationTests" "-c" "Release" "--no-build" "--filter-trait" "Tier=Scenario" "--report-xunit-trx" "--results-directory" "{reports}"
  reports "trx"
  per-call "100ms"
}
tier "web" {
  run "npm" "--prefix" "src/App.Web" "run" "test" "--" "--passWithNoTests" "--reporter=junit" "--outputFile={reports}/vitest.xml"
  select "{select}"
  reports "junit"
  budget "10s"
  bundle "src/App.Api/wwwroot" "200kB"
}
tier "e2e" {
  needs "serve"
  run "npx" "--prefix" "e2e" "playwright" "test" "--config" "e2e/playwright.config.ts" "--pass-with-no-tests"
  select "--grep" "{select}"
  select-join "|"
  reports "junit"
  budget "30s"
  playwright "e2e"
}
tier "ops" {
  named-only
  needs "postgres" "keycloak"
  run "dotnet" "test" "--project" "tests/App.OpsTests" "-c" "Release" "--no-build" "--report-xunit-trx" "--results-directory" "{reports}"
  reports "trx"
}
```

The .NET tiers run xUnit v3 on Microsoft.Testing.Platform: the repository's global.json sets
`"test": {"runner": "Microsoft.Testing.Platform"}`, since the .NET 10 SDK's `dotnet test` refuses
the VSTest form (`--logger trx`) for it, and the reports come from xUnit's own `--report-xunit-trx`
(the platform's plain `--report-trx` exits 5 there). Its `UnitTestResult` rows are what the reader
reads. xUnit's `--report-junit` names its files `*.junit`, which `reports "junit"` (files `*.xml`,
as Vitest and Playwright write them) does not find, so a .NET tier reports `trx`.

Placeholders: `{reports}` (the tier's own report directory), `{repo}` (the repository's root, an absolute
path: the directory holding the test file), `{select}`, `{pg.host}`, `{pg.port}`, `{pg.database}`, `{pg.app_user}`, `{pg.app_password}`,
`{pg.app_url}`, `{pg.owner_user}`, `{pg.owner_password}`, `{pg.owner_url}`, `{oidc.issuer}`, `{oidc.https_issuer}`,
`{oidc.client_id}`, `{oidc.client_secret}`, `{app.url}`, `{app.port}`, and in a driver tier's driver arguments and `env`
values `{batch}` and `{batch.dir}`, each batch's name and directory ([scheduling.md](scheduling.md#slots)). Each stands only where its
value exists, and the reader refuses it anywhere else with its line: a `build` takes none (it runs
before any service), `migrate` only `{pg.*}`, `serve` and its `env` the services the file declares,
a tier's `run`, `select`, `env`, `build` and model nodes `{reports}`, `{repo}` and the services its `needs` names, and `{select}` only in a
tier's `select`. The placeholders that carry a secret (`{pg.app_password}`, `{pg.app_url}`,
`{pg.owner_password}`, `{pg.owner_url}`, `{oidc.client_secret}`) stand only in a `serve` `env`
value: a command line is readable by every process on the host (`/proc/<pid>/cmdline`) for as long
as the command runs, so in any argv they are refused, naming the variable that carries the same
value (`TESTWALK_TEST_PG_OWNER_URL` and the rest). The same values reach every tier's environment (the env contract below), so a test
reads its environment, never this file. Durations are `h`, `m` and `s` (`"1h30m"`); `route-p95`,
`per-call`, `ready-every` and `stop-grace` take milliseconds too (`"50ms"`). `tolerance` is a whole
number, at least 1, at the top level (the run's budget and every tier's default) or in a tier (its
own); absent, it is 10. A file that declares
`serve` must declare `setup-budget`, the deadline its start is waited for within, and the serve block
must declare `ready`, `ready-every` and `stop-grace`: nothing is defaulted. Sizes are `B`, `kB` or `MB`, decimal.
`reports` is `trx`, `junit` or `none` (a type check or a build, judged by its exit alone). Whatever it is, a race that
`go test -race` or ThreadSanitizer reports in the command's output is a failed result ([Races nobody modelled](races.md#races-nobody-modelled)).

### What `--select` takes

An item is one of three things:

- **A test file or a folder that exists**, relative to the directory the test file (`testwalk.kdl`) is in, or absolute:
  `--select web/src/cart.test.ts`, `--select tests/Api`. It selects the tests in that file, or in the files under that
  folder. In a driver tier those are the tests whose `file` the driver names there; a test whose driver names no file is
  matched by its id.
- **A test's name as testwalk prints it** for a failed test. The printed command runs that test again.
- **A part of a test's id**, in a driver tier. A models tier matches its own ids.

A tier with a command of its own (`run`) takes paths and printed names once it says what runs its tests and which files are its own:

```
tier "web" {
  run "pnpm" "vitest" "run" "--reporter=junit" "--outputFile={reports}/web.xml" "--passWithNoTests"
  reports "junit"
  runner "vitest"
  tests "web/**/*.test.ts"
}
```

`runner` is `dotnet`, `go`, `gtest`, `ctest`, `vitest`, `playwright` or `cargo`, and testwalk appends that runner's own
filters to `run` (ahead of a `--` where the runner needs them there). `run` must therefore end where the runner takes
arguments: call the runner itself, not a script that drops them. What a selected file holds is read from its text, so
nothing is built to find out:

| runner | a file becomes | a name becomes |
|---|---|---|
| `dotnet` | its classes, by `--filter-method` (Microsoft.Testing.Platform) or one `--filter` (VSTest) | the method; every case of a theory runs |
| `go` | its `Test`, `Example` and `Fuzz` functions, by `-run` | the function; its other subtests run too, and so does a test of that name in another package |
| `gtest` | its `TEST`, `TEST_F`, `TEST_P` and `TYPED_TEST`, by `--gtest_filter` | that test |
| `ctest` | its GoogleTests, or the `add_test` names of a `CMakeLists.txt`, by `-R` | that test |
| `vitest` | the file | the file and `--testNamePattern` |
| `playwright` | the file | the file and `--grep` |
| `cargo` | its module, or the test functions of a file in `tests/`, as `cargo test` or nextest (`-E`) takes them | that test |

A tier that owns none of the selected items does not run, and that is no failure: a line says `not run  no selected test is in it`.
A selected file that is the tier's but names no test testwalk can read (a testify suite's methods) makes the tier run whole, and
the pass says so. `runner` and `tests` go together, and not with `select`, which stays for any other runner: such a tier gets the
items as typed.

**Only what the selected tests need is started.** The host's services, the run's database and realm, the server, browsers and a
tier's own builds follow from the tiers that hold a selected test. A driver tier that needs a service or a browser is built and
lists its tests first, without the services' values, so its driver must be able to list without them; one that cannot is run as
if it held a selected test. The top-level builds run unless every tier is ruled out without listing.

### The command

```
testwalk [--tier <name>,...] [--select <item>...]   run tiers
testwalk --reached [--base <ref>] [--tier ...]       run only the tests and models a change reaches
testwalk reap                                       tear down what dead runs left
testwalk services up | status                       this host's shared test services
testwalk init dotnet | ts                            write an adapter into the repository
testwalk init models [<stack>] [--name <entity>]     scaffold models/, a driver and the models tier
testwalk fast [--staged] [--all] [--base <ref>]      only the model checks and fast tiers a change reaches
testwalk hook install | uninstall                    a git pre-commit hook running `testwalk fast --staged`
```

With no `--tier`, every tier not marked `named-only`, in file order; `named-only` tiers (ops checks
that start and stop servers, cap tests) run only when named, once per milestone. `--select` takes
the rest of the line; what an item means is under [What `--select` takes](#what---select-takes).
A tier that declares `select` gets its arguments appended, with `{select}`
standing for the items: with `select-join`, once, the items joined (`--grep A|B`); without it, once
per item (`--filter-method A --filter-method B`, or `{select}` alone for a runner that takes test
files). A tier that declares neither `select` nor `runner` runs whole, and the pass discloses it. A selection is vacuous only
when no tier ran a test of it: the selected tests may all live in one tier. So a tier's `run`
carries its runner's flag to exit 0 having run no test (`--ignore-exit-code 8` for
Microsoft.Testing.Platform, which exits 8; `--passWithNoTests` for Vitest and `--pass-with-no-tests`
for Playwright, which exit 1, all measured on a selection matching none): the judge reads only the
exit and the reports, so a runner that exits non-zero for no match fails the tier, as a crash
would, and ends the run before the tier that holds the test. The flag changes only that exit: a
tier that exits 0 with reports naming no test that ran is vacuous on a whole run (and passes on a
selection), and one that exits non-zero with no failed test in its reports fails, naming its
output. An empty JUnit report file records no test (Vitest leaves its JUnit file empty when it
finds no test file); an empty TRX is unreadable, since vstest writes one whole as the run ends. The first tier that does
not pass (a vacuous one aside) ends the run; the tiers after it do not start. The exit and the
stdout JSON are a check's (see Checks): 0 pass, 1 fail with findings, 2 unreadable (a SIGINT or
SIGTERM among them, after its teardown), 3 usage, 4 vacuous, 5 missing, 6 host busy, 7 report
unreadable (a tier that exited 0 with reports that did not read; one that exited non-zero fails, its
output's failed tests named; see "Reports that do not read"), a tman exit passed on.
Stdout is the result JSON alone; the runner's lines, reaps and usage errors go to stderr, so a
caller (a CI job, a pre-merge check, another tool) reads the verdict from stdout and the exit.
When the caller sets `TESTWALK_TEST_REPORTS`, every tier's reports reach that directory as JUnit,
each file prefixed with its tier's name: a JUnit tier's files copied, a TRX tier's tests written as
`<tier>-trx.xml`, each named as its TRX names it. The caller reads one format, so a selection that
ran only .NET tests is counted, not judged vacuous, and the tests keep their names. On a host with BeagleTerm the same verdicts, per
tier, are in its Checks panel (`TESTWALK_CHECKS=off` turns that off; docs/scheduling.md, "BeagleTerm's Checks panel"). A project's `./test` runs testwalk through a tman alias: `alias "test" { command "testwalk"; }` in `.tman.kdl`,
then `tman init --shims` writes `./test`, which runs `tman run --alias test` with its arguments appended. Not
`tman run --alias test -- testwalk "$@"`: with `--alias`, tman runs the alias's own command and appends what follows.

### Host test services

One Postgres per major version and one Keycloak per host, shared by every project and run on it,
bound to `127.0.0.1` with CPU and memory caps: `testwalk services up` makes or starts them
(idempotent; containers `testwalk-test-pg<major>` and `testwalk-test-kc<major>`; admin
credentials generated on the host into `~/.config/testwalk/test-services.kdl`, mode 0600, never
printed). A tier that needs a service this host lacks is `missing` naming that command.

The services stop when nothing uses them and start on demand. Two minutes after the last run that uses a service has
ended, however it ended, the service is stopped (`docker stop`, never a removal, so the container keeps its port and
password). Runs that follow each other within that time do not wait for a new start: a stopped Keycloak takes about 15 s.
testwalk stops only a container that a run started. One that somebody started, with `testwalk services up` or
`docker start`, stays up, and `up` also keeps one that a run started.

The runs that use a service are noted in `~/.local/state/testwalk/service-leases/<container>.json`, so they have to share a
home directory, and a testwalk up to 0.6.0 notes nothing: use one version on a host. A small shell waits for each run's end.
A scheduler that clears up what a command left behind with a SIGTERM ends its two minutes early, and the service stops then.
When the shell is killed outright, the service may stay up; an idle stopper on the host, which stops a service nothing has
used for a while, covers that.

Before its builds, `testwalk` starts each service its
tiers need whose container is stopped (`docker start`, never a recreate, so the port and password the
file keeps stay the container's) and waits for its health check; a start that fails is `unreadable`
quoting the container's log. A container the file names but docker does not have is left to `up` and
named on stderr. The runner's own integration tests start them the same way (`SharedTestServices`).

`up` brings up the services the repository's test file declares, at their majors (outside
such a repository, Postgres 18 and Keycloak 26); this build knows Postgres 16, 17 and 18 (the
major's image tag) and Keycloak 26 (an exact tag, `26.3.3`). Each new service's entry (a free
loopback port, the admin user, a generated admin password) is written to the file before its
container is made, so a container never exists whose password nobody kept; a container of that name
the file does not record is refused (exit 2), never adopted or replaced. One `up` runs at a time on
a host: it holds `test-services.kdl.lock` exclusively from before it reads the file until its last
health check, and another `up` meanwhile is refused (exit 2), since two would each write a password
and only one of their containers would be made. The admin password reaches
docker on stdin as an env file (`--env-file /dev/stdin`), never in argv. Each container runs with
a CPU limit that follows the machine (below) and `--memory 2g --memory-swap 2g --restart no` (Keycloak the same, its heap fixed at 1 GB), published on `127.0.0.1` only, and
a docker health check (Postgres's `pg_isready`; Keycloak's `GET /realms/master` over bash's
`/dev/tcp`, since its image has no curl) whose start period bounds the first start: Keycloak's
`start-dev` builds itself then, 37 to 64 s on a dev machine. Inside the start period Postgres's check
runs every 100 ms (`--health-start-interval`), so a start is seen healthy within a tenth of a
second of Postgres accepting rather than up to a whole interval later. A stopped container is started, a running
one kept, and a kept one takes its CPU limit, this build's restart policy and at least 2 GB of memory in place (`docker update`; a higher memory limit stays, see below). `up` returns once every service is healthy and its admin login answered (Postgres
`select 1`, Keycloak's admin token 200). `status` prints `<container>  <kind> <major>
127.0.0.1:<port>  <health>  <n> CPUs, throttled in <n>% of its time slices since it started` per recorded service (a
stopped one without the share) and exits 0 only when all are healthy, else 5
naming `up`. The file is KDL, one node per service:

```kdl
postgres "18" {
  container "testwalk-test-pg18"
  port 41873
  admin-user "postgres"
  admin-password "<64 hex characters>"
}
```

**The CPU limit.** Every run on the host shares the service, so its limit is a quarter of the cores docker has (`docker info`), and at
least 2: 2 on a machine with 2 cores, 3 with 12, 8 with 32. `up` and the start of each run that uses the service give it to
a container that exists with `docker update`, without a restart. They only raise it: a higher limit that you set with
`docker update --cpus` stays. For a limit of your own, higher or lower, add `cpus` with a whole number to the service in the file:

```kdl
postgres "18" {
  container "testwalk-test-pg18"
  port 41873
  admin-user "postgres"
  admin-password "<64 hex characters>"
  cpus 4
}
```

`up` keeps the line, and docker refuses a number above the machine's cores. testwalk up to 0.8.0 does not know `cpus` and refuses the
whole file, so add it only when every testwalk on the host is newer.

A service at its limit is throttled: it waits for the rest of a time slice (0.1 s), and every run that uses it waits along. When that
happened in more than a tenth of the service's slices between a run's start and its end, the run says so on stderr and in the `warnings` of
`summary.json`. It changes no result. The counts are the container's own (`cpu.stat` of its cgroup, version 2); on a host with
cgroup v1 `status` says `throttling not measured` and a run says nothing.

**The memory limit.** A service is made with 2 GB on every machine. On a container it keeps, `up` lets the higher of the container's own
limit and 2 GB win: a lower limit, or none, becomes 2 GB, and a higher one that you or a project set with
`docker update --memory 3g --memory-swap 3g` stays, and `up` names it. In each case `up` sets the swap limit to the same value, so the
container gets no swap. A container that is removed and made again starts at 2 GB.

A Postgres container keeps its data in the unnamed volume docker makes for it, since the Postgres images declare one. The
volume lasts as long as its container: `up` removes a container that was created but never started with `docker rm -v`, which
takes that container's unnamed volumes and leaves every volume that has a name. When you remove a service by hand, use
`docker rm -f -v <container>`; without `-v` the volume stays on the host with its databases. The data is in neither of the
two other places it could be:

- A tmpfs loses its data when the container stops, and a service stops two minutes after its last run, so every start would
  begin without the projects' migrated templates. It also counts against the container's memory limit (2 GB unless raised), which all runs on
  the host share.
- A named volume stays behind even with `-v`, so whoever removes a container, tman included, would have to remove the
  volume in a second step.

The test Keycloak can be its own https sign-in provider. When it imports an OIDC provider from an https issuer,
it has to reach the issuer and trust its certificate, so `up` makes it with a certificate for `sso-provider.standardbeagle.com`, a name that leads to
the container itself (`--add-host`, no DNS entry), and with the authority that signed it in `conf/truststores`, beside the JVM's
public ones. `{oidc.https_issuer}` (`TESTWALK_TEST_OIDC_HTTPS_ISSUER`) is the run's realm on that name,
`https://sso-provider.standardbeagle.com/realms/wtt-<run>`: a test gives it to Keycloak as a provider's issuer, and needs no
internet for it. Only Keycloak can call it, since port 443 is not published; the test itself uses `{oidc.issuer}`, http as
before. The certificate is made for one container and lasts ten years. Its key goes to docker on stdin and is a file in the
container that only Keycloak's user reads; the authority's key is dropped once it has signed. Neither is written outside the
container.

A Keycloak takes these settings only when it is made. `up` keeps one made with other settings, or whose certificate ends within
90 days, and says so on stderr: making it again takes the realms of every run on it along. When no run uses it,
`docker rm -f -v <container>`, with the name `up` prints, and `testwalk services up` make it again on the same port and admin
password. testwalk up to 0.5.0 keeps the new one too. Until then
`{oidc.https_issuer}` names an address that Keycloak cannot reach.

`TESTWALK_TEST_SERVICES_PREFIX` replaces the `testwalk-test-` prefix, so the tests of
`services up` itself make throwaway containers apart from the host's.

The host's services outlive every run by design and belong to none: they carry no `tman.run`
label, and what a run makes in them (its database, roles and realm) is its ledger's to undo, at its
teardown or by the next start's reap (`testwalk reap`). A container a run starts for itself is
the run's: it carries `tman.run=<TMAN_RUN_ID>`, the tman run it was made in, and tman removes it
(`docker rm -f -v`) once that run is no longer live, however it ended. So throwaway services, made
under `TESTWALK_TEST_SERVICES_PREFIX`, carry the making run's label; and a container a tier's
tests start carries the `TMAN_RUN_ID` the tier's command sees: the innermost tman run around it
(the `./test` alias's run, or the nested run a tman PATH shim wraps `dotnet test` in), so it is gone
once that run is. The two never
cover the same thing: the ledger undoes what a run made inside the shared services, the label what
a run started beside them. The label is the backstop, never the teardown: whatever starts a
container removes it when done (a fixture's dispose, a script's EXIT trap). The run that owns a
container is one on the docker host it runs on: a script that starts one over ssh runs its remote
half in a tman run there (`ssh <host> tman run -- <script>`), never labelling it with a run id from
the calling host, which that host's tman has never seen.

Per run the runner provisions what the tiers it runs need, and nothing a run creates is shared with
another run:

- **Postgres.** A template database per project and schema hash (the contents of the files `schema`
  names, with the `migrate` argv and `app-role`), so the migrations run once per change to them and
  every run and worktree after clones the result. The files are what git lists for the globs,
  tracked or untracked but not ignored (one `git ls-files`), hashed as they are in the working tree
  by the runner itself rather than by a git process per file, so an uncommitted migration builds its
  own template rather than cloning a stale one; the project is the repository's root commit.
  The template is `wtt_tpl_<root commit, 12>_<hash, 16>`. It is
  built under an advisory lock on the hash into a temporary name and renamed when the migrations
  exit 0, so a half-migrated template is never cloned. The
  migrations run as a login role whose default role is the cluster-wide NOLOGIN group `wtt_owner`
  (`ALTER ROLE ... SET role = wtt_owner`), so every object they create is the group's, and `app-role`
  exists as a NOLOGIN group before they start. The run gets `CREATE DATABASE wtt_<run> TEMPLATE ...`,
  CONNECT revoked from PUBLIC, and two login roles with generated passwords, the only ones that may
  connect to it: `wtt_<run>_owner` (in `wtt_owner`: the tests' arrange-and-assert seam) and
  `wtt_<run>_app` (in `app-role` only; NOSUPERUSER, NOCREATEDB, NOCREATEROLE). The app under test
  connects as the app role, so a grant the migrations forgot fails a test rather than shipping, and
  neither a test nor the app is handed the superuser. All but the newest three templates of a
  project (by oid, the order their builds began in) are dropped when no run is cloning them, never
  the one the run just built. One that can't be dropped is said on the run's setup line and fails nothing.

  The run's database is owned by `wtt_<run>_owner`, not by `wtt_owner`: an owner may always
  connect, so a database the group owned would admit every other run's owner role. The template's
  `public` schema is made the group's before the migrations run: left to `pg_database_owner`, a
  clone's `public` would be the run's owner role's, and its sessions, acting as the group, could not
  create there. It is cloned with `STRATEGY FILE_COPY` (a checkpoint and a copy of the files,
  rather than writing every page of the template to the WAL). Every password (the run's two roles, the migration role)
  reaches the server as a SCRAM verifier computed here, never as the password itself, so none is in
  the server's log. The verifier uses one iteration: every such password is 256 random bits, which
  stretching does not protect further, and Postgres re-derives the verifier on `CREATE ROLE` (7 ms
  per role at 4096 iterations on a dev machine). A run's provisioning and teardown use one admin
  connection, from a pool the process keeps per service; the group check, the lock and the
  template lookup go in one round trip, the run's roles in one more, and `CREATE DATABASE` alone,
  since Postgres refuses it inside a transaction. The migrations get the `pg.owner_*` placeholders
  and the matching `TESTWALK_TEST_PG_*` variables, pointing at the template being built,
  and `TESTWALK_TEST_RUN`;
  `{pg.app_*}` is refused in `migrate`, since the app role does not exist yet. A `migrate` that
  exits nonzero fails the run (finding `migrate`, all it printed) and leaves no template. A
  pre-existing `wtt_owner` or `app-role` that can log in, or holds superuser, createrole or
  createdb, is refused rather than used. `app-role` is a Postgres name (`[a-z_][a-z0-9_]*`), and
  neither `wtt_*`, `postgres` nor `public`. Since a password or URL placeholder in an argv is
  refused, the migrations read `TESTWALK_TEST_PG_OWNER_URL`, or its parts, from their environment.
- **Keycloak.** The project's realm export imported as realm `wtt-<run>`, its clients' secrets and
  its users' passwords replaced by generated ones, its users' subjects read back after the import.
  The export's `id` and `containerId` fields are dropped, so one export imports again and again on
  one Keycloak; a component's `parentId` naming the realm is dropped with them, and one naming
  another component is refused, since that id no longer exists. The client the env names is the
  export's one confidential client that is not bearer-only and not Keycloak's own (`account`,
  `account-console`, `admin-cli`, `broker`, `realm-management`, `security-admin-console`), and it
  must enable direct access grants, which is how a test logs a user in; none or two are refused.
  Every confidential client gets a generated secret; every user but a service account a generated
  password. `TESTWALK_TEST_OIDC_USERS` is keyed by the export's usernames as written; Keycloak
  stores them lower-cased, which is how the subjects are read back. The realm path is relative to
  the repository, with no `..`. The admin calls carry one token per Keycloak, kept by the process
  and replaced only when Keycloak answers 401 (the call is then sent once more with a new one), since
  each token request hashes the admin password (about 55 ms on a dev machine).
- **The warm server.** `serve` starts once, the Release build `build` produced, on a free loopback
  port the runner picks (`LoopbackPort`: outside the host's ephemeral range, so no `bind(0)` or
  outgoing connection takes it before the server binds it; `{app.port}`, `{app.url}` is `http://127.0.0.1:<port>`), before the first
  tier that `needs "serve"`, its `env` expanded; it stays up for every tier after that needs it and
  stops after the last (SIGTERM to its process group, SIGKILL once `stop-grace` passes). It is the
  run's process like any other, in the ledger, so a killed runner's server is reaped by the next run.
  Its output is read as it comes into a file of the run's directory, so it never blocks on a full
  pipe and memory stays bounded while a finding can state all of it. It is ready
  when `GET <ready>` answers 2xx. Its listening is no event this process can see (nothing of ours
  changes when another process calls `listen`), so readiness is tried again, `ready-every` apart,
  while the connect is refused or the answer is not 2xx; once the port accepts, the request waits on
  the server's answer, never on a clock. Every wait races the server's exit and what is left of
  `setup-budget`: one that exits first fails the run stating its output, one not ready by the
  deadline fails it naming its last answer and that output, and one that exits during a tier fails the
  run and ends the tiers. A tier that does not need `serve` gets none of its values.

The run's time to here is its setup, judged against `setup-budget` and never charged to a tier.
Postgres and Keycloak are provisioned side by side, as one `services` step whose line names each
(`postgres 18 wtt_<run> from <template> N s`, `keycloak 26 realm wtt-<run>, client <id>, N users N
s`); its wall is the slower of the two. A template build is shown on that line (`built now
(migrations N s, not setup)`) and not charged: it runs once per schema change, and charging it to
the run that changed the schema would fail that run's budget for work no run after it repeats.

### The env contract

Every tier's process gets: `TESTWALK_TEST_RUN` (the run id), `TESTWALK_TEST_TIER`,
`TESTWALK_TEST_REPORTS` (the tier's report directory), `TESTWALK_TEST_ROUTES` (the file route
records go to); with `postgres`, `TESTWALK_TEST_PG_HOST`, `_PORT`, `_DATABASE`, `_APP_USER`,
`_APP_PASSWORD`, `_APP_URL`, `_OWNER_USER`, `_OWNER_PASSWORD`, `_OWNER_URL` (the URLs as
`{pg.app_url}` and `{pg.owner_url}` give them); with `keycloak`, `TESTWALK_TEST_OIDC_ISSUER`,
`_HTTPS_ISSUER` (the realm as Keycloak itself reaches it, above), `_CLIENT_ID`,
`_CLIENT_SECRET`, `_USERS` (JSON `{name: {username, password, subject}}`); with `serve`,
`TESTWALK_TEST_APP_URL`; and `PLAYWRIGHT_BROWSERS_PATH` (below). These names are the interface; an
adapter only reads them. A `TESTWALK_TEST_*` variable the runner itself inherited (an outer run's,
when the runner's own tests run inside a tier) reaches no process of the run: each gets only this
run's.

### The ledger: teardown that survives a kill

Before it makes anything the runner writes `~/.local/state/testwalk/test-runs/<run>.json` (written
to a temporary name and renamed), naming itself by pid and `/proc` start time, and before each
resource it adds that resource: each process it starts (pid and start time; each in its own process
group), the database, the roles, the realm, its temporary directories. A process starts through
`setsid` (a new session, so its group is its pid and a Ctrl-C reaches only the runner) and a gate
shell that waits for one line on its input before it execs the command: the runner records the pid
and only then writes the line, so a runner killed in between leaves a gate that exits on EOF, never
a command the ledger does not name. Every process of the run carries `TESTWALK_TEST_RUN` in its
environment, so a teardown also kills a descendant that made its own session. The runner is a child
subreaper (`prctl(PR_SET_CHILD_SUBREAPER)`), so such a descendant that loses its parent is
reparented to the runner, not to init: the run's own teardown looks only below the runner, at the
processes started since its first (Linux assigns pids upward in turn, so that is a window of pids,
not a read of the host), and reads the environment only of those. It reaps a killed orphan
reparented to it, which .NET would leave a zombie, and counts a zombie as gone. On exit and on
SIGINT or SIGTERM it tears them down in reverse and deletes the ledger. A run that is stopped gives its services 5 s for that; what they had not
dropped by then is named in its result and stays in the ledger. Every `testwalk`
start, and `testwalk reap`, reaps each ledger whose runner is not alive (no such pid, or one
with another start time): it kills each recorded process group whose leader's pid still names
that leader (pid and start time), and every process the host started since that runner that
carries the run's mark (its tree is gone, so this one path reads the whole host); it drops the
database `WITH (FORCE)`, the roles and the realm, and removes the directories and the ledger. A
leader's pid once free is not signalled as a group: it can since be the id of a stranger's group
whose leader exited (a daemon's session), so a reap finds the run's processes in it by their mark:
one member carrying it proves the group the run's, and the reap kills the group whole, a member a
test started with an environment of its own among it; a group with live members none of which
carries the mark is named as a possible survivor and its ledger kept, never dropped. The run's own teardown signals that group only while one of its own descendants is in it (a
group's id is not reused while it has a member, and nothing outside its session joins it). .NET
reaps a leader before the runner sees it exit, so this is how every tier and server exit ends its
group: whole and at once, so a member forking just then leaves no child holding the output pipes. A reap touches only what a ledger names, so it never guesses from an age or a name prefix.
A database, role or realm is recorded with its
service's port, and dropped through the admin login the services file holds for that port; one whose
port the file no longer names is kept and named in the reap's line, never guessed at.

After its own teardown a run checks for leaks: a process of the run the host would not let it
kill (another user's; named with its parent and its command line, less what looks like a secret), or a database, role or realm still present, or one whose service does not answer, fails the run naming it; its ledger is kept, so
`testwalk reap` drops it once the service answers. A run that could not be judged (`unreadable`) stays so and names it too. A listener is not
checked apart from its process: a socket closes when the last process holding it dies, so a listener
of the run's can outlive the teardown only in a surviving process, which is the leak named. Not seen:
a listener held by no process of the run, such as a port docker publishes for a container a test
started through docker's daemon.

That is Linux. The other systems differ in this:

- **macOS** has no `setsid` command and no subreaper. The system's own `perl` puts each process in a session of its own, in
  front of the same gate. An orphan goes to launchd, so the run's own teardown reads the whole process list (`sysctl`), as a
  reap does, and finds the orphan by its group or by `TESTWALK_TEST_RUN`. With System Integrity Protection on, macOS hides
  the environment of its own programs: such a one that left its session and lost its parent is not found.
- **Windows** has job objects. The runner is in one that ends everything in it when the runner ends, however it ends, and
  each process it starts has a job of its own inside that one. So a killed run leaves nothing for a reap but its
  directories and its ledger.

### A service that goes away during a run

When a test of a driver tier fails, the run asks the Postgres and the Keycloak the tier needs for a login. If one does not
answer, the tier ends there and the run is `unreadable`, naming the service: that failure is
not counted as a test's. A test that failed while the service still answered fails the run. A `command` or `models` tier runs to its own end; if it fails and a
service it needs does not answer then, it is `unreadable` in the same way.

### Measurement and the verdict

Each tier is judged from its reports, never from its console: each test's name, outcome and duration
(TRX `UnitTestResult` `outcome`, `duration`; JUnit `testcase` `time` and its `failure`, `error` or
`skipped` child), read through `ReportXml` (cleaned of what XML 1.0 forbids). A tier whose reports
still do not read is judged on its exit alone and measures nothing (see "Reports that do not read").

| rule | from | fails when |
|---|---|---|
| tests | the reports | a test failed (each named); `vacuous` when reports are declared and none ran |
| `floor N` | the reports | the tests per second over their summed durations is under N, unless those durations total under 2 s (a rate that short is host noise) |
| `budget` | the clock | the tier's wall clock, its services already up, exceeds it |
| `route-p95` | route records made inside a test | the nearest-rank p95 of any method and path called at least 20 times exceeds it |
| `per-call` | route records | a test took longer than its recorded calls (at least one) times it |
| `query-cost` | route records' counts | a request re-read, a route's reads grew with its rows, or a batch was written row by row (**Query cost**) |
| `bundle <dir> <max>` | the build output | the gzip sizes (level 6) of the `.js` and `.css` files under dir sum past max; build output is not tracked, so this is the one read of the disk rather than git |
| `budget` (top level) | the clock | every tier together exceeds it (judged as a tier's time, against the tiers' load together) |
| `setup-budget` | the clock | provisioning and the server's start exceed it |
| credentials | the run's own output | a password or secret the run generated appears in any output it captured, any report, or a `.tman/` log |
| leaks | the ledger | anything listed above survives teardown |

**The time lines are the design's, and they catch orders of magnitude.** `floor`, `budget`,
`route-p95` and `per-call` state what a unit of work should cost, set when the work is designed, and
never moved to make a run pass: no finding's fix suggests raising one. A test cannot hold a host to an
absolute speed (the same sha walls 4 s and 9.6 s on one host under another checkout's build), so the
times exist to catch a change that costs ten times what it should or brings a worse algorithm; an
absolute speed is for a performance review to hold, not a test run. So a time is judged in two steps, neither
of which moves the line:

- **Scaled by the host's load.** Each tier's measure reads the kernel's CPU pressure
  (`/proc/pressure/cpu`, the `some` line's `total=`, microseconds during which a runnable task waited
  for a CPU) before and after: the difference over the tier's wall is its stall share `s`, held to
  0..0.95, and its load factor `f = 1/(1-s)` (`HostLoad`, `CpuPressure`). The floor is divided by `f`
  and the budget, `route-p95` and `per-call` multiplied, before anything is compared. PSI is the one
  sensor: a host without it (no `CONFIG_PSI`, or booted `psi=0`) has its load unmeasured, and every
  time over its line there is a warning, never a finding, saying so.
- **Within the tolerance it is a warning.** A time over its scaled line by no more than `tolerance`
  times (10, an order of magnitude, unless the file says otherwise) is a warning in the tier's line
  and the summary's `warnings`; only one past it is a finding. A route called fewer than 20 times is
  not judged on its p95 at all (nearest rank over fewer calls is the slowest call, a single outlier: a route
  called 3 times would fail at 63.4 ms against 50 ms on one slow call); one whose slowest call is
  over the scaled line is a warning naming that call and the count (`TierJudge.RouteP95MinCalls`).

Each tier's summary keeps `load {measured, stall, factor}` and its `warnings`, and so does its
`firstMeasure`; the run's own budget's warnings are the summary's top-level `warnings`.

A tier that fails on its times alone (floor, `budget`, `route-p95` or `per-call`; no failed test, no
failed exit, no `route-p95` that wrote no record, no bundle over its size, no query cost) runs once more on the same services, and that second measure is
its verdict, since a load spike PSI's difference can average away still stretches one measure: a time only grows when the host is loaded, so of two measures the faster is the nearer
to the tier's own, and a host busy with another checkout's build does not fail a change it would
pass alone. On one laptop, the same commit's unit tier walled 4.06 s against its 5 s budget at
load 3, and 9.59 s at load 10 while another checkout built. A tier slow on both measures fails, its
line and the summary naming the first measure's wall and findings (`firstMeasure`)
(`A_tier_over_its_budget_once_and_within_it_on_a_re_measure_passes_naming_both_measures`). The first
measure's reports and route records are kept, not replaced, so the credentials scan reads them too
(`A_secret_in_the_reports_of_a_re_measured_tier_s_first_measure_fails_the_run`); the caller receives
the second measure's reports. A tier slow on its times alone on both measures, with a load factor of
1.25 or more on either (`TierJudge.BusyFactor`), is the host's: the run answers `host_busy` (exit 6,
its findings beside a reason naming both loads), so a caller can retry the run when the host is
quieter instead of charging the change with the host's load. On a quiet host (factor under 1.25) the findings stand as the change's
(`A_tier_slow_on_its_times_alone_twice_is_the_host_s_on_a_busy_host_and_the_change_s_on_a_quiet_one`). Judging
CPU time instead was rejected: a browser tier's wall is mostly waiting on the server and the browser,
processes outside the tier's own, so its CPU time measures little of what its budget bounds.

**Known gap: the stall is the whole host's, the run's own tasks included.** PSI's `some` counts
every runnable task that waited, so the tier's own threads, the warm server and the host Postgres
add to the stall as much as another checkout's build does. A tier that asks for more CPUs than the
host has, which a change that adds CPU work to a parallel suite or to the server can do, raises its
own factor (up to 20 at the 0.95 cap), widens its own lines, and on a re-measure reads `host_busy`
where its findings are the change's. Nothing at hand separates the two: the run's processes are in
no cgroup of their own, and a finished process's run-queue wait (`/proc/<pid>/schedstat`) is gone
with it. So a CPU-bound regression that oversubscribes the host is caught only past 10 times a line
that its own load has already stretched.

A route record is one JSON line per request, `{"test","method","path","ms"}`: the test's name as its
report spells it (`null` for a request made outside a test, such as a fixture's setup), the method,
the path without its query, and the milliseconds, fractional, until the response's headers arrived,
and, when the project's test host counts them, what the request cost the database (**Query cost**).
Each is one `O_APPEND` write, so parallel tests and test processes share the file. The runner
normalises the path (a segment of digits, a UUID, a ULID, or 16 or more hex characters becomes
`{id}`), so a route's records group across ids. The build is timed and reported apart, and judged
by its exit alone.

The join from a record to its test is exact: the record's `test` equals the test's name in the
tier's reports as the running test knows it, which is TRX's `testName` (xUnit v3's
`TestDisplayName`, theory arguments included) or JUnit's `name` without its `classname` (Vitest's
`currentTestName`, `Cart > adds`; Playwright's title path less its file, `Checkout › pays`). A
record naming no test there, or a name two of its tests share, makes the tier `unreadable` naming
the record's line, and so does a line that is not exactly the four keys, with or without all of the
query counts. `per-call` is refused on a
tier with reports `none`, and a test it judges must have a duration. A whole tier that declares
`route-p95` and wrote no record from inside a test fails, since the judge would judge nothing (a
tier run with a selection may reach no route, and passes). A record made outside a test is no
route's time, as it is no test's: the first request down each of the server's code paths, and the
test process's, JIT-compiles hundreds of methods (200 to 500 ms per path measured on a BifrostQL
server, against 5 to 20 ms warm), so a fixture that sends one request of each kind before the
tests carries the start-up, and the tier's `budget` still pays it. The routes reach the caller as `<tier>-routes.jsonl`.

The credentials scan looks for every secret the run holds, in one set (`RunValues`): those its
provisioners make, and those the host holds before the run (a service's admin credentials, given on
the request). It reads each process's output as the runner kept it (bounded; all a finding can ever
quote), every file at the top of each tier's report directory, its route records, and the `*.log`
files at the top of the repository's `.tman/` (not its locks: tman holds `<alias>.lock` exclusively
while `./test` runs the runner), before the teardown deletes the run's directory. A hit fails
the run naming the place and the secret's name; the run's answer names a quoted secret as
`<name>`, never its value. A secret is matched byte for byte, so a held value is at least 12
characters of `A-Za-z0-9-._~` (none that JSON or XML escapes); a provisioner that makes another is
refused. A report's subdirectories (a Playwright trace) are not read.

**What a failed tier leaves.** A tier that ends other than `ok` or `vacuous` keeps its files in the checkout, in
`.testwalk/failed/<tier>/`, and its line ends with that path, so a stack or a screenshot needs no second run. They are all the
files of the tier's directory: `reports/`, `routes.jsonl`, and anything else written there. A driver that runs batches side by side
has a reports directory per batch; those of a batch with a failure are in `reports/<batch>/` (`b3`, or `r7` for a retry). The next
failed run of that tier replaces the folder. A passing run writes nothing and leaves an older failure's folder there, and so does a
failure that wrote no file, so go by the path on the line. `.testwalk/` ignores itself in git.

Some files are left out, and the line counts them by reason:
- a file that holds one of the run's secrets, which each file is searched for first, in subdirectories and inside zip files too;
- while the run holds a secret, a file that cannot be searched: another compressed format, an archive in a zip, or a Playwright HTML report (its data is a
  zip in base64; the `json` or `junit` reporter and the traces are searched);
- what does not fit in 100 MB a tier, a fixed limit. The reports and route records are taken first, then the rest from the smallest on.

Symbolic links are not followed. A run stopped by a signal keeps nothing of the tier it was in.
A tool that writes elsewhere, as Playwright does to `test-results`, has its files where it put them.

`bundle "<dir>" "<max>"` names a directory relative to the repository's root (an absolute path or a
`..` is refused) and is measured once the tier has exited 0, since a tier that failed is judged by
its failures: every `.js` and `.css` file under it, links not followed, each gzipped at level 6 into
a counter. A directory that is not there, or holds neither, is `unreadable`; over its max, the
finding names the sum and every file, largest first.

The runner prints one line per tier (`unit  412 tests  0.31 s  1329/s  floor 1000  wall 0.52 s  ok`),
a tier's query cost by route, and the run's line on stderr, then the result JSON on stdout, and writes `summary.json` with every
tier's numbers to the caller's reports directory (`TESTWALK_TEST_REPORTS`).

### The record of a run on another machine

Every run adds one line to [a file of runs](scheduling.md#the-runs) on the machine it ran on, which `testwalk stats` reads. A CI runner's
disk is often gone after the job. `summary.json` holds the same line as `record`, so let the job keep that file:

```yaml
- run: testwalk
  env:
    TESTWALK_TEST_REPORTS: ${{ runner.temp }}/testwalk
- if: always()
  uses: actions/upload-artifact@v4
  with:
    name: testwalk-summary
    path: ${{ runner.temp }}/testwalk/summary.json
```

Then add it to the file on your machine, whose path is in the first line of `testwalk stats`:

```sh
gh run download <run id> --name testwalk-summary --dir from-ci
jq -c .record from-ci/summary.json >> ~/.local/state/testwalk/history/<name>.runs.jsonl
```

Do it while no testwalk runs there. A run that is added twice counts once. The record holds the runner's host name, which whoever can
download the artifact can read. A job that keeps `~/.local/state/testwalk/history` in a cache keeps the file of runs with it.

### Query cost

The time lines catch an order of magnitude. A re-read, an N+1 or a batch written row by row costs
less than that on a test's small fixture, and costs it for good in production. `query-cost` on a tier
judges what each request cost the database, by count: a count has no host noise, so these findings
never re-measure and are never the host's. It takes no value, and its lines are fixed here, so a
pass means the same in every repository.

A route record carries the counts as more fields, all or none:

| field | counts |
|---|---|
| `statements` | the statements that read or wrote rows; not BEGIN, COMMIT, SET, DDL or ANALYZE |
| `write_statements` | those that wrote: INSERT, UPDATE, DELETE, MERGE, a COPY in |
| `rows_read` | the rows the reads returned, as the server reports them |
| `rows_written` | the rows the writes affected, a COPY into a staging table included |
| `repeat_reads` | the reads whose text and parameter values a read earlier in the same request already had |

`statements` less `write_statements` is the reads. `RouteRecords` is the one reader: counts that
contradict themselves (more writes than statements, rows with no statement to make them) are
`unreadable` naming the line. Only a tier that declares `query-cost` looks at them, so a project that
does not keeps writing the four keys.

The counts reach the record on the response. A warm server spans tiers and has no
`TESTWALK_TEST_ROUTES`, and only the test knows its own name, so the host answers each request with
one JSON object in the `x-testwalk-query-cost` header and the client that writes the record copies its
fields as they came: `RouteTimer` and `appFetch` do, and a project's own record writer must. The
adapters hold no list of the fields; the reader validates them.

| rule | fails when | why that line |
|---|---|---|
| no re-read | any request has `repeat_reads` over 0 | reading what the request already holds has no good reason at any size |
| round trips | two requests of one method and path that read rows 10 times apart (a request with 0 rows counts as 1) differ by at least 9 reads, and by at least a read per 100 rows gained | 9 is the least an N+1 grows over that span, one parent to ten, so a constant difference passes with no number to tune; pages of 100 rows or more are a batched read, where an N+1 with fewer children per parent than that stays over the line |
| batch writes | a request wrote at least 50 rows at under 10 rows per write statement | 50 is BifrostQL's default `bulk-batch-threshold`, under which row by row is its only path; 10 is an order of magnitude from one statement per row, where its bulk path measures 30 to 100 and a loop 1 |

The round trips rule judges reads only: a write statement per row under the threshold is correct, and
is the batch rule's. A request that read nothing (one refused before any query) is no baseline for it.

Each finding names the tier, the route, the numbers and the record's line. Every route's numbers
print on a pass too, with the read cache score (1 less `repeat_reads` over reads) and the batch score
(rows written over write statements), by route and for the tier, and reach `summary.json` as the
tier's `queryCost`:

```
api  query-cost  POST /graphql  6 requests  67 statements  14 reads  706 rows read  349 rows written  53 write statements  0 repeat reads  cache 1.00  batch 6.6
```

**What it could not judge it says.** A pass must not read as judged where nothing was. A route that read
rows but never 10 times apart is listed as not judged for round trips, and a tier in which no request
wrote 50 rows as not judged for batch writes, on the console, in the summary's `notJudged` and in the
pass's `disclosed`. A route that read nothing has nothing to disclose. A record with no counts makes
a declaring tier `unreadable` naming it, unless the tier already failed, when it is one more finding:
a bare 500 from an unhandled exception has no header, and the failed test is what to read. A whole
tier with no record, or whose requests all counted no statement (a counter watching no connection),
fails; a selection that reached none only says so, since its tests may all live elsewhere.

**Counting in a .NET host.** Npgsql's `ActivitySource` (`Npgsql`, with
`NpgsqlDataSourceBuilder.ConfigureTracing`) is the counter, read in the test host, with nothing in the
app. The enrichment callback hands over the `NpgsqlCommand`, and at `ActivityStopped` each of its
`Statements` has a correct `StatementType` and `Rows`, reads included (a reader abandoned early still
counts what the server returned). Its tags alone would not do: they give the text, but rows only for a COPY
(`db.npgsql.rows`). The request is an `AsyncLocal` set by the outermost middleware and carried on the
activity, so a count reaches its request's counter wherever the activity stops. The
callbacks apply only to a data source's connections, so BifrostQL's `new NpgsqlConnection` is replaced at
its one seam, and the replacement stays a real `NpgsqlConnection`, which its bulk path tests for:

```csharp
DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, c => new CountedPostgresDbConnFactory(c)); // before AddBifrostQL
// ...
var app = builder.Build();
app.Use(QueryCounter.CountRequest); // first, outside the exception handler and everything else
```

```csharp
using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers.BulkBatch;
using BifrostQL.Ngsql;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace TestHost;

/// <summary>One request's statements, counted at Npgsql. Test host only.</summary>
public sealed class QueryCounter
{
    public const string Header = "x-testwalk-query-cost";

    private const string CommandProperty = "testwalk.command", CounterProperty = "testwalk.counter";
    private static readonly AsyncLocal<QueryCounter?> Current = new();

    // Npgsql starts no activity for a source nobody listens to, and this is what reads a finished statement.
    private static readonly ActivityListener Listener = new()
    {
        ShouldListenTo = source => source.Name == "Npgsql",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        ActivityStopped = Finished,
    };

    private readonly ConcurrentDictionary<string, byte> _reads = new();
    private long _statements, _rowsRead, _rowsWritten, _writeStatements, _repeatReads;

    static QueryCounter() => ActivitySource.AddActivityListener(Listener);

    /// <summary>
    /// The outermost middleware. The body is held until the request is done, so a statement that ran
    /// after the first byte would have been written is still in the header. A WebSocket has no
    /// response to carry it, and makes no route record.
    /// </summary>
    public static async Task CountRequest(HttpContext context, RequestDelegate next)
    {
        if (context.WebSockets.IsWebSocketRequest)
        {
            await next(context);
            return;
        }
        var counter = Current.Value = new QueryCounter();
        var body = context.Response.Body;
        using var held = new MemoryStream();
        context.Response.Body = held;
        await next(context);
        context.Response.Body = body;
        context.Response.Headers[Header] = counter.Json();
        held.Position = 0;
        await held.CopyToAsync(body);
    }

    /// <summary>A data source whose connections say which command each activity runs and which request it belongs to.</summary>
    public static NpgsqlDataSource CountedDataSource(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.ConfigureTracing(tracing => tracing
            .ConfigureCommandEnrichmentCallback((activity, command) =>
            {
                activity.SetCustomProperty(CommandProperty, command);
                activity.SetCustomProperty(CounterProperty, Current.Value);
            })
            .ConfigureCopyOperationEnrichmentCallback((activity, _) => activity.SetCustomProperty(CounterProperty, Current.Value)));
        return builder.Build();
    }

    private string Json() => JsonSerializer.Serialize(new Dictionary<string, long>
    {
        ["statements"] = _statements,
        ["rows_read"] = _rowsRead,
        ["rows_written"] = _rowsWritten,
        ["write_statements"] = _writeStatements,
        ["repeat_reads"] = _repeatReads,
    });

    private static void Finished(Activity activity)
    {
        if (activity.GetCustomProperty(CounterProperty) is not QueryCounter counter) return;
        if (activity.GetCustomProperty(CommandProperty) is NpgsqlCommand command) counter.Count(command);
        else if (activity.GetTagItem("db.npgsql.rows") is { } rows)
            counter.CountCopy((string?)activity.GetTagItem("db.operation.name"), Convert.ToInt64(rows, CultureInfo.InvariantCulture));
    }

    private void CountCopy(string? operation, long rows)
    {
        Interlocked.Increment(ref _statements);
        if (operation == "COPY TO")
        {
            Interlocked.Add(ref _rowsRead, rows);
            return;
        }
        Interlocked.Increment(ref _writeStatements);
        Interlocked.Add(ref _rowsWritten, rows);
    }

    private void Count(NpgsqlCommand command)
    {
        var texts = StatementTexts(command);
        for (var i = 0; i < command.Statements.Count; i++)
        {
            var statement = command.Statements[i];
            switch (statement.StatementType)
            {
                case StatementType.Select or StatementType.Fetch:
                    Interlocked.Increment(ref _statements);
                    Interlocked.Add(ref _rowsRead, (long)statement.Rows);
                    if (!_reads.TryAdd(texts[i], 0)) Interlocked.Increment(ref _repeatReads);
                    break;
                case StatementType.Insert or StatementType.Update or StatementType.Delete or StatementType.Merge or StatementType.Copy:
                    Interlocked.Increment(ref _statements);
                    Interlocked.Increment(ref _writeStatements);
                    Interlocked.Add(ref _rowsWritten, (long)statement.Rows);
                    break;
                // BEGIN, COMMIT, SET, DDL and ANALYZE read and write no row of the app's.
            }
        }
    }

    // Each statement of the command with its parameters' values in place, so two asking the same
    // thing under different parameter names read as one. A command's text is one string, and its
    // statements carry none of their own by the time they have run.
    private static string[] StatementTexts(NpgsqlCommand command)
    {
        var text = command.CommandText;
        foreach (var parameter in command.Parameters.OrderByDescending(p => p.ParameterName.Length))
            text = text.Replace(
                parameter.ParameterName.StartsWith('@') ? parameter.ParameterName : "@" + parameter.ParameterName,
                $"\u001f{ValueText(parameter.Value)}\u001f", StringComparison.Ordinal);
        var statements = Split(text);
        if (statements.Count != command.Statements.Count)
            throw new InvalidOperationException($"split {statements.Count} statements where Npgsql ran {command.Statements.Count}: {command.CommandText}");
        return [.. statements];
    }

    private static string? ValueText(object? value) => value is IEnumerable items and not string
        ? string.Join('\u001e', items.Cast<object?>().Select(i => Convert.ToString(i, CultureInfo.InvariantCulture)))
        : Convert.ToString(value, CultureInfo.InvariantCulture);

    private static List<string> Split(string sql)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        var quote = '\0';
        foreach (var c in sql)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (c == ';')
            {
                if (part.ToString().Trim().Length > 0) parts.Add(part.ToString().Trim());
                part.Clear();
                continue;
            }
            part.Append(c);
        }
        if (part.ToString().Trim().Length > 0) parts.Add(part.ToString().Trim());
        return parts;
    }
}

/// <summary>Bifrost's Postgres factory with connections from a counted data source: still NpgsqlConnections, so its bulk path's binary COPY still runs.</summary>
public sealed class CountedPostgresDbConnFactory(string connectionString) : IDbConnFactory
{
    private readonly PostgresDbConnFactory _postgres = new(connectionString);
    private readonly NpgsqlDataSource _source = QueryCounter.CountedDataSource(connectionString);

    public DbConnection GetConnection() => _source.CreateConnection();
    public ISqlDialect Dialect => _postgres.Dialect;
    public ISchemaReader SchemaReader => _postgres.SchemaReader;
    public ITypeMapper TypeMapper => _postgres.TypeMapper;
    public Task<string[]> ListDatabasesAsync(CancellationToken cancellationToken = default) => _postgres.ListDatabasesAsync(cancellationToken);
    public IBulkBatchExecutor? BulkBatchExecutor => _postgres.BulkBatchExecutor;
}
```

Measured through this code on Postgres 18, BifrostQL and Npgsql 10.0.1, each row one request. The verdicts come from the real runner over `RouteTimer` and a warm server. `appFetch`
was run by hand against a server sending the header, and copied it:

| request | statements | writes | rows read | rows written | repeats | verdict |
|---|---:|---:|---:|---:|---:|---|
| `/ready` | 0 | 0 | 0 | 0 | 0 | |
| `projects(limit:1)`, first call and warm alike | 2 | 0 | 2 | 0 | 0 | |
| `projects(limit:100)` | 2 | 0 | 101 | 0 | 0 | flat: passes |
| `projects(limit:1)` with clients and tasks | 4 | 0 | 7 | 0 | 0 | |
| `projects(limit:100)` with clients and tasks | 4 | 0 | 601 | 0 | 0 | flat: passes |
| two aliases of one read | 4 | 0 | 12 | 0 | 2 | re-read: fails |
| `clients_batch`, 49 inserts | 49 | 49 | 0 | 49 | 0 | not judged as a batch |
| `clients_batch`, 50 inserts | 5 | 2 | 1 | 100 | 0 | score 50: passes |
| `clients_batch`, 100 inserts | 5 | 2 | 1 | 200 | 0 | score 100: passes |
| `clients_batch`, 50 updates | 5 | 2 | 51 | 100 | 0 | score 50: passes |
| `clients_batch`, 60 mixed | 7 | 4 | 41 | 120 | 0 | score 30: passes |
| hand-written N+1, 1 parent then 50 | 2, 51 | 0 | 5, 250 | 0 | 0 | round trips: fails |
| hand-written read 3 times | 3 | 0 | 3 | 0 | 2 | re-read: fails |
| hand-written insert loop, 60 rows | 60 | 60 | 0 | 60 | 0 | row by row: fails |
| an unhandled exception | no header | | | | | `unreadable` |

Rows written count each row the bulk path moved: its COPY into a staging table and its write from there.

**Limits, each a silent under-count or a false reading a project should know.**

- A connection that does not come from a counted data source counts nothing, and only a tier where
  everything counted nothing notices. Everything the app opens must come through it.
- `NpgsqlBatch` needs `ConfigureBatchEnrichmentCallback` as well. BifrostQL sends multi-statement commands
  and never exercised one here; a project using a batch adds it.
- A statement Npgsql tags `Select` counts as a read, so a `WITH x AS (UPDATE ...) SELECT` undercounts writes.
- Work after the response (fire and forget) and a WebSocket are not counted. A route that streams cannot
  go through the buffering middleware; it gets no header, so its record makes the tier `unreadable`
  rather than pass.
- A re-read is the same text and values anywhere in the request, so a read, a write of those rows and a
  read back counts one. BifrostQL returns what it writes and showed none.
- One route path holding documents 9 or more joined tables apart reads as growth when their rows are 10
  times apart. Give them separate paths (`/graphql/<root field>`), which is how such a project's records
  should read anyway.
- BifrostQL forces the per-row path for a table with hooks (approval, history, CDC), upserts or a state
  machine, so such a batch of 50 rows fails, and the rule has no opt-out. A project with one writes
  that batch another way; the line does not move per project.

**For a project's spec:**

> Query cost is judged at the test host by count, not time. Every tier that serves requests through the
> app declares `query-cost` in `testwalk.kdl`. The test host (never the production host) counts
> statements itself, with nothing in the app: every connection the app opens comes from an
> `NpgsqlDataSource` whose `ConfigureTracing` reads each `NpgsqlCommand`'s `Statements` as its activity stops,
> and its outermost middleware names the request those counts belong to in an `AsyncLocal`. BifrostQL opens
> its connections through its `DbConnFactoryResolver`, so a factory for that data source, still handing out
> real `NpgsqlConnection`s, is registered there before `AddBifrostQL`. Each
> response then carries the request's counts in the `x-testwalk-query-cost` header, as one JSON object of
> `statements`, `rows_read`, `rows_written`, `write_statements` and `repeat_reads`. Whatever writes a
> route record copies those fields into it: the adapter's `RouteTimer` does, and a project's own record
> writer (such as a handler recording `/graphql/<root field>`) must, or the tier is unreadable. A request
> must not repeat a read it already made; a route's reads must not grow with its rows; a request writing 50
> rows or more must average at least 10 rows per write statement. So that these are judged rather
> than listed as not judged, the tests make each list route read at least ten times the rows in one
> request that it reads in another, and write each bulk path with a batch of at least 50 rows.

### Adapters

The env contract is the interface; an adapter is a convenience that reads it, and a platform with
none is served by its runner's own JUnit output (nextest's JUnit profile, CTest's `--output-junit`,
node's `--test-reporter=junit`). `testwalk init dotnet|ts` writes the adapter's files into the
repository (`<repo>/tests/Testwalk.Testing/`, `<repo>/tests/testwalk-testing/`)
with the runner's version and a content hash in each header, and `testwalk` refuses, as usage,
an adapter whose header names other content than the files it carries, naming `init` to refresh it.
The content decides, not the version: the version carries the build's `+<sha>`, so comparing it
would stale every adapter on every redeploy, while the files change only when the adapter does. They are copied, not published: a clean host restores them with no
feed and no token, and they are tracked like the rest of the tests.

Each file's first line names the version (the Host's informational version, for the reader) and
the SHA-256 of the rest of the file, which a run compares with that of the file it would write (the
version stands only in the first line, so the rest is the same in every build). init rewrites a copy whose rest still hashes to its first line, whatever version
it names, and refuses one that does not, naming it: an edit is never overwritten, and nothing is
written until every file is known to be safe to write. Under central package management (the
nearest `Directory.Packages.props` up to the repository's root sets
`ManagePackageVersionsCentrally`), a `PackageReference` with a `Version` fails restore (NU1008) and
one with no `PackageVersion` fails it too (NU1010), so init drops the adapter project's `Version`
and adds a `PackageVersion` for `xunit.v3.extensibility.core` at the version the props give
`xunit.v3`; a props with no `xunit.v3` version is refused, naming the line to add, since a guessed
older version would, under transitive pinning, downgrade the package the tests run on.

- **.NET** (xUnit v3, whose `TestContext.Current` names the running test): `TestServices`, the env
  contract typed (the app's and the owner's connection strings, the OIDC client and users, the
  app's URL); `Oidc.TokenAsync(user)`, a direct-grant token, cached per user; `RouteTimer`, a
  `DelegatingHandler` that writes a route record per request, the host's query counts copied in;
  `AppClient`, an `HttpClient` on the
  warm server through `RouteTimer`. Its clients share one handler for its pooled connections, and
  that handler keeps no cookies and follows no redirects: each client's cookies are its own
  (`ClientCookies`, in front of the shared handler), so a session one test signs in to is never
  sent by another, and a redirect comes back to the test as the app answered it.
- **TypeScript**: `vitestConfig()` (the JUnit reporter into the tier's report directory beside the
  default one), `playwrightConfig()` (base URL the warm server, the JUnit reporter, no retries,
  `PLAYWRIGHT_BROWSERS_PATH`), `services()` (the env contract typed), `appFetch`, a `fetch` that
  writes route records, the host's query counts copied in.

Browsers: the runner points `PLAYWRIGHT_BROWSERS_PATH` at `~/.cache/testwalk/ms-playwright` for
every tier. A tier that runs Playwright declares `playwright "<dir>"`, the directory (relative to the
repository's root, no `..`) holding its project's `package.json`. Before the first tier naming a
directory, the runner reads the version that directory pins: `@playwright/test`, or the `playwright`
library a project drives browsers with itself, in its `package-lock.json`, else an exact `x.y.z` in its
`package.json` (a range pins nothing; no pin is `unreadable`). The installed `node_modules/playwright-core` must be that version, or the run is
`missing`, naming `npm ci --prefix <dir>` as the build step it lacks. That version's
`browsers.json` gives the headless shell's revision; when the store holds no
`chromium_headless_shell-<rev>/INSTALLATION_COMPLETE` (Playwright writes it last), the runner runs
`<dir>/node_modules/.bin/playwright install chromium-headless-shell` once, as a setup step with its
own line and wall clock, with `PLAYWRIGHT_SKIP_BROWSER_GC=1` so it never removes another version's
browser. It runs the project's own binary, not `npx playwright`: npx fetches the registry's latest
when the local one is absent, which would install a browser for a version the project does not run.
An install that exits non-zero, or exits 0 with no marker, is `missing`, naming the command and all
it printed, and no later tier runs. A project's own test command never installs a browser, and a
clean host needs no prior `npx playwright install`.

Builds run with the same store (`PLAYWRIGHT_BROWSERS_PATH`, and `PLAYWRIGHT_SKIP_BROWSER_GC=1`), so a
project whose own build step installs a browser fills the store every tier reads, under that store's
lock, never `~/.cache/ms-playwright`, which any other project's run on the host may hold. A build that
fails on its code (a compile error) runs once: a second run would only repeat it. One whose output names
the host (a lock another run held, a feed or host that did not answer, a full disk; or a line the build
prints itself, `testwalk-host-fault: <why>`) runs once more on the same tree, and a compiler's error
anywhere in the output makes it the code's whatever else it says. Passing then, it failed for the host, not
the change, so it passes, its line says `on the second run` and its first failure is a warning in the
summary; failing twice fails the run. tman's stop and a missing program are not run again. Both rules exist because a build step's `playwright install` can
wait minutes on another project's lock in the shared `~/.cache/ms-playwright` (470 s was seen), and
that wait is the host's, not the change's.

### Modules: isolation, selection and reach

A module map records which code each part of the project owns, which tests exercise it, and which
other modules it may refer to. testwalk uses it to find the tests a change reaches, so a change runs
those first rather than waiting behind the whole suite. The project owns its modules; testwalk owns
the mechanism.

**The map.** The test file declares the project's modules, beside its tiers, read as strictly:

```kdl
module "billing" {
  paths "src/App.Api/Features/Billing/**"            // the code it owns: globs over what git tracks
  names "App.Api.Features.Billing"                   // how other code refers to it: a namespace, an import path
  tests "tests/App.IntegrationTests/Billing/**"      // its tests, by file
  uses "rates" "projects"                            // the modules it may refer to, each a declared edge
  models "docs/specs/*/models/invoice.kdl"           // the lifecycle models whose behaviour it implements
}
```

`ModuleMap` (`Testwalk.Reports`) reads the `module` nodes as part of the test file: a module takes one name
(lower case, digits, `-`, `_`), needs `paths`, and `names`, `tests`, `uses` and `models` are optional, each
given once; an unknown node, a missing argument, a glob that does not parse, a name with whitespace, a `uses`
naming an undeclared module or the module itself, and a module declared twice are each refused with their
line, before anything runs. The map names no language: `names` are literal strings, meant to be looked for
as whole words.

**Ownership.** A path is owned by the first module, in file order, whose `paths` match it. A path in no
module is shared: it reaches no module.

**Reach.** testwalk maps each changed file to the modules it belongs to: the one owning it, and any whose
`tests` or `models` match it. It then takes those
modules and every module that reaches it through `uses`, transitively (a dependent's tests exercise what it
depends on). A listed test whose file one of those modules owns, by its `tests` or its `paths`, is
**related**, and runs in the related bucket, ahead of the rest of the suite
([scheduling.md](scheduling.md)). A map with no modules, or a change with no changed files, relates no test
through the map; the driver's own `graph` still does.

#### testwalk --reached: only what a change reaches

It needs testwalk 0.8.0.

`testwalk --reached [--base <ref>] [--tier <name>,...]` runs what a change reaches and leaves the rest out, with the
run's builds and services as always. It is for the check while you work. It does not replace the full run before a merge.

- A **driver tier** runs its tests in the buckets unknown, recent failure, near and related ([scheduling.md](scheduling.md)),
  and any test whose file neither the driver nor the history knows. A test with no history is unknown, so a first
  run on a host runs them all.
- A **models tier** runs every node of the models that the reached modules name in `models`, `statewalk run` included. A model that no
  module names runs only when everything does. The tier's `watch`, when it matches the change, runs it whole.
- A **tier with a `run`** runs whole. One with a `watch` runs only when a glob matches the change.

**Everything runs** when a changed file belongs to no module, when the test file itself changed, or when git cannot tell the change (no
git, a `--base` that is no commit, a clone without a merge base). The run names the first such file, or the reason. Give shared files that no
test depends on a module of their own (`module "docs" { paths "docs/**" "*.md" }`), so that they reach nothing else.

The run says what it left out: on each tier's line and the run's last line, as `disclosed` in a pass, and in counts.
In the result line's `tests`, each tier has `leftOutTests` or `leftOutModels`, a tier that did not run has `notRun` with the reason, and
beside the sums `reached` holds the `modules`, and `everything` with the reason when everything ran. `summary.json` has the same under
`reached`. A tier the change does not reach passes. A tier of which only a part ran is judged as a selection is.

It is refused with `fast`, `--select`, `--no-schedule`, `--no-history` and `--resume`, and keeps no notes to go on from.

### Not yet

Redis, object storage and mail capture as services (each, when a spec needs it, a per-run namespace
in the ledger); a service host other than the run's own.


## Additions

testwalk reads every node above, and these besides. A file that uses none of them runs as it would
under the original runner.

| node | where | means |
|---|---|---|
| `driver "<name>" <args>...` | tier | the tier's tests are listed, ordered and run by a built-in driver: `dotnet`, `go`, `gtest`, `ctest`, `vitest`, `playwright`, `cargo` ([driver-protocol.md](driver-protocol.md)) |
| `driver-command <argv>...` | tier | the same, by any program that speaks the driver protocol |
| `flake-retries N` | driver tier | a failed test runs again alone up to N times (0 to 5, default 1); passing then labels it a flake |
| `slots N` | driver or models tier | how many batches (a `parallel` driver's, or a models tier's models) run at once (1 to 64; default as many as fit by their measured cores and memory, else what tman allows when it is on `PATH`, else half the cores; `--slots` overrides it; [scheduling.md](scheduling.md#slots)) |
| `alone "<glob>"...` | driver tier | the groups (Go packages by import path, .NET test classes) that need the machine to themselves: nothing of the tier runs beside them (since 0.9.0; [scheduling.md](scheduling.md#what-a-batch-is-booked-with)) |
| `side-by-side "<glob>"...` | driver tier | the groups of which two parts may run at once, such as the quick and the slow tests of a Go package (since 0.9.0; the same place) |
| `batch-stall "<duration>"` | driver tier | a batch with no test's result for this long is void and its tests run again (default `"10m"`; [scheduling.md](scheduling.md#void-and-drain)) |
| `batch-target "<duration>"` | driver tier | the duration each of the driver's batches aims at, from the history's seconds per test (default `"20s"`, or longer in a long tier; `--batch-target` overrides it for every tier; [scheduling.md](scheduling.md#batches)) |
| `fail-fast` | top level | a driver tier stops after the batch holding its first failure that is not a flake (also `--fail-fast`) |
| `known-undriven "<model>"...` | top level (repeatable) | the application models that had no driver when the rule came; the list may only get shorter ([below](#what-a-model-proves)) |
| `notify "beagleterm" ["<process>"]` | top level | post each failure to BeagleTerm, and message the process when one is named ([scheduling.md](scheduling.md)) |
| `notify-command "<shell>"` | top level | run the command per failure, the event's JSON on its stdin |
| `statewalk "check"\|"tlc"\|"run" <model> <args>...` | tier (repeatable) | a `models` tier: run statewalk and join its results to the run (below); `<model>` may be a glob over one directory (`"models/*.kdl"`), one node per file it matches, and `{model}` in `<args>` is each model's name |
| `kw "check"\|"verify"\|"conform"\|"diff" <app.kw> <args>...` | tier (repeatable) | a `models` tier: run kw on a kw app (below) |
| `tlc "<module.tla>" <args>...` | tier (repeatable) | a `models` tier: run TLC on a hand-written TLA+ module (below) |
| `env "NAME" "<value>"` | tier (repeatable) | set for every process the tier runs (its command, driver, statewalk and the driver statewalk starts); takes the tier's placeholders, `{repo}` among them (`env "TMAN_BIN" "{repo}/build/tman"`); no shell expands it, so `$PWD` stays as written |
| `build <argv>...` | tier (repeatable) | built before the tier, only when the tier runs (`--tier unit` does not pay for the models tier's driver); a failure fails the tier |
| `statewalk "gen" <model> "--out" <dir>` | models tier | write the scenarios a later `run` node reads, so they are never stale; one test, `gen <model>` |
| `runner "<name>"` | tier with a `run` | what runs its tests, for testwalk to write the filters of `--select`: `dotnet`, `go`, `gtest`, `ctest`, `vitest`, `playwright`, `cargo` ([above](#what---select-takes)) |
| `tests "<glob>"...` | tier with a `runner` | the test files the tier owns; a selection of none of them leaves the tier out |
| `watch "<glob>"...` | tier | the paths that reach the tier in `testwalk fast`, and, unless it has a driver, in `testwalk --reached` |
| `fast #true` | tier (not a models tier) | `testwalk fast` runs the tier whole when its `watch` reaches the change (always, with no `watch`) |

A driver tier takes no `run`, `select` or `reports` other than `junit`; its arguments take the tier's
placeholders. The command's options (`--reached`, `--fail-fast`, `--no-schedule`, `--no-history`, `--resume`, `--base`, `--batch-target`, `--slots`, `--events`,
`--notify`, `--notify-command`) come before `--select`, which still takes the rest of the line.

stdout carries one `testwalk.event/1` JSON line per failure or flake as it happens, then the result line,
which is still the last line and the same object as before (`--events none` leaves the result alone there), plus
its counts: `"tests": {"passed": N, "failed": N, "skipped": N, "kept": N, "firstFailureSeconds": S, "lastFailureSeconds": S, "tiers": {"<tier>": {...}}}`
(`kept` of the passed were [taken over from a run that was cut short](scheduling.md#going-on-from-a-run-that-was-cut-short); the seconds run from
the start of testwalk until [a failure was told](scheduling.md#the-runs), `null` when green), and for a run with models
`"models": {"driven": N, "undriven": N, "concept": N, "list": [...]}` ([What a model proves](#what-a-model-proves)).

### The models tier

A tier of `statewalk` nodes runs [statewalk](https://github.com/standardbeagle/statewalk) on the project's
lifecycle models, and its results join the run's verdict, its history and its live stream like any tier's:

```kdl
tier "models" {
  statewalk "check" "models/order.kdl"
  statewalk "tlc" "models/order.kdl"
  statewalk "run" "models/order.kdl" "features" "--driver" "dotnet run --project Order.Driver"
}
```

A project whose models share one directory names each kind of node once, with a glob, and a model added to the
directory is checked without an edit to the file (so two branches that each add a model never touch the same line):

```kdl
tier "models" {
  statewalk "check" "models/*.kdl"
  statewalk "gen" "models/*.kdl" "--out" "{reports}/features/{model}"
  statewalk "run" "models/*.kdl" "{reports}/features/{model}" "--driver" "dotnet run --project Order.Driver"
}
```

A glob's `*` and `?` stand in the file name only, matched in the directory the test file is in (`models/*.kdl`
reaches `models/order.kdl`, never `models/old/order.kdl`). The node stands for one node per file it matches, in
ordinal order, each exactly the node that names that file: its test id is `check models/order.kdl`, so history
carries over from written-out nodes. `{model}` in the node's other words is the model's file name without its
extension (`order`), in a node that names one model too. The test file itself is never one of the models a glob matches. A glob that matches nothing is refused, as is a wildcard in
a directory name or `{model}` in the model itself.

Each node runs `statewalk <command> <args> --json` through the run's ledger, with the tier's env contract and
placeholders. `check` and `tlc` are one test each (`check <model>`, `tlc <model>`), failed by a violation, a deadlock, a
truncated exploration or a TLC finding, each named in the failure; their exports go beside the tier's reports
unless the node gives `--out`. `run` is one test per scenario (`run <model> > <scenario>`), a `not_checked`
scenario a skip; a failed one carries statewalk's expected/observed table and the shortest path to
it (from statewalk 1.10.0 on, the smallest one that still failed when it was replayed) into its finding, its live event and its JUnit failure, with a repro that runs it alone through testwalk
(`testwalk --tier models --select 'run order.kdl > <scenario>'`). Selecting a run node, or one of its scenarios,
also runs the `gen` node whose `--out` it reads. Unless the node gives `--coverage`, statewalk's coverage goes to
`.testwalk/coverage/<tier>/<model>.json` in the repository (the model file's name without `.kdl`, with `-<slot>`
added when two run nodes in the tier share a model), and the run prints that path (`models  coverage:
.testwalk/coverage/models/order.json`); `.testwalk/` ignores itself in git. A caller's `TESTWALK_TEST_REPORTS`
also receives it, as `<tier>-statewalk-coverage-<slot>.json`. A node's slot is its line, and for a node a glob expanded,
`<line>-<model>` (`12-order`), so the models one glob matched never share a file.
statewalk's exit 2 (a model or scenario that does not load) fails the tier with its message. A fault (exit 3, a
scenario `error`, a tool that could not run) is never the change's, and it ends only its own node or scenario:
the rest run, each one it kept from running is listed `NOT RUN` (and skipped, `not run: <why>`, in the JUnit),
and with no product failure the tier is `unreadable`, naming them.
`tlc` runs under `tman run` when the run is not already inside one, so the TLC container carries a live
`tman.run` label. `--select` matches the tests' ids. A models tier takes no `run`, `select`, `driver` or
`reports` other than `junit`; statewalk must be on PATH.

A `statewalk "run"` node takes either `"--driver"` for one driver or `"--binders" "<file>"` for the drivers listed together in a
binders file, not both. With `"--binder" "<name>"` beside it, it runs one of them.

#### One model at every level

This section, `"--page"` included, needs testwalk 0.8.0. In 0.7.0 a run node with `"--binders"` still needs `"--binder"`.

A run node with `"--binders"` and no `"--binder"` runs its model at each level of the application that the model names: the classes, the API
and the UI (statewalk 1.10.0 and later; an older one ends the tier as `missing`, naming the version needed). With statewalk's
[`samples/order`](https://github.com/standardbeagle/statewalk/tree/main/samples/order):

```kdl
// order.kdl
levels "classes" "api" "ui"
page "my-order" {
  starts "Order.Draft" "Order.Rejected"
  actions "Order.submit" "Order.revise" "Order.cancel"
}
```

```kdl
// binders.kdl: a driver for each level (shortened: the sample's api and ui also hand over a session and an id)
binder "classes" driver="dotnet out/Order.Driver.dll classes" { performs "Order.*"; observes "Order"; }
binder "api" driver="dotnet out/Order.Driver.dll api" { performs "Order.*"; observes "Order"; }
binder "ui" driver="dotnet out/Order.Driver.dll ui" { performs "Order.*"; observes "Order"; }
```

```kdl
// testwalk.kdl
tier "models" {
  statewalk "check" "models/order.kdl"
  statewalk "run" "models/order.kdl" "--binders" "models/binders.kdl"
}
tier "my-order" {
  named-only
  statewalk "run" "models/order.kdl" "--binders" "models/binders.kdl" "--page" "my-order"
}
```

- It needs no `gen` node: statewalk picks each level's scenarios, every move, pair and refusal for the classes and the API, and every move
  once for the UI. All levels run, lowest first, also after one that fails.
- A scenario's test has its level in its name, `run models/order.kdl > ui > <scenario>`, and so in its live event, its JUnit and its repro.
- The run says how each level went and where the product first differs from the model. What was not checked follows, by reason:

  ```
  LEVELS models models/order.kdl: classes driven (140 judged), api driven (140 judged), ui driven (25 judged); the product first differs at ui
  NOT CHECKED models models/order.kdl > ui: Order.approve o1@Draft by manager (state) and 7 more: the driver answered unsupported: the page shows a manager no approve button on this order
  ```

- The tier's services are started once, for all levels. The node starts no browser of its own: only the driver of the `ui` level does. To run the
  classes and the API where there is no browser, give each a node with `"--binder"`, and put the UI's in another tier.

`"--page" "<name>"` walks one page of the model alone, for work on that page. statewalk gets to the page through the API, or from the file `"--checkpoint"` names
(with `"--save-checkpoint"` and `"--build"`; see "Pages" in statewalk's `docs/cli.md`), and walks it through the UI. Its tests are named
`run models/order.kdl (page my-order) > <scenario>`. It counts for no level and has no coverage file, so the model still needs a node that runs its levels.

`--expect-violation` on a `check` or `tlc` node marks a model that must break: a copy with its protection taken out, kept
to show that the model can see the defect.

```kdl
tier "races" {
  statewalk "check" "models/order.kdl"
  statewalk "check" "models/unprotected/*.kdl" "--expect-violation"
  statewalk "tlc" "models/unprotected/order.kdl" "--expect-violation" "no-lost-cancel"
}
```

The node passes while statewalk reports a broken invariant, and fails once the model holds, naming the model. The word
after the flag, if there is one, names the invariant that must break, as the model spells it. Breaking only another
one then fails the node. TLC stops at the first violation it finds, so in a model that breaks several, a `tlc`
node may report another than the one named; `check` reports them all. A deadlock or a truncated exploration is never the
expected violation. A model that does not load still fails the node, and a fault is still `unreadable`.

#### What a model proves

A model that is only checked says nothing about the application: `check` and `tlc` never start it. So the tier tells three
standings apart, and gives a count of each:

| standing | which models | proves |
|---|---|---|
| **driven** | an application model of which a `statewalk "run"` node judged at least one scenario, pass or fail | the application does what the model says in the scenarios that passed, as far as the driver reaches its real code |
| **undriven** | any other application model | the model is sound, and nothing about the application |
| **concept** | a model of a design | the design is sound, and never anything about the application |

A model is the application's unless its `model` node says otherwise (`model "lease-idea" kind="concept"`, statewalk 1.9.0 and later;
an older one reports no kind, and each of its models counts as the application's). A hand-written TLA+ module is a concept too, since
nothing can drive it, and so is a model every node of the file expects to break (`--expect-violation`). A kw app's source is the application itself, and
is not counted.

**An application model that nothing drives fails its tier**, as a test named `driven <model>`:

- No `statewalk "run"` node in the whole file names it. This fails `testwalk fast` as well, so a new model fails on its first commit.
- Its run node ended and judged no scenario: the driver answers `unsupported` to all of them. The failure gives the driver's reason.
- It names its levels (judged one by one since 0.8.0), and one of them has no run node, had no scenario judged, or is `incomplete` in statewalk's report. The failure names each such level with the
  reason. A run with `"--driver"` or of one page counts for no level. Tiers that each run one level (`"--binder"`) add up.

A model whose run node is in a tier this run leaves out (a `named-only` one, or because of `--tier`, `--select` or `fast`) does not fail. It counts as undriven, with the
name of the tier that drives it. A concept model never fails for its driver. testwalk cannot see whether a driver runs the real code: one that keeps
its own copy of the states passes, and is for a concept model only.

The run prints the counts and what is missing, and the result line carries them as `models`, apart from `tests`, which counts every check:

```
UNDRIVEN models models/invoice.kdl: on known-undriven: no application code ran for it
UNBOUND models models/order.kdl: its driver has no binding for Order.archive
models: 1 driven, 1 undriven, 1 concept
```

```json
"models": { "driven": 1, "undriven": 1, "concept": 1, "list": [
  { "model": "models/idea.kdl", "standing": "concept" },
  { "model": "models/invoice.kdl", "standing": "undriven", "known": true, "why": "on known-undriven: no application code ran for it" },
  { "model": "models/order.kdl", "standing": "driven", "unbound": ["Order.archive"] } ] }
```

Since 0.8.0, a model that names its levels also has `levels`, each with its `level`, `standing`, number of scenarios `judged`, `why` and `notChecked`, and
`firstFailedLevel` when the product differs from it. `known` marks a model on the list below, `why` says why a model is undriven or fails, and `unbound` names the actions the driver answers `unsupported` to.

**Models from before this rule go on a list**, at the top level of the test file:

```kdl
known-undriven "models/invoice.kdl"
known-undriven "models/refund.kdl"
```

A listed model passes, marked: its `driven` test is skipped and its `UNDRIVEN` line says so. The list may only get shorter. testwalk compares it with
the test file at the commit the change starts from (`--base`, else the merge base with the remote's default branch, else HEAD in a repository without a remote):

- An entry that is not on the list there fails. A model git sees as renamed keeps its place.
- The first list takes only models that commit already has. A project that has emptied its list cannot start another.
- A listed model that is driven (at every level, if it names them), or is a concept, fails until its line is gone. An entry no tier has a node for is refused, as is a glob.
- When git cannot give that commit, the run is `unreadable`, never passed. A shallow clone is the usual cause: use `fetch-depth: 0` in `actions/checkout`.

To write the first list from a run (it reads the models that failed; read it before you commit it, since a model of a design belongs under `kind="concept"`):

```sh
testwalk | tail -1 | jq -r '.models.list[] | select((.why // "") | startswith("no application code ran")) | "known-undriven \"\(.model)\""'
```

#### How the models run

**Each model is a batch, and the models run side by side.** A model's nodes (its `gen`, `check`, `tlc`, `run`, in the
file's order) run in turn in one slot, so a `run` still reads what its `gen` wrote; different models run at once, as
many as the slots ([scheduling.md](scheduling.md#slots): `slots N`, `--slots`, tman's room, or the cores). A
model's slot counts as one core and 768 MB, not a driver batch's two cores and 1 GB: statewalk and its driver step
one scenario at a time. A
tier that `needs` a service (a served app, the run's database) runs its models in turn unless it names `slots`:
their drivers would drive the one product at once, and one's reset would land in another's scenario. Each model's
batch has a directory of its own, removed when it ends: `{batch.dir}` and `{batch}` (its directory and a name unique in
the run) stand in a node's arguments and the tier's `env` values, and its processes get `TMPDIR`, `TESTWALK_BATCH` and
`TESTWALK_BATCH_DIR`. A `gen` node can write its scenarios into `{batch.dir}` for the `run` beside it, and a driver
can name its database or port after `{batch}`:

```kdl
tier "models" {
  slots 4
  statewalk "gen" "models/order.kdl" "--out" "{batch.dir}/features"
  statewalk "run" "models/order.kdl" "{batch.dir}/features" "--driver" "dotnet run --project Order.Driver -- --db order-{batch}"
}
```

statewalk writes each run node's coverage beside the run's own reports, and testwalk then replaces
`.testwalk/coverage/<tier>/<model>.json` with it by a rename: two runs in one checkout never write one file at once,
and the repository's copy is always a whole file, the last finished run's.

A model's scenarios are not split across slots: a `run` node runs them in one process, which writes one coverage file for
them. To make each scenario a test of its own, which testwalk can select, order and leave out with `--resume`, serve the
model in a driver tier: `driver-command "statewalk" "serve" ...` (statewalk 1.5.0 and later).

Race models (each thread or process a machine, each atomic step an action) are driven through the real code with
pause points: see [Finding races with pause points](races.md).

#### kw nodes

A kw app's statechart is its model. `kw` nodes run kw (`kw` on PATH, or the
program `TESTWALK_KW` names) on the app's source:

```kdl
tier "models" {
  kw "check" "teams.app.kw"                       // validate: the compiler's refusals, at once
  kw "verify" "teams.app.kw" "--bound" "Room=1"   // TLC over every reachable state: each claim, and deadlock
}
tier "models-land" {
  named-only
  kw "conform" "teams.app.kw"
  kw "diff" "teams.app.kw" "--against" "gen/runtime/manifest.json" "--fail-on" "destructive-gated"
}
```

- `check` and `conform` pass on exit 0 and fail with kw's diagnostic.
- `verify` runs `kw verify --json` (under `tman run` when this run is not in one, so TLC's container belongs to a
  live run). A broken claim fails the node with the shortest op sequence that breaks it
  (`claim floorHolderIsSeatedPresenter is broken: 0. <init>; 1. takeFloor by Member#2 on MeetingEvent#1`), as
  does a reachable deadlock or a claim kw could not check. The report goes to `kw-verify-<line>.json` beside the
  tier's reports. kw's `verify-docker-unavailable`, `verify-tlc-image-missing`, `verify-tlc-failed` and
  `verify-io` are the host's, never the app's: the tier is `unreadable`.
- `diff` is a land-time check: it passes with a summary (the deploy window, entities, field, exposure,
  authorization and concurrency changes, breaking MCP changes; the whole report in `kw-diff-<line>.json`) and fails
  only on what its `--fail-on` names: `requires-drain` (that window or worse), `destructive-gated`, `exposure` (a view
  changed what it exposes), `authorization` (a new or changed authorization risk) or `mcp-breaking`.

#### tlc nodes

A concurrent protocol written by hand in TLA+ (a daemon's restart, a lock, an index under concurrent writes) runs as
a `tlc` node:

```kdl
tier "models" {
  tlc "models/tla/DaemonProtocol.tla"                                                  // DaemonProtocol.cfg
  tlc "models/tla/DaemonProtocol.tla" "--config" "models/tla/DaemonProtocol_install.cfg"
  tlc "models/tla/IndexConsistency.tla" "--config" "models/tla/as-built.cfg" "--expect-violation"
}
```

TLC runs in a container as statewalk's does (`eclipse-temurin:21-jre` and statewalk's cached `tla2tools` 1.8.0,
fetched once): the module's directory mounted read-only so modules it extends beside it are found, TLC's state on
the container's own disk, no network, no capabilities, `--rm`, and the label `tman.run=<the run>`; outside a tman
run the container is started inside one. `--config` names the config (default: the module's name, `.cfg`, beside
it), `--workers` TLC's workers (default 1), `--image` another image, `--memory` what the container may use (`2g`; default `1024m`, half of it Java's heap); every other word goes to TLC (`-deadlock`).
Each config is its own test (`tlc DaemonProtocol.tla (DaemonProtocol_install.cfg)`). A violation fails it with
its shortest trace; a spec TLC cannot parse fails it naming why; a container that never ran is `unreadable`.
`--expect-violation` marks a config that pins a known defect (an as-built model): it passes while TLC finds the
violation and fails once it no longer does, so a fix that lands is noticed and the config retired.

#### testwalk fast: the checks a change reaches

`testwalk fast` runs only what a change reaches, cheap enough for every commit:

- in a models tier, each static node (`statewalk check` and `tlc`, `kw check` and `verify`, `tlc`) with a changed
  file beside its model (the model, its config, a module it extends), or whose tier's `watch` globs match one;
- any other tier marked `fast #true`, whole, when its `watch` reaches the change, or always with no `watch`;
- everything fast when the test file itself changed, with `--all`, or when git cannot tell what changed.

`statewalk run`, `kw conform` and `kw diff` never run there, and no build runs. The change is the staged files
(`--staged`, what a pre-commit hook judges), else what differs from `--base` (default: the merge base with the
remote's default branch) plus untracked files. Named-only tiers are in reach too. A change that reaches nothing
passes at once. Without `--staged`, git cannot tell the change when `--base` names no commit, outside git, before the
first commit, and when a repository with a remote has no merge base with its default branch (a shallow clone). Every
fast check runs then, and a line on stderr says why.

`testwalk hook install` writes `.git/hooks/pre-commit` (honouring `core.hooksPath`) to run
`testwalk fast --staged --events none` from the directory holding the test file; `git commit --no-verify` skips it
once, `testwalk hook uninstall` removes it. A hook testwalk did not write is left alone: install prints the line to
add to it instead.

#### testwalk init models

`testwalk init models [dotnet|ts|go|cpp|rust|python|kw] [--name <entity>] [--seams]` writes a starter lifecycle model in
`models/<entity>.kdl` (default `item`), `models/README.md`, a statewalk driver skeleton in `models/driver/`, and a
`models` tier: `check`, `tlc` (commented out when docker is not on `PATH`), `gen`, and `run` with the driver.
`--seams` adds [pause points](races.md) for Go (`internal/seams`), Node, Python, Rust and C++ (`models/seams`), with a test that fails
when a normal build holds one. .NET has them in the package `Statewalk.Seams`. Name the language when testwalk would have to guess it.

If you omit the language, testwalk picks the driver from the project files in the current directory. .NET (using
`Statewalk.DriverKit`), Node, Go, and Rust each get their own driver. The Python, Node and Go drivers come with a kit beside
them (`statewalk_io.py`, `.mjs`, `.go`), a file of yours to change: it speaks statewalk's protocol, and has a wait helper and a test clock.
A driver that was there before is kept, and gets no kit. Python (`pyproject.toml`, `setup.py`, `manage.py`,
`requirements.txt`) and C++ get the Python driver, which drives the product from outside; so does a directory whose only
project file is `pom.xml`, `build.gradle`, `build.gradle.kts`, `Gemfile`, `composer.json`, `mix.exs`, or `Package.swift`.
Pass `python` to get the Python driver anywhere. A kw app gets `kw check` and `kw verify` lines and a named-only
`models-land` tier instead.

Existing model and driver files are kept. The new tier is added to the test file, or printed for you to merge if a
`models` tier is already there. Each skeleton action returns `unsupported` until you write it, so statewalk reports it as
not checked. The tier fails with the driver's reason until the driver reaches your product ([What a model proves](#what-a-model-proves)). Starter projects per stack are in
`templates/`.

## Migrating from worktrack

testwalk began as worktrack's test runner, under that tool's names, and still accepts them while projects and hosts
move: a `worktrack-test.kdl` is read when there is no `testwalk.kdl`; every `TESTWALK_*` variable a run hands a
process is handed as `WORKTRACK_*` too, and one testwalk reads (`TESTWALK_TEST_REPORTS`,
`TESTWALK_TEST_SERVICES_PREFIX`, `TESTWALK_KEEP_OUTPUT`) is read under its `WORKTRACK_*` name when unset; a host's
`~/.config/worktrack2/test-services.kdl` (and its `worktrack2-test-*` containers) stays the host's services file when
there is no `~/.config/testwalk/test-services.kdl`, and `services up` keeps both up to date; ledgers under
`~/.local/state/worktrack2/test-runs` are reaped beside testwalk's; the Playwright store under
`~/.cache/worktrack2/ms-playwright` is kept when it is the one there; a test host's `x-worktrack-query-cost` header is
read as `x-testwalk-query-cost`; and an adapter copy in `tests/Worktrack.Testing` or `tests/worktrack-testing` stays
current (`testwalk init` writes `tests/Testwalk.Testing` and `tests/testwalk-testing`).
