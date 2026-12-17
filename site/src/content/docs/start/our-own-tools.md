---
title: Found in our own tools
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
  failed.
- **Mocks belonged to the wrong session**: an `agnt mcp` outside `agnt run` attached to another session in the same
  directory, so the mocks its agent started belonged to that session. Found by generated scenarios.
- **MCP `proxy status` never reported `running`.** Found while writing the adapter, not by a scenario.

All three are fixed in [agnt#19](https://github.com/standardbeagle/agnt/pull/19): proxy scenarios went from 113 of
141 passing to 141 of 141. [agnt#18](https://github.com/standardbeagle/agnt/pull/18), a Postmark mock that accepted
a wrong GUID, is a separate fix and was not a model finding.

## tman, a process runner

[tman#50](https://github.com/standardbeagle/tman/pull/50) (merged) adds race models of tman processes writing the
same run record, driven through real tman processes held at pause points. A run killed on request should end with
exit 75; when a background sweep read the record before the run's own process wrote "killed" and exited, the sweep
then saved its stale copy and the run ended with 130. It first showed when 4 of the 93 scenarios of tman's lifecycle
model failed once on a busy machine; the race models then pinned down the order of steps that causes it, and four
unit tests that force that order fail on the code before the fix. The pause points are compiled only into a test
build: a unit test checks that the ordinary build has none, and CI checks the published binary. The [film](/testwalk/start/tutorial/) shows this race driven
against tman with and without the fix, and [Finding races with pause points](/testwalk/models/races/) shows how to
model and drive races like it.

## BeagleTerm, a terminal and agent fleet manager

[beagle-term#411](https://github.com/standardbeagle/beagle-term/pull/411), an open pull request, fixes seven races in
the fleet manager, for example a late poll overwriting a fresher one. Code review found them. Each fix has a model.
Five of the models are driven against the real handlers through pause points: on `main` with only the pause points
added, their scenarios fail on the interleaving each model names, and with the fixes they pass. The other fixes have
unit tests that fail before the fix.

## A private web app

A member restore rule that was wrong on 8 paths. The [members sample](/testwalk/start/tutorial/) reproduces it.
