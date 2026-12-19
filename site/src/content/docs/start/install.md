---
title: Install
description: Install testwalk as a .NET global tool, and what each tier needs beside it.
---

testwalk is a .NET global tool on nuget.org. It runs on Linux. The models tier also needs
[statewalk](https://github.com/standardbeagle/statewalk), the model checker:

```sh
dotnet tool install -g Testwalk
dotnet tool install -g Statewalk                           # the model checker, for the models tier
export PATH="$PATH:$HOME/.dotnet/tools"                    # if your shell cannot find them
testwalk --version
```

The tools land in `~/.dotnet/tools`. To update, run `dotnet tool update -g Testwalk` (and `Statewalk`).

## What it needs

| for | you need |
|---|---|
| testwalk itself | the .NET 10 runtime, git, util-linux `setsid` |
| a driver tier | that language's toolchain: `dotnet`, `go`, CMake and `ctest`, `node`, `cargo` |
| the models tier | [statewalk](https://github.com/standardbeagle/statewalk) on `PATH`, and docker for `tlc` |
| `postgres` and `keycloak` services | docker |

testwalk runs fine on its own. When it runs inside [tman](https://github.com/standardbeagle/tman), the
containers it starts carry the tman run's label, so tman removes them if the run dies.
