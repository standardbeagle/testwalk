#!/bin/bash
# Runs the members sample for real and keeps everything the film shows: capture/*.
#   site/demo/film/capture.sh        needs testwalk, statewalk, python3 and git on PATH
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); sample=$(cd "$here/../../../samples/members" && pwd)
out=$here/capture; work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
rm -rf "$out"; mkdir -p "$out"; cp -r "$sample" "$work/members"; cd "$work/members"; rm -rf out __pycache__
rec() { python3 "$here/record.py" "$out/$1.json" "$2"; }

node "$here/story.mjs" "$work/members" "$out"
rec unit 'python3 -m unittest test_app'
rec check 'statewalk check members.kdl'
cp out/members/members.mmd "$out/members.mmd"
rec run 'testwalk --no-history --events none > result.json'
cp result.json "$out/result.json"

# The same run once more with every request and reply kept.
cp testwalk.kdl plain.kdl
sed -i "s#python3 driver.py#python3 $here/tap.py $out/trace.jsonl python3 driver.py#" testwalk.kdl
testwalk --no-history --events none --tier models > /dev/null 2>&1 || true
mv plain.kdl testwalk.kdl; cp -r out/features "$out/features"

# The fix the README gives, then the run again.
python3 - <<'PY'
bug = '            # A restored member gets their seat back.\n            m["status"] = "active"\n'
app = open("app.py").read(); assert bug in app
open("app.py", "w").write(app.replace(bug, '            # Back to what they were: active only if they ever signed in.\n            m["status"] = "active" if m["signed_in"] else "invited"\n'))
PY
rec fixed 'testwalk --no-history --events none > result.json'
for f in unit check run fixed; do python3 -c "import json,sys; d=json.load(open('$out/$f.json')); print('$f', 'exit', d['exit'], d['seconds'], 's')"; done
wc -l "$out/trace.jsonl"
