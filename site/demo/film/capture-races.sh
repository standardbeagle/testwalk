#!/bin/bash
# The races chapter, recorded: tman's race-outcome model checked, then its scenarios driven through real tman
# processes held at pause points, once against tman with the fix (PR #50) and once with the fix taken out of the sweep.
#   site/demo/film/capture-races.sh     needs git, the .NET 10 SDK, statewalk and python3 on PATH; about 40 minutes
set -euo pipefail
F=$(cd "$(dirname "$0")" && pwd); OUT=$F/capture-races; W=$(mktemp -d); trap 'rm -rf "$W"' EXIT
rm -rf "$OUT"; mkdir -p "$OUT"
rec() { python3 "$F/record.py" "$OUT/$1.json" "$2"; }
FIXED=4844bc9        # tman main after PR #50
git clone -q https://github.com/standardbeagle/tman "$W/fixed" && git -C "$W/fixed" checkout -q $FIXED
# Without the fix: the sweep from before 2f7bc3c1, which saves the copy it read, with the same reap.loaded pause point.
cp -r "$W/fixed" "$W/before" && cd "$W/before" && git show 2f7bc3c1^:Reaper.cs > Reaper.cs && python3 - <<'P'
s = open('Reaper.cs').read(); a = '        foreach (var r in Store.LoadLive())\n'
j = s.index(a, s.index('public static List<RunRecord> ReapOrphans(bool quiet = false)'))
s = s[:j] + '        var seen = Store.LoadLive();\n#if TMAN_STATEWALK_SEAMS\n        Seams.Pause("reap.loaded");\n#endif\n        foreach (var r in seen)\n' + s[j + len(a):]
open('Reaper.cs', 'w').write(s)
P
git diff > "$OUT/before.diff"
for v in fixed before; do cd "$W/$v"
	dotnet build tman.csproj -c Release -p:TmanStatewalkSeams=true -o .statewalk/tman -v q --nologo
	dotnet build tests/Statewalk/Tman.Statewalk.Driver -c Release -o .statewalk/driver -v q --nologo
	statewalk gen tests/Statewalk/models/race-outcome.kdl --out .statewalk/features/race-outcome > /dev/null
done
cd "$W/fixed" && cp tests/Statewalk/models/race-outcome.kdl "$OUT/"
rec check "statewalk check tests/Statewalk/models/race-outcome.kdl --out ../check"
for v in fixed before; do cd "$W/$v"
	TMAN_BIN="$W/$v/.statewalk/tman/tman" rec "$v" "statewalk run tests/Statewalk/models/race-outcome.kdl .statewalk/features/race-outcome --driver 'python3 $F/tap.py $OUT/$v-trace.jsonl dotnet .statewalk/driver/Tman.Statewalk.Driver.dll' --adapter cli --deadline 60" || true
done
# The pause point names in a plain build and in the test build (.NET stores string literals as UTF-16).
cd "$W/fixed" && dotnet build tman.csproj -c Release -o "$W/plain" -v q --nologo
cp -r .statewalk/tman "$W/seams"
cat > "$W/count-seams.py" <<'P'
import sys
names = ["reap.loaded", "runner.final", "arbiter.admit", "run.named"]
for build in sys.argv[1:]:
    data = open(f"{build}/tman.dll", "rb").read()
    print(f"{build} build: " + ", ".join(f"{n} x{data.count(n.encode('utf-16-le'))}" for n in names))
P
cd "$W" && rec seams "python3 count-seams.py plain seams"
cd "$W/fixed" && rec seamtest "dotnet test tests/Tman.Tests --filter FullyQualifiedName~SeamsCompiledOut 2>&1 | tail -3"
