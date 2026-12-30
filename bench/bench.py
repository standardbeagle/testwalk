#!/usr/bin/env python3
"""Time achieved, limit and ratio: testwalk's own overhead, and one real suite's schedule.

  bench/bench.py overhead [--testwalk PROGRAM] [--statewalk PROGRAM] [--rounds N] [--json FILE]
  bench/bench.py suite CHECKOUT --tests PROJECT [--args FLAGS] [--testwalk PROGRAM] [--slots N] [--build COMMAND] [--json FILE]

Run by hand, on a machine with room; no check runs it. What each limit means and how it is derived is in
docs/design/performance.md. It needs Linux, python3, git and the .NET SDK; `overhead` also needs statewalk.
"""
import argparse
import collections
import json
import os
import re
import shlex
import shutil
import statistics
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

HERE = os.path.dirname(os.path.abspath(__file__))
COMPUTE, WAITING = 0.50, 0.80
SIZES = (1, 5000, 50000)

# A tier's command that writes a report of N passed tests.
REPORT = """import sys
n = int(sys.argv[2])
with open(sys.argv[1] + "/r.xml", "w") as f:
    f.write('<testsuites><testsuite name="s" tests="%d">' % n)
    f.writelines('<testcase classname="c%d" name="t%d" time="0.001"/>' % (i // 50, i) for i in range(n))
    f.write("</testsuite></testsuites>")
"""


def model(i):
    """A small model: two instances that go round four states."""
    moves = "\n".join(f' action "{name}" {{\n  roles "r"\n  move from="{a}" to="{b}"\n }}' for name, a, b in (("go", "A", "B"), ("on", "B", "C"), ("up", "C", "D"), ("back", "D", "A")))
    return f"""model "grid{i}" kind="concept"
fixture "f"
actor "a" role="r"
machine "J" {{
 state "A" initial=#true observe="a"
 state "B" observe="b"
 state "C" observe="c"
 state "D" observe="d"
 instance "i0"
 instance "i1"
{moves}
}}
invariant "some" "count(J where state is D) <= 2"
"""


Run = collections.namedtuple("Run", "wall cpu code out err")


def run(argv, cwd, env, ok=(0,)):
    with tempfile.TemporaryFile() as out, tempfile.TemporaryFile() as err:
        began = time.perf_counter()
        child = subprocess.Popen(argv, cwd=cwd, env=env, stdin=subprocess.DEVNULL, stdout=out, stderr=err)
        # The usage of the child and of every process below it that was waited for.
        _, status, used = os.wait4(child.pid, 0)
        wall = time.perf_counter() - began
        child.returncode = os.waitstatus_to_exitcode(status)
        out.seek(0)
        err.seek(0)
        said, complained = out.read().decode(errors="replace"), err.read().decode(errors="replace")
    if child.returncode not in ok:
        sys.exit(f"{shlex.join(argv)} exited {child.returncode} in {cwd}:\n{said[-2000:]}\n{complained[-4000:]}")
    return Run(wall, used.ru_utime + used.ru_stime, child.returncode, said, complained)


def interleaved(cases, rounds):
    """Each case once a round, so that a busy minute of the machine falls on all of them. The first round warms the caches."""
    seen = collections.defaultdict(list)
    for r in range(rounds + 1):
        for name, call in cases.items():
            one = call()
            if r > 0:
                seen[name].append(one)
    return {name: Run(statistics.median(o.wall for o in every), statistics.median(o.cpu for o in every), 0, "", "") for name, every in seen.items()}


def environment(tools):
    """This one without testwalk's and tman's variables, and with the .NET SDK itself and the tools in `tools` first on PATH, never tman's stand-ins."""
    env = {k: v for k, v in os.environ.items() if not k.startswith(("TESTWALK_", "TMAN_"))}
    path = env["PATH"].split(os.pathsep)
    found = [os.path.dirname(os.path.realpath(os.path.join(d, "dotnet"))) for d in path if os.path.exists(os.path.join(d, "dotnet"))]
    sdk = next((d for d in [env.get("DOTNET_ROOT", ""), *found, "/usr/share/dotnet", "/usr/lib/dotnet"] if os.path.isdir(os.path.join(d, "host", "fxr"))), None)
    if sdk is None:
        sys.exit("no .NET SDK found; set DOTNET_ROOT")
    path = [d for d in path if not os.path.exists(os.path.join(d, "tman")) and "tman" not in d.split(os.sep)]
    return env | {"DOTNET_ROOT": sdk, "PATH": os.pathsep.join([tools, sdk, *path]), "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"}


def machine():
    name = next((l.split(":", 1)[1].strip() for l in open("/proc/cpuinfo") if l.startswith("model name")), "unknown processor")
    cores = int(os.environ.get("DOTNET_PROCESSOR_COUNT") or len(os.sched_getaffinity(0)))
    print(f"{os.uname().nodename}: {name}, {cores} of {os.cpu_count()} cores, load {os.getloadavg()[0]:.1f}")
    return cores


