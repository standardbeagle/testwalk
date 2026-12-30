"""Pause points that let a statewalk race model drive this project's real code through one exact interleaving.
`testwalk init models python --seams` wrote this file; it is yours to change.

A pause point is a comment on a line of its own, between two steps that something else can come between (a lock
released, a row read, a file closed):

    row = db.read(id)
    # seam: orders.approve.read
    db.write(id, approve(row))

In a normal run it is only a comment: Python compiles it to nothing, and this module is not loaded. Only a process that
called install(), or was started through this file, turns it into a call of at(). In a coroutine write
`# seam-async: orders.approve.read`, so that the event loop goes on. test_statewalk_seams.py checks both.

In the driver's own process, for steps that are threads or tasks:

    import statewalk_seams as seams
    seams.install()                       # before the product is imported
    from shop import orders
    seams.arm("orders.approve.read")
    step = pool.submit(orders.approve, 7)
    seams.settle(step)                    # Outcome("parked", ...), "ended" or "blocked"

For a step in another process, start it through this file and stop it through a folder:

    folder = seams.SeamDirectory(path)
    folder.arm("a1", "orders.approve.read")
    step = subprocess.Popen([sys.executable, seams.__file__, "app.py", "approve", "7"], env=folder.environment_for("a1"))
    folder.settle("a1", step)
    folder.go("a1")

The folder's files and variables are those of .NET's Statewalk.Seams, so either side can be in another language.
"""
import asyncio
import importlib.machinery
import importlib.util
import io
import os
import re
import runpy
import sys
import threading
import time
import tokenize
from pathlib import Path

DIRECTORY_VARIABLE = "STATEWALK_SEAMS_DIR"
ACTOR_VARIABLE = "STATEWALK_SEAMS_ACTOR"
MAX_PAUSE = 120.0  # seconds a point waits for a driver in another process, so that a dead driver never wedges a product
MAX_HELD = 20.0    # seconds a point waits for a driver in its own process: then the step fails, so that a failed driver ends
SETTLE = 0.4       # seconds without a park or an end after which a step counts as blocked
_POLL = 0.005

_MARK = re.compile(r"#\s*seam(-async)?:\s*([A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*)\s*$")
_LIKE_A_MARK = re.compile(r"#\s*seam(-\w+)?:")


# --- the product's side ---------------------------------------------------------------------------------------------

def at(point):
    """Stops the calling thread when a driver armed point, until the driver lets it go."""
    with _changed:
        left = _armed.get(point, 0)
        if left:
            if left > 0:
                _armed[point] = left - 1
            parked = Parked(point)
            _held.add(parked)
            _pending.append(parked)
            _changed.notify_all()
            if not _changed.wait_for(lambda: parked not in _held, MAX_HELD):
                _held.discard(parked)
                raise TimeoutError(f"statewalk seams: parked at {point} and never let go within {MAX_HELD:.0f} s")
            return
    directory, actor = os.environ.get(DIRECTORY_VARIABLE), os.environ.get(ACTOR_VARIABLE)
    if directory and actor:
        _reach(Path(directory), actor, point)


async def at_async(point):
    """at() for a coroutine: the event loop goes on while the point is held."""
    loop = asyncio.get_running_loop()
    done = loop.create_future()

    def hold():
        error = None
        try:
            at(point)
        except TimeoutError as e:
            error = e
        try:
            loop.call_soon_threadsafe(lambda: done.done() or (done.set_exception(error) if error else done.set_result(None)))
        except RuntimeError:
            pass  # the loop has closed, and the coroutine with it

    threading.Thread(target=hold, daemon=True).start()
    await done


def _reach(directory, actor, point):
    pid = os.getpid()
    hit, go = directory / f"{actor}.{point}.{pid}.hit", directory / f"{actor}.{point}.{pid}.go"
    try:
        os.rename(directory / f"{actor}.{point}.arm", hit)  # a rename, so exactly one process takes the arm
    except OSError:
        return
    limit = time.monotonic() + MAX_PAUSE
    while not go.exists() and time.monotonic() < limit:
        time.sleep(_POLL)
    for file in (hit, go):  # the hit first: while it is there, its go beside it says that it was let go
        try:
            file.unlink()
        except OSError:
            pass


