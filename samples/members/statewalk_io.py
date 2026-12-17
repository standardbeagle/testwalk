"""statewalk's side of a Python adapter: the JSON-lines loop on stdin and stdout. Nothing here knows the app.

statewalk sends one request per line (hello, reset, perform, observe, bye) and reads one reply per line. `serve`
finds the action's function by its name, so an adapter is only those functions and an `observe`. An action answers
(HTTP status, JSON body): 200 is done, anything else is the app refusing, with its code.
"""
import json
import sys


def serve(name, actions, observe, reset):
    by_name = {action.__name__: action for action in actions}

    def answer(request):
        op = request["op"]
        if op == "hello":
            return {"result": "ok", "driver": name, "adapters": ["api"]}
        if op == "reset":
            reset()
            return {"result": "ok"}
        if op == "perform" and request["action"] in by_name:
            status, body = by_name[request["action"]](request["instance"], request.get("role", ""))
            return {"result": "done"} if status == 200 else {"result": "refused", "code": body.get("code", str(status))}
        if op == "observe":
            return {"result": "ok", "state": observe(request["instance"]), "fields": {}}
        return {"result": "ok"} if op == "bye" else {"result": "unsupported", "message": request.get("action", op)}

    for line in sys.stdin:
        request = json.loads(line)
        try:
            reply = answer(request)
        except Exception as fault:  # the adapter or the app broke: a fault, never a verdict on the app
            reply = {"result": "fault", "message": f"{type(fault).__name__}: {fault}"}
        print(json.dumps({"id": request.get("id"), **reply}), flush=True)
        if request["op"] == "bye":
            break
