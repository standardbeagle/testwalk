#!/usr/bin/env bash
# Two builds of BeagleTerm for the window takes: commit 0cef8d2f3 (pull request 407), and the same commit with that pull
# request's fix to ManagedProcess.cs taken out (without-the-fix.diff). Both run in BeagleTerm's own demo stack, taken from a
# later commit, in a container each, so no real machine or user name is on screen.
#   prepare.sh <folder>      makes <folder>/before and <folder>/after
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); work=${1:?usage: prepare.sh <folder>}; git=${BEAGLETERM_GIT:-https://github.com/standardbeagle/beagle-term}
commit=0cef8d2f37f330ce62a2b1d1ca0eace6ea4912ec tools=1f53edbdb04543cf690cbf7a0eec505531d70597
mkdir -p "$work"; work=$(cd "$work" && pwd)
[ -d "$work/git" ] || git clone -q --bare "$git" "$work/git"
one() {
	local dir=$work/$1
	if [ ! -d "$dir" ]; then
		git -C "$work/git" worktree add -q --detach "$dir" "$commit"
		[ "$1" = after ] || git -C "$dir" apply "$here/without-the-fix.diff"
	fi
	rm -rf "$dir/scripts/demo-video/lib" "$dir/scripts/demo-video/stack"
	git -C "$work/git" archive "$tools" scripts/demo-video | tar -x -C "$dir"
	# The command-line tool had its old name, beaglectl, on 17 December.
	sed -i "s#'tools/bctl'#'tools/beaglectl'#; s#'bctl')#'beaglectl')#g" "$dir/scripts/demo-video/start-demo-stack.mjs"
	cp "$here/claude" "$dir/scripts/demo-video/lib/fake-agent.sh"
	(cd "$dir" && node scripts/demo-video/start-demo-stack.mjs --prepare) > "$work/$1.log" 2>&1 || { tail -30 "$work/$1.log"; return 1; }
	echo "prepared $1"
}
one before & b=$!; one after & a=$!; wait $b; wait $a
