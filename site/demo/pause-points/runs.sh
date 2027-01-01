#!/usr/bin/env bash
# The runs behind the film, on copies of samples/cancel-race:   runs.sh <folder for the recordings>
# Side by side, each in a copy of its own: testwalk as the sample ships and then its models tier four times more; testwalk with
# the one-line fix; and the plain concurrent test, many times over, in one process and in a new process each time.
# Needs testwalk, statewalk, the .NET 10 SDK, and docker for TLC. Uses about 4 cores for under a minute.
set -euo pipefail
mkdir -p "$1"; out=$(cd "$1" && pwd); here=$(cd "$(dirname "$0")" && pwd); sample=$(cd "$here/../../../samples/cancel-race" && pwd)
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
export TESTWALK_CHECKS=off DOTNET_CLI_TELEMETRY_OPTOUT=1
rec() { python3 "$here/../film/record.py" "$out/$1.json" "$2"; }
git -C "$sample" log -1 --format=%H -- . > "$out/commit"
{ testwalk --version; statewalk --version; (cd "$sample" && dotnet --version); } > "$out/versions"

shipped() { cp -r "$sample" "$work/shipped"; cd "$work/shipped"; rec testwalk testwalk; for n in 1 2 3 4; do rec "again-$n" "testwalk --tier models"; done; }
fixed() { cp -r "$sample" "$work/fixed"; cd "$work/fixed"; patch -s -p1 -i "$here/fix.diff"; rec fixed testwalk; }
plain() {
	cp -r "$sample" "$work/plain"; cd "$work/plain"; mkdir Plain; cp "$here/Plain.cs" Plain/Program.cs
	cat > Plain/Plain.csproj <<-'X'
		<Project Sdk="Microsoft.NET.Sdk">
		  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
		  <ItemGroup><ProjectReference Include="../Jobs/Jobs.csproj" /></ItemGroup>
		</Project>
	X
	dotnet build Plain -c Release -v:q -nologo
	local run=Plain/bin/Release/net10.0/Plain
	for n in 1 2 3; do rec "plain-$n" "$run 100000"; done
	rec plain-once "for i in \$(seq 60); do $run 1; done"  # as a unit test runs: once, in a new process
}
pids=(); for job in shipped fixed plain; do ( "$job" ) > "$out/$job.log" 2>&1 & pids+=($!); done
ok=1; for p in "${pids[@]}"; do wait "$p" || ok=0; done
[ $ok = 1 ] || { tail -n 20 "$out"/*.log >&2; exit 1; }
