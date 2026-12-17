---
title: 'Examples: what models found in our own tools'
description: Lifecycle and race models run with testwalk and statewalk against lci-cpp, agnt, tman and BeagleTerm, with the public pull requests for each model and fix.
---

Before testwalk was public we wrote models for our own projects and ran them with testwalk and statewalk. This page
lists what came of it. Each public entry links the pull request with the model and the pull requests with the fixes,
so you can read the model, the adapter and the failing scenario yourself.

## lci-cpp, a C++ code indexer

Three statewalk models (server lifecycle, index freshness with and without a file watcher), a hand-written TLA+ module
of the index under concurrent clients, and a Python adapter over lci's CLI and HTTP API:
[lci-cpp#15](https://github.com/standardbeagle/lci-cpp/pull/15). Each finding was reproduced against a real server.

| finding | what happened | fix |
|---|---|---|
| F1 | With watch mode on, an edit made during the startup index build was never applied. | [#18](https://github.com/standardbeagle/lci-cpp/pull/18) |
| F2 | A search during a reindex found text in no file: the content store was published before the other stores. | [#17](https://github.com/standardbeagle/lci-cpp/pull/17) |
| F3 | A search during `/reindex` crashed the server (SIGSEGV): `handle_search` held a raw `SearchEngine*` that the reindex thread freed. Found by replaying a TLC trace against the real server. | [#17](https://github.com/standardbeagle/lci-cpp/pull/17) |
| F4 | `lci status` exited 1 (HTTP 503) while the server was indexing. | [#19](https://github.com/standardbeagle/lci-cpp/pull/19) |
| F5 | A second `lci server --daemon` for a served root reported success and removed the live server's socket. | [#19](https://github.com/standardbeagle/lci-cpp/pull/19) |
| F6 | A query that found the server still indexing failed with 503. | [#19](https://github.com/standardbeagle/lci-cpp/pull/19) |

A seventh bug came from the regression test written for F3. One intermittent mismatch in the models is still open.

## agnt, a Go dev proxy

Statewalk models of the reverse proxy, chaos rules and mock services, TLA+ for the daemon protocol with five design
configurations, and a Go adapter: [agnt#13](https://github.com/standardbeagle/agnt/pull/13).

- **A daemon restart or crash lost every proxy, and the client was not told.** 28 of 141 generated proxy scenarios
  failed; the shortest path was `start p1 → restart d`. Fixed in [agnt#19](https://github.com/standardbeagle/agnt/pull/19).
- **A mock outlived the client that started it, and the end of one session stopped mocks another client used.**
  22 generated mocks scenarios failed.
- **MCP `proxy status` never reported `running`.** Found while writing the adapter, not by a scenario.

## tman, a process runner

[tman#50](https://github.com/standardbeagle/tman/pull/50) (merged) adds race models of tman processes writing the
same run record, driven through real tman processes held at pause points. A run killed on request should end with
exit 75; when a background sweep read the record before the run's own process wrote "killed" and exited, the sweep
then saved its stale copy and the run ended with 130. The pause points are compiled only into a test build, and a
unit test checks that the release build contains none. The [film](/testwalk/start/tutorial/) shows this race driven
against tman with and without the fix.

## BeagleTerm, a terminal and agent fleet manager

[beagle-term#411](https://github.com/standardbeagle/beagle-term/pull/411), an open pull request, fixes seven races in
the fleet manager, for example a late poll overwriting a fresher one. Code review found them. Each has a model; on
`main` with only the pause points added, the driven scenarios fail on the interleaving the model names, and with the
fix they pass.

## A private web app

A member restore rule that was wrong on 8 paths. The [members sample](/testwalk/start/tutorial/) reproduces it.

## Samples you can run

| sample | what it shows |
|---|---|
| [`samples/members`](https://github.com/standardbeagle/testwalk/tree/main/samples/members) | The restore bug: a 50-line model, a Python adapter, 246 scenarios, 42 failing. [Tutorial](/testwalk/start/tutorial/) |
| [`samples/models`](https://github.com/standardbeagle/testwalk/tree/main/samples/models) | A minimal statewalk model and adapter |
| [`samples/tla`](https://github.com/standardbeagle/testwalk/tree/main/samples/tla) | TLC on a hand-written TLA+ mutex, with an unguarded configuration expected to fail. [TLC](/testwalk/models/tlc/) |
| [`templates/`](https://github.com/standardbeagle/testwalk/tree/main/templates) | Starter projects for .NET with React, Go, C++ and kw, each with a lifecycle model and an adapter |