# --- the driver's side, in the same process --------------------------------------------------------------------------

_changed = threading.Condition()
_armed = {}     # point -> arrivals still to park; negative: every arrival
_held = set()   # parked and not released
_pending = []   # parked and not yet returned by settle, oldest first


class Parked:
    """One arrival at an armed point, held until release() or reset()."""

    def __init__(self, point):
        self.point = point

    def release(self):
        with _changed:
            _held.discard(self)
            _changed.notify_all()


class Outcome:
    """How a step settled: kind is "parked" (at point, held by parked), "ended" or "blocked"."""

    def __init__(self, kind, parked=None, point=None):
        self.kind, self.parked, self.point = kind, parked, point or (parked.point if parked else None)

    def __repr__(self):
        return f"parked at {self.point}" if self.kind == "parked" else self.kind


def arm(point, n=1):
    """Parks the next n arrivals at point; a negative n parks every arrival, and 0 none."""
    _check_point(point)
    with _changed:
        _armed[point] = n


def reset():
    """Disarms every point and releases all that is parked: what a driver's reset calls between two scenarios. The
    released steps run on; wait for the end of each before the next arm(), or one of them parks in the new scenario."""
    with _changed:
        _armed.clear()
        _pending.clear()
        _held.clear()
        _changed.notify_all()


def settle(step, window=SETTLE):
    """Waits until step (a thread, or a future with done()) parks or ends, or until window is over: then it waits for
    something, a lock that a parked step holds for example. An arrival belongs to the step that was started or released
    last, so let one step go at a time. Once a blocked step goes on, two run: arm a different point for each."""
    ended = step.done if hasattr(step, "done") else lambda: not step.is_alive()
    limit = time.monotonic() + window
    with _changed:
        while True:
            over = "ended" if ended() else "blocked" if time.monotonic() >= limit else None
            if _pending:
                return Outcome("parked", _pending.pop(0))
            if over:
                return Outcome(over)
            _changed.wait(_POLL)


async def settle_async(step, window=SETTLE):
    """settle() for a step that is a task of the running event loop."""
    limit = time.monotonic() + window
    while True:
        outcome = settle(step, 0)
        if outcome.kind != "blocked" or time.monotonic() >= limit:
            return outcome
        await asyncio.sleep(_POLL)


# --- the driver's side, for steps in other processes -----------------------------------------------------------------

class SeamDirectory:
    """Pause points across processes, through files in one folder that the driver owns:
    <actor>.<point>.arm: armed; <actor>.<point>.<pid>.hit: parked there; <actor>.<point>.<pid>.go: let go."""

    def __init__(self, path):
        self.path = Path(path).resolve()
        self.path.mkdir(parents=True, exist_ok=True)

    def environment_for(self, actor):
        """The environment to start actor's process with: this process's, and the folder and the actor's name."""
        _check_actor(actor)
        return {**os.environ, DIRECTORY_VARIABLE: str(self.path), ACTOR_VARIABLE: actor}

    def arm(self, actor, *points):
        """actor's process stops at each of points, the next time it reaches it."""
        _check_actor(actor)
        for point in points:
            _check_point(point)
            (self.path / f"{actor}.{point}.arm").touch()

    def parked_at(self, actor):
        """The point where actor is parked, or None."""
        hit = self._hit(actor)
        return hit and hit.name[len(actor) + 1:].rsplit(".", 2)[0]

    def settle(self, actor, process, window=SETTLE):
        """Waits until actor parks or process (a Popen) exits, or until window is over."""
        limit = time.monotonic() + window
        while True:
            over = "ended" if process.poll() is not None else "blocked" if time.monotonic() >= limit else None
            if over != "ended" and (point := self.parked_at(actor)):
                return Outcome("parked", point=point)
            if over:
                return Outcome(over)
            time.sleep(_POLL)

    def go(self, actor):
        """Lets a parked actor go on. False when it was not parked."""
        hit = self._hit(actor)
        if hit is None:
            return False
        hit.with_suffix(".go").touch()
        return True

    def reset(self):
        """Disarms every point and lets every parked process go."""
        for file in self.path.glob("*.arm"):
            file.unlink(missing_ok=True)
        for hit in self.path.glob("*.hit"):
            hit.with_suffix(".go").touch()

    def _hit(self, actor):
        _check_actor(actor)
        for hit in self.path.glob(f"{actor}.*.hit"):
            # Looked at again after its go: a process that was let go removes the hit first, then the go.
            if not hit.with_suffix(".go").exists() and hit.exists():
                return hit
        return None


