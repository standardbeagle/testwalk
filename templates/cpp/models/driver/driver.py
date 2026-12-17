# The statewalk driver for models/order.kdl: JSON lines on stdin and stdout. It drives the built order_repl through
# its command surface (the product's public surface here), a fresh process per reset, and never reads its internals.
import json, os, subprocess, sys

REPL = os.environ.get("ORDER_REPL", "build/order_repl")
repl, ids = None, {}

def ask(line):
    repl.stdin.write(line + "\n")
    repl.stdin.flush()
    return repl.stdout.readline().strip()

def answer(text):
    if text.startswith("ok"):
        return {"result": "done"}
    if text.startswith("refused "):
        return {"result": "refused", "code": text.split(" ", 1)[1]}
    return {"result": "fault", "message": f"order_repl answered {text!r}"}

def handle(req):
    global repl, ids
    op = req.get("op")
    if op == "hello":
        return {"result": "ok", "driver": "orders-cpp", "adapters": ["cli"]}
    if op == "reset":  # the fixture "empty-store": a fresh process holds no orders
        if repl:
            repl.kill()
        repl = subprocess.Popen([REPL], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        ids = {}
        return {"result": "ok"}
    if op == "perform":
        inst, action = req["instance"], req["action"]
        if action == "draft":  # R1
            text = ask(f"draft {req['actor']} {req['role']}")
            if text.startswith("ok "):
                ids[inst] = int(text.split()[1])
            return answer(text)
        if inst not in ids:
            return {"result": "refused", "code": "not_found"}
        return answer(ask(f"act {ids[inst]} {action} {req['role']}"))  # R2-R5
    if op == "observe":
        if req["instance"] not in ids:
            return {"result": "ok", "state": "None", "fields": {}}
        return {"result": "ok", "state": ask(f"status {ids[req['instance']]}").capitalize(), "fields": {}}
    if op == "bye":
        if repl:
            repl.kill()
        return {"result": "ok"}
    return {"result": "unsupported", "message": str(op)}

for line in sys.stdin:
    if not line.strip():
        continue
    req = json.loads(line)
    try:
        reply = handle(req)
    except Exception as e:  # a driver fault is never a verdict on the product
        reply = {"result": "fault", "message": str(e)}
    reply["id"] = req.get("id")
    sys.stdout.write(json.dumps(reply) + "\n")
    sys.stdout.flush()
    if req.get("op") == "bye":
        break
