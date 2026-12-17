#!/bin/bash
# Records the README demo with agnt's scripted demo engine (VHS, Playwright, ffmpeg, edge-tts).
#   AGNT=<agnt checkout> [TW_BIN=<testwalk.dll>] site/demo/testwalk-demo/record.sh [engine flags]
# Needs testwalk (or TW_BIN), statewalk, python3, git, vhs, ffmpeg and edge-tts on PATH.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${AGNT:?set AGNT to an agnt checkout (github.com/standardbeagle/agnt)}"
if [ -n "${TW_BIN:-}" ]; then
  mkdir -p /tmp/tw-demo/bin
  printf '#!/bin/sh\nexec dotnet %s "$@"\n' "$TW_BIN" > /tmp/tw-demo/bin/testwalk && chmod +x /tmp/tw-demo/bin/testwalk
  export PATH="/tmp/tw-demo/bin:$PATH"
fi
export TW_DEMO_INIT="$here/init.sh"
cd "$AGNT/site/screenshots" && node engine/demo.mjs "$here" "$@"
