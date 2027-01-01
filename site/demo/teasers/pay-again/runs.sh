#!/usr/bin/env bash
# The runs behind the film, on samples/checkout-retry:   runs.sh <folder for the recordings>
# testwalk's run as the sample ships, and the same run with the one-line fix in a copy. Needs docker: TLC runs in a container.
set -euo pipefail
out=$(cd "$1" && pwd); demo=$(cd "$(dirname "$0")/../.." && pwd); sample=$demo/../../samples/checkout-retry
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
cp -r "$sample" "$work/checkout-retry"; cd "$work/checkout-retry"
export TESTWALK_CHECKS=off
rec() { python3 "$demo/film/record.py" "$out/$1.json" "$2"; }
rec testwalk testwalk
patch -s -p1 -i "$demo/teasers/pay-again/fix.diff"
rec fixed testwalk
