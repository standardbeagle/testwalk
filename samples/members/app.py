"""A small team-members service: the app the members demo tests.

Standard library only. Run it with `python3 app.py --port 8080`.

  POST /members                 {"id": "jeff"} invite (owner)
  POST /members/<id>/sign-in                   the invited person signs in (member)
  POST /members/<id>/suspend                   (owner)
  POST /members/<id>/reactivate                (owner)
  POST /members/<id>/remove                    (owner)
  POST /members/<id>/restore                   (owner)
  GET  /members/<id>                           {"id", "status", "signed_in"}
  GET  /members                                every member, in the order invited
  GET  /                                       a page to manage the team as its owner
  POST /reset                                  forget everyone (tests only)
  GET  /health

The caller's role travels in the X-Role header. A refused request answers 403
{"code": "forbidden"} or 409 {"code": "invalid_state"}.
"""
import argparse
import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class Refused(Exception):
    def __init__(self, status, code):
        super().__init__(code)
        self.status, self.code = status, code


class Team:
    def __init__(self):
        self.members = {}
        self.lock = threading.Lock()

    def invite(self, member_id):
        if member_id in self.members:
            raise Refused(409, "invalid_state")
        self.members[member_id] = {"id": member_id, "status": "invited", "signed_in": False}

    def change(self, member_id, action):
        m = self.members.get(member_id)
        if m is None:
            raise Refused(404, "not_found")
        status = m["status"]
        if action == "sign-in" and status == "invited":
            m["status"], m["signed_in"] = "active", True
        elif action == "suspend" and status == "active":
            m["status"] = "suspended"
        elif action == "reactivate" and status == "suspended":
            m["status"] = "active"
        elif action == "remove" and status in ("invited", "active", "suspended"):
            m["status"] = "removed"
        elif action == "restore" and status == "removed":
            # A restored member gets their seat back.
            m["status"] = "active"
        else:
            raise Refused(409, "invalid_state")


OWNER_ACTIONS = {"suspend", "reactivate", "remove", "restore"}


def make_handler(team):
    class Handler(BaseHTTPRequestHandler):
        # The headers and the body go out as two small writes. With Nagle on, the body waits for the client's
        # delayed ACK (about 40 ms), and the driver's hundreds of requests take ten times longer.
        disable_nagle_algorithm = True

        def log_message(self, *args):
            pass

        def send(self, status, body):
            data = json.dumps(body).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):
            parts = self.path.strip("/").split("/")
            if parts == [""]:
                page = PAGE.encode()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(page)))
                self.end_headers()
                return self.wfile.write(page)
            if parts == ["members"]:
                with team.lock:
                    return self.send(200, [dict(m) for m in team.members.values()])
            if parts == ["health"]:
                return self.send(200, {"ok": True})
            if len(parts) == 2 and parts[0] == "members":
                with team.lock:
                    m = team.members.get(parts[1])
                    return self.send(200, dict(m)) if m else self.send(404, {"code": "not_found"})
            self.send(404, {"code": "not_found"})

        def do_POST(self):
            parts = self.path.strip("/").split("/")
            role = self.headers.get("X-Role", "")
            length = int(self.headers.get("Content-Length") or 0)
            body = json.loads(self.rfile.read(length) or b"{}")
            try:
                with team.lock:
                    if parts == ["reset"]:
                        team.members.clear()
                    elif parts == ["members"]:
                        if role != "owner":
                            raise Refused(403, "forbidden")
                        team.invite(body["id"])
                    elif len(parts) == 3 and parts[0] == "members":
                        action = parts[2]
                        if action in OWNER_ACTIONS and role != "owner":
                            raise Refused(403, "forbidden")
                        if action == "sign-in" and role != "member":
                            raise Refused(403, "forbidden")
                        team.change(parts[1], action)
                    else:
                        raise Refused(404, "not_found")
                self.send(200, {"ok": True})
            except Refused as r:
                self.send(r.status, {"code": r.code})

    return Handler


# The owner's page: the member list, and the owner's actions. It calls the same API the tests and the adapter use.
PAGE = """<!doctype html>
<meta charset="utf-8">
<title>Team members</title>
<style>
  body { font: 18px system-ui, sans-serif; margin: 2rem; max-width: 46rem; color: #1d2330; }
  table { border-collapse: collapse; width: 100%; margin: 1rem 0; }
  th, td { text-align: left; padding: .55rem .7rem; border-bottom: 1px solid #d8dce6; }
  .status { font-weight: 600; } .yes { color: #1b7f3b; } .no { color: #a33; }
  button { font: inherit; padding: .3rem .8rem; margin-right: .3rem; }
</style>
<h1>Team members</h1>
<p>Signed in as <b>Sally</b>, the team owner.</p>
<form id="invite"><input name="id" placeholder="name" aria-label="name to invite"> <button>Invite</button></form>
<table><thead><tr><th>Member</th><th>Status</th><th>Signed in</th><th></th></tr></thead><tbody id="rows"></tbody></table>
<script>
const owner = { "X-Role": "owner", "Content-Type": "application/json" };
async function act(path, body) { await fetch(path, { method: "POST", headers: owner, body: JSON.stringify(body || {}) }); await show(); }
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => `&#${c.charCodeAt(0)};`);
async function show() {
  const members = await (await fetch("/members")).json();
  document.getElementById("rows").innerHTML = members.map((m) => `<tr data-member="${esc(m.id)}"><td>${esc(m.id)}</td>
    <td class="status">${m.status}</td><td class="${m.signed_in ? "yes" : "no"}">${m.signed_in ? "yes" : "never"}</td>
    <td>${m.status === "removed" ? `<button data-do="restore">Restore</button>` : `<button data-do="remove">Remove</button>`}</td></tr>`).join("");
}
document.getElementById("invite").onsubmit = (e) => { e.preventDefault(); act("/members", { id: e.target.id.value }); e.target.reset(); };
document.getElementById("rows").onclick = (e) => { const b = e.target.closest("button"); if (b) act(`/members/${encodeURIComponent(b.closest("tr").dataset.member)}/${b.dataset.do}`); };
show();
</script>
"""


def serve(port, team=None):
    server = ThreadingHTTPServer(("127.0.0.1", port), make_handler(team or Team()))
    return server


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=8080)
    args = parser.parse_args()
    serve(args.port).serve_forever()
