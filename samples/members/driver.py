"""The adapter between members.kdl and the running app: one function per action, one to read the state.

Each action function is one arrow of the model: it makes the call a person's click would make. `observe`
reads the member back and names the model state it is in. That is all this file holds; statewalk_io.py is testwalk's
driver kit for Python, the JSON-lines loop that calls it, the same for every adapter.

The app's URL comes from TESTWALK_TEST_APP_URL, which testwalk sets when it starts the app (the `serve` node in
testwalk.kdl), or from MEMBERS_URL.
"""
import json
import os
import urllib.error
import urllib.request

from statewalk_io import done, ok, refused, serve

URL = os.environ.get("TESTWALK_TEST_APP_URL") or os.environ.get("MEMBERS_URL", "http://127.0.0.1:8080")


def call(method, path, role="", body=None):
    data = json.dumps(body or {}).encode() if method == "POST" else None
    request = urllib.request.Request(URL + path, data=data, method=method, headers={"X-Role": role, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as refusal:
        return refusal.code, json.loads(refusal.read())


def act(request, path, body=None):
    status, answer = call("POST", path, request.get("role", ""), body)
    return done() if status == 200 else refused(answer.get("code", str(status)))


def invite(request):
    return act(request, "/members", {"id": request["instance"]})


def sign_in(request):
    return act(request, f"/members/{request['instance']}/sign-in")


def suspend(request):
    return act(request, f"/members/{request['instance']}/suspend")


def reactivate(request):
    return act(request, f"/members/{request['instance']}/reactivate")


def remove(request):
    return act(request, f"/members/{request['instance']}/remove")


def restore(request):
    return act(request, f"/members/{request['instance']}/restore")


# The app's word for each state, as the model's name for it.
STATES = {
    "invited": "Invited",
    "active": "Active",
    "suspended": "Suspended",
    "removed": "Removed",  # RemovedInvite too: one word for both
}


def observe(request):
    status, body = call("GET", f"/members/{request['instance']}")
    return ok("None" if status == 404 else STATES.get(body["status"], body["status"]))


def reset(request):
    call("POST", "/reset")
    return ok()


if __name__ == "__main__":
    actions = {f.__name__: f for f in (invite, sign_in, suspend, reactivate, remove, restore)}
    serve("members-http", actions, observe, reset)
