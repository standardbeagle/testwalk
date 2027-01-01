#!/usr/bin/env bash
# Records and cuts the film:   record.sh [engine flags]   ->   out/testwalk-pause-points.{webm,vtt}
# Runs the sample first and stops when a run no longer gives what the film says. Needs what runs.sh needs, ffmpeg and node.
# AGNT_ENGINE_DIR is a checkout of agnt/site/screenshots with playwright installed. The voice is in out/.work/cache (voice.mjs
# makes it), so that no key has to reach the machine that records.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); engine=${AGNT_ENGINE_DIR:?a checkout of agnt/site/screenshots with playwright installed}
[ -n "${FILM_KEEP_RUNS:-}" ] || "$here/runs.sh" "$here/out/runs"
node "$here/data.mjs"
# The engine asks for a key before it looks at its cache. Every line is in the cache already, so this one is never used.
export AGNT_DEMO_STRICT=1 MINIMAX_API_KEY=${MINIMAX_API_KEY:-not-needed}
cd "$engine" && exec timeout --kill-after=30s 20m node engine/demo.mjs "$here" "$@"
