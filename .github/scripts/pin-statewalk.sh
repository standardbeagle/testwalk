#!/usr/bin/env bash
# CI's statewalk is this pin, never whatever a runner happens to have: a release must not change CI's results without a
# commit. A runner whose own statewalk (dev-setup's, in ~/.local/bin or ~/.dotnet/tools) is another version, or a
# hosted runner with none, gets the pin in a job-local tool path, put ahead of it on PATH for the job's later steps.
set -euo pipefail
want=1.3.1
ver() { "$1" --version 2>/dev/null | awk '{print $2}' | sed 's/+.*//'; }
have=$(command -v statewalk >/dev/null && ver statewalk || true)
if [ "$have" != "$want" ]; then
  echo "statewalk ${have:-missing} is not the pin $want: installing $want for this job"
  dir="$RUNNER_TEMP/statewalk-$want"
  [ -x "$dir/statewalk" ] || dotnet tool install Statewalk --version "$want" --tool-path "$dir"
  echo "$dir" >> "$GITHUB_PATH"
  have=$(ver "$dir/statewalk")
fi
[ "$have" = "$want" ] || { echo "::error::statewalk $have, not the pinned $want"; exit 1; }
echo "statewalk $have"
