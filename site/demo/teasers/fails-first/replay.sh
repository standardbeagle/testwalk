#!/usr/bin/env bash
# One case of replays.json again:   replay.sh <broken commit> <runs of testwalk> <runs of go test>
# Seconds until the first of the case's tests is told as failed, with testwalk and with go test as agnt's CI runs it. Each run
# is stopped there. testwalk first runs the last green commit to the end, for the history a CI cache would hold. Needs git, go,
# python3 and testwalk. About half an hour for one case: agnt's suite takes 13 minutes. Use a container: the suite starts servers.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); broken=${1:?usage: replay.sh <broken commit> <runs of testwalk> <runs of go test>}; tw=${2:-3}; go=${3:-2}
read -r green tests < <(python3 -c 'import json,sys
r=[x for x in json.load(open(sys.argv[1]))["replays"] if x["broken"]==sys.argv[2]] or sys.exit("no such case in replays.json")
print(r[0]["lastGreen"], ",".join(r[0]["tests"]))' "$here/replays.json" "$broken")
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
GOCACHE=$(go env GOCACHE); GOMODCACHE=$(go env GOMODCACHE); mkdir "$work/home"
# testwalk keeps its history under the home folder: a home of its own leaves yours alone
export GOCACHE GOMODCACHE TESTWALK_CHECKS=off HOME=$work/home; state=$HOME/.local/state/testwalk
git clone -q https://github.com/standardbeagle/agnt "$work/agnt"; cd "$work/agnt"
at() { git checkout -q --detach "$1"; printf 'tier "unit" {\n  driver "go" "./..."\n}\n' > testwalk.kdl; go test -count=1 -run XXX ./... > /dev/null 2>&1 || true; }
at "$green"; testwalk --tier unit --base "$green" > "$work/green.log" 2>&1 || { tail -5 "$work/green.log"; echo "the last green commit did not pass here"; exit 1; }
cp -r "$state" "$work/history"; at "$broken"
for i in $(seq "$tw"); do
	rm -rf -- "$state"; cp -r "$work/history" "$state"
	python3 "$here/first.py" "testwalk $i" "$tests" testwalk --tier unit --base "$green"
done
for i in $(seq "$go"); do python3 "$here/first.py" "go test $i" "$tests" go test -p 1 -count=1 ./...; done
