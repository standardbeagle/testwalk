---
title: Install
description: Install testwalk as a .NET global tool, and what each tier needs beside it.
---

testwalk is a .NET global tool. It runs on Linux. The packages are not on nuget.org yet, so build it, and
[statewalk](https://github.com/standardbeagle/statewalk) for the models tier, from source:

```sh
git clone https://github.com/standardbeagle/statewalk      # the model checker testwalk runs
git clone https://github.com/standardbeagle/testwalk
dotnet pack statewalk/src/Statewalk -c Release -o nupkg
dotnet pack testwalk/src/Testwalk -c Release -o nupkg
dotnet tool install -g Statewalk --add-source ./nupkg
dotnet tool install -g Testwalk --add-source ./nupkg
export PATH="$PATH:$HOME/.dotnet/tools"                    # if your shell cannot find them
testwalk --version
```

The tools land in `~/.dotnet/tools`. To update, pull, pack again and run `dotnet tool update` with the same
`--add-source`.

## What it needs

| for | you need |
|---|---|
| testwalk itself | the .NET 10 runtime, git, util-linux `setsid` |
| a driver tier | that language's toolchain: `dotnet`, `go`, CMake and `ctest`, `node`, `cargo` |
| the models tier | [statewalk](https://github.com/standardbeagle/statewalk) on `PATH`, and docker for `tlc` |
| `postgres` and `keycloak` services | docker |

testwalk runs fine on its own. When it runs inside [tman](https://github.com/standardbeagle/tman), the
containers it starts carry the tman run's label, so tman removes them if the run dies.
