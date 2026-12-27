#!/usr/bin/env bash
# Records and cuts the film.   record.sh <folder with the two BeagleTerm builds> [engine flags, e.g. --only=walk]
# Needs ffmpeg, docker (the BeagleTerm stacks), node, and the voice files voice.mjs made. The engine is agnt's own demo
# engine, pinned: AGNT_ENGINE_DIR names a checkout's site/screenshots with playwright installed.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); work=$(cd "${1:?usage: record.sh <builds> [engine flags]}" && pwd); shift
engine=${AGNT_ENGINE_DIR:?a checkout of agnt/site/screenshots with playwright installed}
node "$here/data/data.mjs" > /dev/null  # stops here when a run no longer gives a figure of the film
for v in before after; do cp "$here/window/claude" "$work/$v/scripts/demo-video/lib/fake-agent.sh"; done
# The engine asks for a key before it looks at its cache. Every line is in the cache already, so this one is never used.
export FILM_BT=$work AGNT_DEMO_STRICT=1 MINIMAX_API_KEY=${MINIMAX_API_KEY:-not-needed}
cd "$engine" && exec timeout --kill-after=30s 35m node engine/demo.mjs "$here" "$@"
