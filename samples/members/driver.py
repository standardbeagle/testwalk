"""statewalk driver for members.kdl: runs the model's steps against the running app over HTTP.

statewalk starts this program and speaks JSON lines with it on stdin and stdout
(hello, reset, perform, observe, bye). Each perform becomes one HTTP request to
the app; each observe reads the member back and names the model state it is in.

The app's URL comes from WORKTRACK_TEST_APP_URL, which testwalk sets when it
starts the app (the `serve` node in testwalk.kdl), or from MEMBERS_URL.
"""
import json
import os
import sys
import urllib.error
import urllib.request

URL = os.environ.get("WORKTRACK_TEST_APP_URL") or os.environ.get("MEMBERS_URL", "http://127.0.0.1:8080")

# The model's action names, as the app's routes.
ROUTES = {"sign_in": "sign-in", "suspend": "suspend", "reactivate": "reactivate", "remove": "remove", "restore": "restore"}
# What the app shows, as the model's states. The model's RemovedInvite is observed as Removed.
STATES = {"invited": "Invited", "active": "Active", "suspended": "Suspended", "removed": "Removed"}


def call(method, path, role="", body=None):
    data = json.dumps(body).encode() if body is not None else (b"{}" if method == "POST" else None)
    req = urllib.request.Request(URL + path, data=data, method=method, headers={"X-Role": role, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            return r.status, json.loads(r.read() or b"{}")
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read() or b"{}")


def reply(o):
    sys.stdout.write(json.dumps(o) + "\n")
    sys.stdout.flush()


for line in sys.stdin:
    req = json.loads(line)
    rid, op = req.get("id"), req.get("op")
    try:
        if op == "hello":
            reply({"id": rid, "result": "ok", "driver": "members-http", "adapters": ["api"]})
        elif op == "reset":
            call("POST", "/reset")
            reply({"id": rid, "result": "ok"})
        elif op == "perform":
            inst, action, role = req["instance"], req["action"], req.get("role", "")
            if action == "invite":
                status, body = call("POST", "/members", role, {"id": inst})
            else:
                status, body = call("POST", f"/members/{inst}/{ROUTES[action]}", role)
            if status == 200:
                reply({"id": rid, "result": "done"})
            else:
                reply({"id": rid, "result": "refused", "code": body.get("code", str(status))})
        elif op == "observe":
            status, body = call("GET", f"/members/{req['instance']}")
            state = "None" if status == 404 else STATES.get(body.get("status"), body.get("status"))
            reply({"id": rid, "result": "ok", "state": state, "fields": {}})
        elif op == "bye":
            reply({"id": rid, "result": "ok"})
            break
        else:
            reply({"id": rid, "result": "unsupported", "message": op})
    except OSError as e:
        reply({"id": rid, "result": "fault", "message": f"the app at {URL} did not answer: {e}"})
