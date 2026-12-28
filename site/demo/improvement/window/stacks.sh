#!/usr/bin/env bash
# Starts both builds' stacks (before on 5391, after on 5392) and stops them when this script is stopped.
set -uo pipefail
work=$1; pids=()
for v in before:5391 after:5392; do
	(cd "$work/${v%:*}" && BEAGLE_DEMO_STACK_CPUS=2 BEAGLE_DEMO_STACK_MEM=3g BEAGLE_DEMO_CONTAINER=1 BEAGLE_DEMO_FRONTEND_PORT=${v#*:} BEAGLE_DEMO_BACKEND_PORT=$((${v#*:} + 100)) \
		exec node scripts/demo-video/start-demo-stack.mjs) > "$work/stack-${v%:*}.log" 2>&1 & pids+=($!)
done
trap 'kill "${pids[@]}" 2>/dev/null; wait; exit 0' TERM INT HUP
wait
