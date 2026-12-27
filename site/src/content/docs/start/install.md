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

The tools land in `~/.dotnet/tools` (`%USERPROFILE%\.dotnet\tools` on Windows). With WSL2, install them inside WSL2. To update:

```sh
dotnet tool update -g Testwalk
dotnet tool update -g Statewalk
```

## Where it runs

`testwalk` runs test tiers on Linux. On Windows, run it inside WSL2 (`wsl --install` sets it up). On a Mac, run it
in a Linux container or virtual machine.

On macOS and Windows you can run `testwalk init models`, `statewalk check` and `statewalk run --driver` directly.

## What it needs

| for | you need |
|---|---|
| installing the tools | the [.NET 10 SDK](https://dotnet.microsoft.com/download) |
| test tiers | Linux, git, `setsid` from util-linux |
| a driver tier | that language's toolchain: `dotnet`, `go`, CMake and `ctest`, `node`, `cargo` |
| checking a model | [statewalk](https://github.com/standardbeagle/statewalk) on `PATH` |
| driving your app with a model | what the driver is written in, such as `python3` or `node` |
| `tlc` nodes, `postgres` and `keycloak` services | a working docker |

`statewalk check` does not need docker and explores the same states as `statewalk tlc`. When docker is not on `PATH`,
`testwalk init models` leaves the `tlc` line commented out.

If a tool like `statewalk`, `setsid`, `docker`, `python3`, `node`, or `go` is missing from `PATH`, testwalk tells you
which one and how to install it.

testwalk runs fine on its own. When it runs inside [tman](https://github.com/standardbeagle/tman), the
containers it starts carry the tman run's label, so tman removes them if the run dies.

Next: run the sample app in the [quick start](/testwalk/start/quick-start/).
