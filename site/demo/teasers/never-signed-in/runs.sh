#!/usr/bin/env bash
# The runs behind the film, on samples/members:   runs.sh <folder for the recordings>
# The unit tests, testwalk's run, the walk in the order it went, and that walk again with the one-line fix in a copy of the app.
set -euo pipefail
out=$(cd "$1" && pwd); demo=$(cd "$(dirname "$0")/../.." && pwd); sample=$demo/../../samples/members
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
cp -r "$sample" "$work/members"; cd "$work/members"
export TESTWALK_CHECKS=off
rec() { python3 "$demo/film/record.py" "$out/$1.json" "$2"; }
walk='port=$(python3 -c "import socket; s=socket.socket(); s.bind((\"127.0.0.1\",0)); print(s.getsockname()[1])"); python3 app.py --port $port & trap "kill $!" EXIT; until curl -fs "http://127.0.0.1:$port/health" >/dev/null; do sleep .1; done; MEMBERS_URL=http://127.0.0.1:$port statewalk run members.kdl out/features --driver "python3 driver.py" --refusals'
rec unit 'python3 -m unittest -v test_app'
rec testwalk testwalk
rec walk "$walk"
patch -s app.py "$demo/teasers/never-signed-in/fix.diff"
rec fixed-walk "$walk"
rec fixed testwalk
