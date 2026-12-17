---
title: Vitest and Playwright
description: Run Vitest unit tests and Playwright end-to-end tests through testwalk's JavaScript drivers.
---

```kdl
serve "node" "server.js" {
  env "PORT" "{app.port}"
  ready "/health"
  ready-every "50ms"
  stop-grace "5s"
}
setup-budget "20s"

tier "web" {
  driver "vitest" "web"
}
tier "e2e" {
  needs "serve"
  driver "playwright" "e2e"
}
```

The argument is the project directory (where its config and `node_modules` are), relative to the repository.
Anything after it is passed to the tool.

| | Vitest | Playwright |
|---|---|---|
| lists with | `vitest list --json` | `playwright test --list --reporter=json` |
| runs with | `vitest run` and testwalk's reporter | `playwright test` and testwalk's reporter |
| relates by | relative imports | relative imports |

testwalk adds its own reporter for the run, so each test's result reaches it the moment the tool knows it. The
reporter lives in the tier's report directory; your config does not change.

The `serve` node starts your app on a free port for the run and stops it after. A tier that `needs "serve"`
gets its URL in `WORKTRACK_TEST_APP_URL`; point Playwright's `baseURL` at it.

`testwalk init ts` writes a small TypeScript adapter into the repository with typed accessors for those
variables.