def table(rows, target):
    print(f"\n{'what':34} {'achieved':>10} {'limit':>10} {'ratio':>6}  target")
    for row in rows:
        ratio = row["limit"] / row["achieved"]
        print(f"{row['what']:34} {row['achieved']:9.3f}s {row['limit']:9.3f}s {ratio:6.0%}  {target:.0%}, {'reached' if ratio >= target else 'NOT reached'}")


def parse_seconds(file):
    """One pass over a report with a C parser: what reading it has to cost."""
    took = []
    for _ in range(5):
        began = time.perf_counter()
        for _ in ET.iterparse(file):
            pass
        took.append(time.perf_counter() - began)
    return min(took)


def overhead(a):
    cores = machine()
    with tempfile.TemporaryDirectory(prefix="testwalk-bench-") as work:
        tools = os.path.join(work, "bin")
        os.mkdir(tools)
        testwalk, statewalk = (os.path.abspath(shutil.which(p) or p) for p in (a.testwalk, a.statewalk))
        os.symlink(statewalk, os.path.join(tools, "statewalk"))
        # A home of its own: no history, ledger or service of this user is read or written.
        env = environment(tools) | {"HOME": os.path.join(work, "home")}
        os.mkdir(env["HOME"])
        python = os.path.realpath(sys.executable)
        shutil.copytree(os.path.join(HERE, "empty"), os.path.join(work, "empty"), ignore=shutil.ignore_patterns("bin", "obj"))
        run(["dotnet", "build", os.path.join(work, "empty"), "-c", "Release", "-o", os.path.join(work, "empty", "out"), "-v", "q"], work, env)
        print(run([testwalk, "--version"], work, env).out.strip(), "|", run([statewalk, "--version"], work, env).out.strip())

        def project(name, files):
            at = os.path.join(work, name)
            for path, text in files.items():
                os.makedirs(os.path.dirname(os.path.join(at, path)), exist_ok=True)
                with open(os.path.join(at, path), "w") as f:
                    f.write(text)
            for git in (["init", "-q"], ["add", "-A"], ["-c", "user.name=bench", "-c", "user.email=bench@example.invalid", "commit", "-qm", "bench"]):
                run(["git", *git], at, env)
            return at

        cases = {}
        for n in SIZES:
            at = project(f"r{n}", {"report.py": REPORT, "testwalk.kdl": f'tier "t" {{\n  run "{python}" "report.py" "{{reports}}" "{n}"\n  reports "junit"\n}}\n'})
            alone = os.path.join(work, f"alone{n}")
            os.mkdir(alone)
            cases[f"run {n}"] = lambda at=at: run([testwalk], at, env)
            cases[f"no history {n}"] = lambda at=at: run([testwalk, "--no-history"], at, env)
            cases[f"command {n}"] = lambda at=at, alone=alone, n=n: run([python, "report.py", alone, str(n)], at, env)
        models = project("models", {"testwalk.kdl": 'tier "models" {\n  statewalk "check" "models/*.kdl"\n}\n'}
                         | {f"models/m{i}.kdl": model(i) for i in range(a.models)})
        cases["models"] = lambda: run([testwalk], models, env)
        cases["one check"] = lambda: run([statewalk, "check", "models/m0.kdl", "--json", "--out", os.path.join(work, "out")], models, env)
        cases["statewalk start"] = lambda: run([statewalk, "--version"], models, env)
        cases["empty .NET"] = lambda: run([os.path.join(work, "empty", "out", "empty")], work, env)
        cases["testwalk start"] = lambda: run([testwalk, "--version"], work, env)
        got = interleaved(cases, a.rounds)

        start = got["empty .NET"].wall
        rows = [{"what": f"one tier, {n} result{'s' if n > 1 else ''}{what}", "achieved": got[f"{case} {n}"].wall,
                 "limit": start + got[f"command {n}"].wall + parse_seconds(os.path.join(work, f"alone{n}", "r.xml"))}
                for n in SIZES for what, case in (("", "run"), (", --no-history", "no history"))]
        each = max(0.0, got["one check"].cpu - got["statewalk start"].cpu)
        slots = min(cores, a.models)
        rows.append({"what": f"{a.models} small checks, {slots} slots", "achieved": got["models"].wall,
                     "limit": start + got["statewalk start"].wall + a.models * each / slots})
        table(rows, COMPUTE)
        print("\nparts (median wall, CPU):")
        for name, one in got.items():
            print(f"  {name:16} {one.wall:.3f}s {one.cpu:.3f}s")
        print("\nlimit of a tier = an empty .NET program + the tier's command alone + one pass over its report"
              "\nlimit of the checks = an empty .NET program + one start of statewalk + (checks x CPU of one check past its start) / slots")
        return {"rows": rows, "parts": {name: [one.wall, one.cpu] for name, one in got.items()}}


