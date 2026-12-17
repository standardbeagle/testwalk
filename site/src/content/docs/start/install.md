---
title: Install
description: Install testwalk as a .NET global tool, and what each tier needs beside it.
---

testwalk is a .NET global tool. It runs on Linux.

```sh
dotnet tool install -g Testwalk
testwalk --version
```

Update with `dotnet tool update -g Testwalk`. The tool lands in `~/.dotnet/tools`; put that on `PATH` if
`dotnet` has not already.

## What it needs

| for | you need |
|---|---|
| testwalk itself | the .NET 10 runtime, git, util-linux `setsid` |
| a driver tier | that language's toolchain: `dotnet`, `go`, CMake and `ctest`, `node`, `cargo` |
| the models tier | [statewalk](https://github.com/standardbeagle/statewalk) on `PATH` (`dotnet tool install -g Statewalk`), and docker for `tlc` |
| `postgres` and `keycloak` services | docker |

testwalk runs fine on its own. When it runs inside [tman](https://github.com/standardbeagle/tman), the
containers it starts carry the tman run's label, so tman removes them if the run dies.

## From source

```sh
git clone https://github.com/standardbeagle/testwalk
cd testwalk
dotnet pack src/Testwalk -c Release -o ./nupkg
dotnet tool install -g Testwalk --add-source ./nupkg
```
