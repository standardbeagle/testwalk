---
title: Write your own driver
description: Any program that reads and writes JSON lines can be a testwalk driver. A complete one is 33 lines of Python.
---

A driver tells testwalk what tests exist and runs the ones it is asked for. testwalk does the ordering,
retries, history and reporting. Use `driver-command` to name the program:

```kdl
tier "scripts" {
  driver-command "python3" "tools/driver.py"
}
```

## The conversation

testwalk writes one JSON request per line to the driver's stdin and reads replies from its stdout. Every reply
carries the request's `id`. Diagnostics go to stderr; nothing else may go to stdout.

```json
{"id":1,"op":"hello","protocol":1,"root":"/abs/repo","args":[]}
{"id":1,"op":"hello","driver":"scripts","version":"1.0.0","protocol":1,"capabilities":["list","run"]}

{"id":2,"op":"list"}
{"id":2,"op":"list","tests":[{"id":"checks/lint.sh","name":"lint","file":"checks/lint.sh"}]}

{"id":3,"op":"run","ids":["checks/lint.sh"],"reports":"/tmp/run/reports"}
{"id":3,"op":"event","test":"checks/lint.sh","outcome":"fail","seconds":0.4,"message":"3 problems","repro":["sh","checks/lint.sh"]}
{"id":3,"op":"done","exitCode":1}

{"id":4,"op":"bye"}
```

## A complete driver

This one treats every `checks/*.sh` script as a test:

```python
import glob, json, subprocess, sys, time

def send(o):
    sys.stdout.write(json.dumps(o) + "\n")
    sys.stdout.flush()

for line in sys.stdin:
    req = json.loads(line)
    rid, op = req["id"], req["op"]
    if op == "hello":
        send({"id": rid, "op": "hello", "driver": "scripts", "version": "1.0.0",
              "protocol": 1, "capabilities": ["list", "run"]})
    elif op == "list":
        tests = [{"id": p, "name": p.split("/")[-1], "file": p} for p in sorted(glob.glob("checks/*.sh"))]
        send({"id": rid, "op": "list", "tests": tests})
    elif op == "run":
        worst = 0
        for test in req["ids"]:
            start = time.monotonic()
            r = subprocess.run(["sh", test], capture_output=True, text=True)
            ok = r.returncode == 0
            worst = max(worst, r.returncode)
            event = {"id": rid, "op": "event", "test": test, "outcome": "pass" if ok else "fail",
                     "seconds": round(time.monotonic() - start, 3), "repro": ["sh", test]}
            if not ok:
                lines = (r.stdout + r.stderr).strip().splitlines()
                event["message"] = lines[-1] if lines else f"exit {r.returncode}"
            send(event)
        send({"id": rid, "op": "done", "exitCode": worst})
    elif op == "bye":
        break
    else:
        send({"id": rid, "op": "unsupported"})
```

## Rules that matter

- **Report each test as soon as it finishes.** testwalk tells the user the moment an `event` with
  `"outcome":"fail"` arrives.
- **Report every id you were asked to run.** A test with no event fails, named "never reported", so a crash
  cannot pass as silence.
- **Keep ids stable.** The history that orders the next run is keyed by id.
- **Give a `repro`** (the argv that runs one test alone). It is what the user copies.
- **Never wait on a timer.** Wait on the tool's output.
- Add `"graph"` to `capabilities` and answer `{"op":"graph","changed":[...]}` with the ids those files reach, and
  related tests run early.

A reply that is not JSON, an `error` reply, or a driver that exits mid-request ends the tier `unreadable`: the
driver's fault, never the change's. The [protocol reference](/testwalk/reference/driver-protocol/) has every
field.