def suite(a):
    cores = machine()
    checkout = os.path.abspath(a.checkout)
    testwalk = os.path.abspath(shutil.which(a.testwalk) or a.testwalk)
    env = environment(os.path.dirname(testwalk))
    if a.home:
        env["HOME"] = os.path.abspath(a.home)
    if a.build:
        print(f"build: {run(shlex.split(a.build), checkout, env).wall:.1f}s, not in the figures below")
    plan = os.path.join(checkout, "testwalk.kdl")
    if os.path.exists(plan):
        sys.exit(f"{plan} exists; give a checkout made for this, whose file the benchmark may write")
    rows = []
    with tempfile.TemporaryDirectory(prefix="testwalk-bench-") as work:
        try:
            with open(plan, "w") as f:
                f.write(f'tier "suite" {{\n  driver "dotnet" {" ".join(json.dumps(x) for x in [a.tests, *shlex.split(a.args)])}\n}}\n')
            # The first round fills the history, from which the next ones pack their batches.
            for r in range(a.rounds + 1):
                rows.append(suite_round(r, checkout, testwalk, env, os.path.join(work, str(r)), a, cores))
        finally:
            os.remove(plan)
    counted = rows[1:] or rows
    waits = sum(r["cpu"] for r in counted) < 0.5 * sum(r["test_time"] for r in counted)
    table(counted, WAITING if waits else COMPUTE)
    print(f"\nThe tests {'mostly wait: their CPU is under half of their time, so cores do not bind them' if waits else 'compute'}."
          "\nlimit = the larger of test time / cores and the longest test")
    return {"rows": rows, "waits": waits}


def suite_round(r, checkout, testwalk, env, reports, a, cores):
    os.mkdir(reports)
    argv = [testwalk, "--tier", "suite", *(["--slots", str(a.slots)] if a.slots else [])]
    # A failed test is a result here like any other.
    one = run(argv, checkout, env | {"TESTWALK_TEST_REPORTS": reports}, ok=(0, 1))
    tests = [(t.get("name"), float(t.get("time") or 0)) for f in os.listdir(reports) if f.endswith(".xml")
             for t in ET.parse(os.path.join(reports, f)).iter("testcase")]
    if not tests:
        sys.exit(f"no test ran:\n{one.err[-4000:]}")
    planned = next(l for l in one.err.splitlines() if re.search(r"\d+ batch(es)? of about", l)).strip()
    classes = collections.Counter()
    for name, seconds in tests:
        classes[name.split("(")[0].rpartition(".")[0]] += seconds
    total, longest, longest_class = sum(s for _, s in tests), max(tests, key=lambda t: t[1]), classes.most_common(1)[0]
    with open(os.path.join(reports, "summary.json")) as f:
        result = json.load(f)["result"]
    print(f"\nround {r}{', which fills the history' if r == 0 else ''}: {planned}")
    print(f"  {len(tests)} tests, {result}; test time {total:.1f}s, CPU {one.cpu:.1f}s, wall {one.wall:.1f}s: {one.cpu / one.wall:.2f} cores busy")
    print(f"  test time / {cores} cores: {total / cores:.1f}s; longest test: {longest[1]:.1f}s, {longest[0][:90]}; longest class: {longest_class[1]:.1f}s, {longest_class[0][:90]}")
    for line in one.err.splitlines():
        if " VOID " in line or line.startswith("FLAKE"):
            print("  " + line[:200])
    if a.keep:
        with open(f"{a.keep}.{r}.txt", "w") as f:
            f.write(one.err)
    return {"what": f"suite, round {r}", "achieved": one.wall, "limit": max(total / cores, longest[1]), "cpu": one.cpu, "test_time": total,
            "longest_test": longest[1], "longest_class": longest_class[1], "tests": len(tests), "result": result}


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="what", required=True)
    o = sub.add_parser("overhead")
    o.add_argument("--statewalk", default="statewalk")
    o.add_argument("--models", type=int, default=20)
    o.add_argument("--rounds", type=int, default=9)
    s = sub.add_parser("suite")
    s.add_argument("checkout", help="a checkout without a testwalk.kdl; one is written for the run and removed")
    s.add_argument("--tests", required=True, help="the test project, relative to the checkout")
    s.add_argument("--args", default="--no-build", help="flags for dotnet test")
    s.add_argument("--build", help="a command run once before the figures")
    s.add_argument("--slots", type=int)
    s.add_argument("--home", help="another home directory, for a history of its own")
    s.add_argument("--rounds", type=int, default=2)
    s.add_argument("--keep", help="write testwalk's lines of each round to KEEP.<round>.txt")
    for c in (o, s):
        c.add_argument("--testwalk", default="testwalk")
        c.add_argument("--json", help="also write the figures to this file")
    a = p.parse_args()
    figures = overhead(a) if a.what == "overhead" else suite(a)
    if a.json:
        with open(a.json, "w") as f:
            json.dump(figures, f, indent=1)


if __name__ == "__main__":
    main()
