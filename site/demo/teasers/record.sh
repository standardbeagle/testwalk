#!/usr/bin/env bash
# Records and cuts one teaser in one format:   record.sh <teaser> <wide|tall> [engine flags]
# Runs the sample first and stops when the run no longer gives a figure the script says. Needs testwalk, statewalk, python3,
# ffmpeg and node. AGNT_ENGINE_DIR is a checkout of agnt/site/screenshots with playwright installed. The voice comes from
# out/voice (voice.mjs makes it), so that no key has to reach the machine that records.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); teaser=${1:?usage: record.sh <teaser> <wide|tall> [engine flags]}; format=${2:?wide or tall}; shift 2
engine=${AGNT_ENGINE_DIR:?a checkout of agnt/site/screenshots with playwright installed}
mkdir -p "$here/out/$teaser"
[ -n "${TEASER_KEEP_RUNS:-}" ] || "$here/$teaser/runs.sh" "$here/out/$teaser"
node "$here/data.mjs" "$teaser"
dir=$(node "$here/spec.mjs" "$teaser" "$format")
# The engine asks for a key before it looks at its cache. Every line is in the cache already, so this one is never used.
export AGNT_DEMO_STRICT=1 TEASER=$teaser MINIMAX_API_KEY=${MINIMAX_API_KEY:-not-needed}
cd "$engine" && exec timeout --kill-after=30s 20m node engine/demo.mjs "$dir" "$@"
