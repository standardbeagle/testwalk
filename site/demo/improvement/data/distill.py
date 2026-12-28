"""Keeps from a recording (film/record.py) what the film shows of it.

python3 distill.py recordings/ runs.json   ->   {name: {command, seconds, exit, last, failed: [places], total, first: [lines]}}

`failed` holds the places, in the order they ran, of the scenarios that differed; `first` is the shortest failing one as it was printed.
"""
import json, pathlib, re, sys

runs = {}
for path in sorted(pathlib.Path(sys.argv[1]).glob("*/*.json")):
    if path.stem == "gen":
        continue
    d = json.loads(path.read_text())
    text = re.sub(r"\x1b\[[0-9;?]*[A-Za-z]", "", "".join(t for _, t in d["out"]))
    text = re.sub(r"/home/\S+?/film-bt/[\w-]+/", "", text)  # where the checkouts were is nobody's business
    lines = [l for l in text.splitlines() if "/home/" not in l and "warning " not in l]
    run = {"command": d["command"], "seconds": d["seconds"], "exit": d["exit"], "last": [l for l in lines if l.strip()][-6:]}
    blocks, block = [], []
    for line in lines:
        if line.startswith("scenario: "):
            block = []
        block.append(line)
        if m := re.match(r"(PASSED|FAILED)  (.*)  \(", line):
            blocks.append((m[1], block))  # the lines that say why follow, up to the next scenario
    if len(lines) < 80:
        run["all"] = lines
    if blocks:
        bad = [i for i, (verdict, _) in enumerate(blocks) if verdict == "FAILED"]
        run |= {"total": len(blocks), "failed": bad}
        if bad:
            run["first"] = min((blocks[i][1] for i in bad), key=len)
    runs[f"{path.parent.name}/{path.stem}"] = run
pathlib.Path(sys.argv[2]).write_text(json.dumps(runs, ensure_ascii=False, indent=1) + "\n")
print({k: (v["exit"], v["seconds"], v.get("total"), len(v.get("failed", []))) for k, v in runs.items()})
