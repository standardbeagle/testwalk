---
title: Install
description: Install testwalk as a .NET global tool, where it runs, and what each tier needs beside it.
---

testwalk is a .NET global tool on nuget.org. For the models tier, also install
[statewalk](https://github.com/standardbeagle/statewalk), the model checker:

```sh
dotnet tool install -g Testwalk
dotnet tool install -g Statewalk                           # the model checker, for the models tier
export PATH="$PATH:$HOME/.dotnet/tools"                    # if your shell cannot find them
testwalk --version
```

The tools land in `~/.dotnet/tools`. To update, run `dotnet tool update -g Testwalk` (and `Statewalk`).

## Where it runs

`testwalk` runs test tiers on Linux. On Windows, run it inside WSL2 (`wsl --install` sets it up). On a Mac, run it
in a Linux container or virtual machine.

`testwalk init models` and [statewalk](https://github.com/standardbeagle/statewalk) itself (`statewalk check` and
`statewalk run --driver`) already work directly on macOS and Windows.

## What it needs

| for | you need |
|---|---|
| testwalk itself | the .NET 10 runtime, git, util-linux `setsid` |
| a driver tier | that language's toolchain: `dotnet`, `go`, CMake and `ctest`, `node`, `cargo` |
| the models tier | [statewalk](https://github.com/standardbeagle/statewalk) on `PATH` (and `python3` if you use the Python driver) |
| `tlc` nodes, `postgres`, and `keycloak` services | docker |

Docker is only needed for `tlc` nodes and per-run services. Without Docker, `statewalk check` still explores the
same states, and `testwalk init models` leaves the `tlc` line as a comment.

If a program such as `statewalk`, `setsid`, `docker`, `python3`, `node` or `go` is not on `PATH`, testwalk names it and
the step that installs it.

testwalk runs fine on its own. When it runs inside [tman](https://github.com/standardbeagle/tman), the
containers it starts carry the tman run's label, so tman removes them if the run dies.

Next: run the sample app in the [quick start](/testwalk/start/quick-start/).
