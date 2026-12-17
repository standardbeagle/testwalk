---
title: GoogleTest and CTest
description: Run C and C++ tests through testwalk's gtest and ctest drivers.
---

testwalk does not build C++. Build first (a `build` node, or your own step), then point a driver at the result.

## GoogleTest

```kdl
build "cmake" "--build" "build"
tier "unit" {
  driver "gtest" "build/tests/unit_tests" "--compile-commands" "build/compile_commands.json"
}
```

The arguments are test binaries, relative to the repository. `--compile-commands` names the compilation database
(default `build/compile_commands.json` when it exists).

- **Lists** with `--gtest_list_tests`, plus its JSON output for each test's source file.
- **Runs** with `--gtest_filter=Suite.A:Suite.B`, reading `[       OK ]` and `[  FAILED  ]` lines as they print.
- **Relates** by includes: a test is reached by any changed file its source includes, directly or through local
  headers, resolved with the include paths in `compile_commands.json`.

A test's id is `Suite.Test`, or `<binary>:Suite.Test` when two binaries hold the same name. Configure with
`-DCMAKE_EXPORT_COMPILE_COMMANDS=ON` to get the database.

## CTest

```kdl
tier "ctest" {
  driver "ctest" "build"
}
```

The argument is the build directory (default `build`), then any `ctest` flags. It lists with
`ctest --show-only=json-v1` and runs with `ctest -R '^(a|b)$' --output-on-failure`. CTest has no include graph,
so related-test ordering does not apply; history-based ordering still does.
