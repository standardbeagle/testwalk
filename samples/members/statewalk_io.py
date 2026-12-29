"""statewalk's side of a Python driver: the JSON lines on stdin and stdout. Nothing here knows the product.

`testwalk init models` wrote it; it is yours to change. A driver is one function per action, `reset` and `observe`.
Each takes the request (a dict: machine, action, instance, actor, role, args, ...) and answers one of the replies
below. An exception is answered as a fault, which is never a verdict on the product. Logs go to stderr: stdout is the
protocol.
"""
import json
import re
import sys
import time
import traceback
from datetime import timedelta


def ok(state=None, **fields):
    """reset has brought the fixture back; or, from observe, the instance's state and its data."""
    return {"result": "ok"} if state is None else {"result": "ok", "state": state, "fields": fields}


def done(**fields):
    """The product performed the action; the fields are the values the model declares with `report`."""
    return {"result": "done", "fields": fields}


def refused(code):
    """The product refused the action, with its own code."""
    return {"result": "refused", "code": code}


def unsupported(message):
    """There is no way to try this here: reported as not checked, never as passed."""
    return {"result": "unsupported", "message": message}


def wait_until(what, read, holds, limit=10.0):
    """Reads until holds(value) and returns that value. After `limit` seconds it raises, with the last value seen."""
    end = time.monotonic() + limit
    while True:
        value = read()
        if holds(value):
            return value
        left = end - time.monotonic()
        if left <= 0:
            raise TimeoutError(f"waited {limit:g} s for {what}; last seen: {value!r}")
        time.sleep(min(0.02, left))


class Clock:
    """A test clock: give the product `clock.now` for its own, `set` it in reset, and serve with advance=clock.advance.

    A product that acts on the time by itself needs an advance of your own, which calls this one and then waits until
    the product has acted. So does a model with `clock to="..."`: `set` the clock to the instant it names.
    """

    def __init__(self, time):
        self.time = time

    def now(self):
        return self.time

    def set(self, time):
        self.time = time

    def advance(self, request):
        if not request.get("clockBy"):
            return unsupported(f"no advance is bound for clock to {request.get('clockTo') or 'no stated time'}")
        self.time += duration(request["clockBy"])
        return done()


def duration(text):
    """The ISO 8601 duration a model's clock moves by, such as P7D or PT31S. Months and years have no fixed length."""
    parts = re.fullmatch(r"P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?)?", text)
    if not parts or not any(parts.groups()):
        raise ValueError(f"not a duration in weeks, days, hours, minutes and seconds: {text}")
    weeks, days, hours, minutes, seconds = (float(part or 0) for part in parts.groups())
    return timedelta(weeks=weeks, days=days, hours=hours, minutes=minutes, seconds=seconds)


def serve(name, actions, observe, reset, advance=None, adapters=("api",)):
    """Answers statewalk until it says bye. `actions` maps the model's action names to their functions.

    When it returns, stop what the driver started.
    """

    def answer(request):
        op = request["op"]
        if op == "hello":
            if request.get("protocol") != 1:
                raise ValueError(f"this driver speaks protocol 1, not {request.get('protocol')}")
            return {"result": "ok", "driver": name, "adapters": list(adapters), "capabilities": ["clock"] if advance else []}
        if op == "reset":
            return reset(request)
        if op == "perform":
            if request["action"] in actions:
                return actions[request["action"]](request)
            return unsupported(f"{request.get('machine')}.{request['action']} is not bound yet: bind it to the product's public surface")
        if op == "advance":
            return advance(request) if advance else unsupported("this driver cannot move the product's clock")
        if op == "observe":
            return observe(request)
        if op == "bye":
            return ok()
        raise ValueError(f"unknown op {op}")

    for line in sys.stdin.buffer:
        if not line.strip():
            continue
        request = {}
        try:
            request = json.loads(line)
            reply = answer(request)
            if not isinstance(reply, dict):
                raise TypeError(f"the binding answered {reply!r}, which is not a reply")
            text = json.dumps({**reply, "id": request.get("id")})
        except Exception as fault:
            traceback.print_exc()
            text = json.dumps({"id": request.get("id"), "result": "fault", "message": f"{type(fault).__name__}: {fault}"})
        print(text, flush=True)
        if request.get("op") == "bye":
            break
