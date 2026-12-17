# A statewalk driver for lamp.kdl (statewalk's driver protocol, JSON lines). LAMP_BUG=stuck makes turn_off do nothing;
# LAMP_BUG=fault makes the driver break on turn_off, which is never a verdict on the lamp.
import json, os, sys

state = {}
moves = {"turn_on": ("Off", "On"), "turn_off": ("On", "Off")}

def reply(o):
    sys.stdout.write(json.dumps(o) + "\n")
    sys.stdout.flush()

for line in sys.stdin:
    req = json.loads(line)
    rid, op = req.get("id"), req.get("op")
    if op == "hello":
        reply({"id": rid, "result": "ok", "driver": "lamp-sample", "adapters": ["api"]})
    elif op == "reset":
        state = {}
        reply({"id": rid, "result": "ok"})
    elif op == "perform":
        inst, action = req["instance"], req["action"]
        now = state.get(inst, "Off")
        frm, to = moves[action]
        if action == "turn_off" and os.environ.get("LAMP_BUG") == "fault":
            reply({"id": rid, "result": "fault", "message": "the driver lost its connection"})
            continue
        if now != frm:
            reply({"id": rid, "result": "refused", "code": "invalid_state"})
            continue
        if not (action == "turn_off" and os.environ.get("LAMP_BUG") == "stuck"):
            state[inst] = to
        reply({"id": rid, "result": "done"})
    elif op == "observe":
        reply({"id": rid, "result": "ok", "state": state.get(req["instance"], "Off"), "fields": {}})
    elif op == "bye":
        reply({"id": rid, "result": "ok"})
        break
    else:
        reply({"id": rid, "result": "unsupported", "message": op})
