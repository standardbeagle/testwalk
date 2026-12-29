# members: a state bug that unit tests miss

A small team-members web service (standard-library Python) with a deliberate, realistic bug, and the testwalk
setup that finds it. It is the sample the [tutorial](https://dev.standardbeagle.com/testwalk/start/tutorial/) and
the demo video use.

| file | what it is |
|---|---|
| `app.py` | the app: invite, sign in, suspend, reactivate, remove and restore members over HTTP |
| `test_app.py` | its unit tests: one per handler, plus remove-then-restore of an active member. All pass. |
| `members.kdl` | the lifecycle model statewalk checks |
| `members.mmd` | the model as a Mermaid diagram, as `statewalk check` writes it |
| `driver.py` | the adapter: one function per action of the model, and `observe`, which reads a member's state |
| `statewalk_io.py` | testwalk's driver kit for Python, as `testwalk init models` writes it: the JSON-lines loop that calls the adapter; it knows nothing about the app |
| `testwalk.kdl` | the tiers: generate scenarios, start the app, run the unit tests, then the model |

## Run it

[Install](https://dev.standardbeagle.com/testwalk/start/install/) testwalk and statewalk, then:

```sh
testwalk
```

The `unit` tier passes. The `models` tier fails: remove a member who was invited but never signed in, restore
them, and the app makes them active. The model says they come back invited.

## The fix

In `app.py`, restore puts everyone back as active:

```python
elif action == "restore" and status == "removed":
    # A restored member gets their seat back.
    m["status"] = "active"
```

Make it remember whether they ever signed in, and every path passes:

```python
    m["status"] = "active" if m["signed_in"] else "invited"
```

The bug is left in on purpose, so the sample keeps something to find.

## Without testwalk

```sh
python3 app.py --port 8080 &
statewalk gen members.kdl --out out/features
statewalk run members.kdl out/features --driver "python3 driver.py" --refusals   # the driver finds the app at MEMBERS_URL, default http://127.0.0.1:8080
```
