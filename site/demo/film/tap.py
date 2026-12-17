"""Sits between statewalk and the adapter and keeps every request and reply, so the film can replay a real run.

python3 tap.py trace.jsonl python3 driver.py
"""
import json, subprocess, sys

log = open(sys.argv[1], "a", buffering=1)
adapter = subprocess.Popen(sys.argv[2:], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, bufsize=1)
for line in sys.stdin:
    adapter.stdin.write(line)
    adapter.stdin.flush()
    reply = adapter.stdout.readline()
    log.write(json.dumps({"request": json.loads(line), "reply": json.loads(reply)}) + "\n")
    sys.stdout.write(reply)
    sys.stdout.flush()
