#!/bin/bash
# The whole film from the sample: capture a real run, speak the lines, draw the frames.
#   site/demo/film/make.sh           needs testwalk, statewalk, python3, git, node, ffmpeg, edge-tts and the .NET 10 SDK on PATH
set -euo pipefail
cd "$(dirname "$0")"
[ -d node_modules ] || npm install --no-audit --no-fund --no-package-lock
npx playwright install chromium > /dev/null
./capture.sh
[ -d capture-races ] || ./capture-races.sh   # the races chapter takes about 40 minutes, so a capture is kept between builds
node data.mjs
node voice.mjs
node render.mjs