def _check_actor(actor):
    if not re.fullmatch(r"[A-Za-z0-9_-]+", actor):
        raise ValueError(f"an actor's name is letters, digits, '_' and '-': {actor!r}")


def _check_point(point):
    if not re.fullmatch(r"[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)*", point):
        raise ValueError(f"a point's name is letters, digits, '_' and '-', with dots between: {point!r}")


# --- turning the comments into calls ---------------------------------------------------------------------------------

def points_in(source):
    """The points source marks, and the lines with a comment that looks like a mark and is none."""
    marks = list(_marks(source))
    return [mark[2] for _, _, mark in marks if mark], [row for row, _, mark in marks if not mark]


def with_points(source):
    """source with a call in the place of each mark, on the same line, so that every line keeps its number."""
    lines = source.split("\n")
    for row, column, mark in _marks(source):
        if mark:
            call = "await __import__('statewalk_seams').at_async" if mark[1] else "__import__('statewalk_seams').at"
            lines[row - 1] = f"{lines[row - 1][:column]}{call}({mark[2]!r})"
    return "\n".join(lines)


def _marks(source):
    """The line and column of each comment that is a mark, with its match, or None when it only looks like one."""
    lines = source.split("\n")
    for token in tokenize.generate_tokens(io.StringIO(source).readline):
        if token.type == tokenize.COMMENT and _LIKE_A_MARK.match(token.string):
            row, column = token.start
            yield row, column, _MARK.match(token.string) if not lines[row - 1][:column].strip() else None


def _is_marked(data):
    return b"seam" in data and re.search(rb"#\s*seam(-async)?:", data) is not None


def install():
    """Every module imported from now on has its pause points. Call it before the product is imported."""
    loader = importlib.machinery.SourceFileLoader
    if getattr(loader.get_code, "statewalk_seams", False):
        return
    normal = loader.get_code

    def get_code(self, fullname):
        path = self.get_filename(fullname)
        data = self.get_data(path)
        if not _is_marked(data):
            return normal(self, fullname)
        # Compiled here and never through __pycache__: a normal run must not find a module with points in it.
        return compile(with_points(importlib.util.decode_source(data)), path, "exec", dont_inherit=True)

    get_code.statewalk_seams = True
    loader.get_code = get_code


def _main(argv):
    """python3 statewalk_seams.py app.py args... | -m module args...: runs a program with its pause points."""
    if not argv or argv == ["-m"]:
        sys.exit("usage: statewalk_seams.py app.py [args...] | -m module [args...]")
    install()
    if argv[0] == "-m":
        sys.path[0] = os.getcwd()
        sys.argv = argv[1:]
        runpy.run_module(argv[1], run_name="__main__", alter_sys=True)
        return
    path = os.path.abspath(argv[0])
    sys.path[0] = os.path.dirname(path)
    sys.argv = argv
    with open(path, "rb") as file:
        source = importlib.util.decode_source(file.read())
    main = type(sys)("__main__")
    main.__file__ = path
    sys.modules["__main__"] = main
    exec(compile(with_points(source), path, "exec", dont_inherit=True), main.__dict__)


if __name__ == "__main__":
    # The points call the module by its name, so the program runs from that copy, not from __main__.
    import statewalk_seams
    statewalk_seams._main(sys.argv[1:])
