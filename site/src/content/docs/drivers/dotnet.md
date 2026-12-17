---
title: .NET
description: Run xUnit, NUnit or MSTest projects through testwalk's dotnet driver, on Microsoft.Testing.Platform or VSTest.
---

```kdl
tier "unit" {
  driver "dotnet" "tests/App.UnitTests"
}
```

The argument is the test project (a `.csproj`, its directory, or a solution). Anything after it is passed to
`dotnet test`.

How it works:

- **Lists** with `dotnet test --list-tests`, which also builds the project.
- **Runs** each batch with `--no-build`, filtered to the batch: `--filter-method` on Microsoft.Testing.Platform,
  `--filter FullyQualifiedName=` on VSTest. testwalk picks the platform from `global.json`'s `test.runner`.
- **Streams** each result from `dotnet test`'s own per-test lines as they print, so a failure is reported while
  the rest of the batch is still running.
- **Relates** tests to a change by the namespace graph of the repository's C#: a changed file's namespaces reach
  the test namespaces nearest them.

A test's id is its display name, `Namespace.Class.Method`. Select one with `testwalk --select App.Tests.CartTests`.

For xUnit v3 on Microsoft.Testing.Platform, the repository's `global.json` carries:

```json
{ "test": { "runner": "Microsoft.Testing.Platform" } }
```

## Tests that need a database or the app

Declare the services and `needs` them. testwalk makes a fresh database, roles and realm for the run and
passes them in the environment (`WORKTRACK_TEST_PG_APP_URL`, `WORKTRACK_TEST_APP_URL` and the rest):

```kdl
postgres "18" {
  migrate "dotnet" "src/App/bin/Release/net10.0/App.dll" "migrate"
  app-role "app"
}
tier "integration" {
  needs "postgres"
  driver "dotnet" "tests/App.IntegrationTests"
}
```

`testwalk init dotnet` writes a small adapter into the repository that reads those variables. See
[testwalk.kdl](/testwalk/reference/config/) for services and the env contract.
