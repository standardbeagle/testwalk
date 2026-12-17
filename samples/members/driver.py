"""The adapter between members.kdl and the running app: one function per action, one to read the state.

Each action function is one arrow of the model: it makes the call a person's click would make. `observe`
reads the member back and names the model state it is in. That is all this file holds; statewalk_io.py is the
JSON-lines loop that calls it, the same for every adapter.

The app's URL comes from WORKTRACK_TEST_APP_URL, which testwalk sets when it starts the app (the `serve` node in
testwalk.kdl), or from MEMBERS_URL.
"""
import json
import os
import urllib.error
import urllib.request

import statewalk_io

URL = os.environ.get("WORKTRACK_TEST_APP_URL") or os.environ.get("MEMBERS_URL", "http://127.0.0.1:8080")


def call(method, path, role="", body=None):
    data = json.dumps(body or {}).encode() if method == "POST" else None
    request = urllib.request.Request(URL + path, data=data, method=method, headers={"X-Role": role, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as refusal:
        return refusal.code, json.loads(refusal.read())


def invite(member, role):
    return call("POST", "/members", role, {"id": member})


def sign_in(member, role):
    return call("POST", f"/members/{member}/sign-in", role)


def suspend(member, role):
    return call("POST", f"/members/{member}/suspend", role)


def reactivate(member, role):
    return call("POST", f"/members/{member}/reactivate", role)


def remove(member, role):
    return call("POST", f"/members/{member}/remove", role)


def restore(member, role):
    return call("POST", f"/members/{member}/restore", role)


# The app's word for each state, as the model's name for it.
STATES = {
    "invited": "Invited",
    "active": "Active",
    "suspended": "Suspended",
    "removed": "Removed",  # RemovedInvite too: one word for both
}


def observe(member):
    status, body = call("GET", f"/members/{member}")
    return "None" if status == 404 else STATES.get(body["status"], body["status"])


def reset():
    call("POST", "/reset")


if __name__ == "__main__":
    statewalk_io.serve("members-http", [invite, sign_in, suspend, reactivate, remove, restore], observe, reset)
