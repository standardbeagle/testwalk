#!/usr/bin/env bash
# The film shows replays that take about an hour, so they are kept in replays.json and not made again for each take. replay.sh makes one again.
set -euo pipefail
cp "$(dirname "$0")/replays.json" "$1/replays.json"
