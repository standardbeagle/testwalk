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

The tools land in `~/.dotnet/tools` (`%USERPROFILE%\.dotnet\tools` on Windows). To update:

```sh
dotnet tool update -g Testwalk
dotnet tool update -g Statewalk
```

## Where it runs

`testwalk` runs test tiers on Linux, macOS and Windows. On each it ends every process a run started: when the run ends, when
you stop it, and after it was killed (on Windows at once, on Linux and macOS when the next run or `testwalk reap` starts).

Three things differ:

- `postgres` and `keycloak` services run on Linux only.
- Only on Linux can testwalk measure how busy the processor was. On macOS and Windows a tier that misses a
  [time limit](/testwalk/concepts/tiers/) gets a warning and does not fail for it.
- macOS hides the environment of the programs it comes with, such as `/bin/sleep`. If your tests start one of those in a session
  of its own and its parent ends, testwalk cannot tell that it belongs to the run and leaves it running.

## What it needs

| for | you need |
|---|---|
| installing the tools | the [.NET 10 SDK](https://dotnet.microsoft.com/download) |
| test tiers | git, and on Linux `setsid` from util-linux |
| a driver tier | that language's toolchain: `dotnet`, `go`, CMake and `ctest`, `node`, `cargo` |
| checking a model | [statewalk](https://github.com/standardbeagle/statewalk) on `PATH` |
| driving your app with a model | what the driver is written in, such as `python3` or `node` |
| `tlc` nodes | a working docker |
| `postgres` and `keycloak` services | Linux and a working docker |

`statewalk check` does not need docker and explores the same states as `statewalk tlc`. When docker is not on `PATH`,
`testwalk init models` leaves the `tlc` line commented out.

If a tool like `statewalk`, `setsid`, `docker`, `python3`, `node`, or `go` is missing from `PATH`, testwalk tells you
which one and how to install it.

testwalk runs fine on its own. When it runs inside [tman](https://github.com/standardbeagle/tman), the
containers it starts carry the tman run's label, so tman removes them if the run dies.

Next: run the sample app in the [quick start](/testwalk/start/quick-start/).
