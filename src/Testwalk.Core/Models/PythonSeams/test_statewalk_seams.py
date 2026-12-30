"""The pause points work when they are asked for, and a normal run of this project holds none.
Run it with `python3 models/seams/test_statewalk_seams.py`, or let pytest find it."""
import importlib.util
import os
import subprocess
import sys
import tempfile
import threading
import types
import unittest
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import statewalk_seams as seams  # noqa: E402

ROOT = Path(__file__).resolve().parents[2]
# Folders that hold none of the project's own code. Add yours.
SKIP = {"node_modules", "venv", "env", "site-packages", "__pycache__", "build", "dist"}
# The pause points' own files and the driver, which use the machinery by right.
OWN = {ROOT / "models" / "seams", ROOT / "models" / "driver"}


def sources():
    for folder, folders, files in os.walk(ROOT):
        folders[:] = [f for f in folders if f not in SKIP and Path(folder) / f not in OWN and not f.startswith(".") and not (Path(folder) / f / "pyvenv.cfg").exists()]
        yield from (Path(folder) / f for f in files if f.endswith(".py"))


def words(value):
    """Every name and text a compiled module holds, those of its functions and classes included."""
    if isinstance(value, types.CodeType):
        value = (value.co_names, value.co_consts)
    if isinstance(value, str):
        yield value
    elif isinstance(value, (tuple, frozenset)):
        for part in value:
            yield from words(part)


class NoPausePointInANormalRun(unittest.TestCase):
    def test_no_module_holds_one(self):
        found = 0
        for path in sources():
            data = path.read_bytes()
            if b"seam" not in data:
                continue
            source = importlib.util.decode_source(data)
            points, wrong = seams.points_in(source)
            self.assertEqual([], wrong, f"{path}: a pause point is a comment alone on its line, `# seam: a.dotted.name`; these lines are not")
            normal = set(words(compile(source, str(path), "exec", dont_inherit=True)))
            driven = set(words(compile(seams.with_points(source), str(path), "exec", dont_inherit=True)))
            self.assertFalse([w for w in normal if "statewalk_seams" in w], f"{path}: uses statewalk_seams itself; write the point as a comment")
            for point in points:
                found += 1
                self.assertNotIn(point, normal, f"{path}: a normal run holds {point!r}; give the point a name that appears nowhere else")
                # The same search where the point has to be, so that it cannot pass by looking for the wrong thing.
                self.assertIn(point, driven, f"{path}: {point!r} is in no code even with its points, so its absence proves nothing")
        if not found:
            self.skipTest("no pause point in the sources yet")


class PausePoints(unittest.TestCase):
    def setUp(self):
        self.addCleanup(seams.reset)

    def step(self, *points):
        thread = threading.Thread(target=lambda: [seams.at(p) for p in points], daemon=True)
        thread.start()
        return thread

    def test_an_armed_point_parks_and_an_unarmed_one_does_not(self):
        seams.arm("test.first")
        step = self.step("test.other", "test.first", "test.first")
        parked = seams.settle(step, 10)
        self.assertEqual("parked at test.first", repr(parked))
        self.assertEqual("blocked", seams.settle(step, 0.05).kind)
        parked.parked.release()
        self.assertEqual("ended", seams.settle(step, 10).kind)

    def test_reset_releases_what_is_parked_and_disarms(self):
        seams.arm("test.reset", -1)
        step = self.step("test.reset")
        self.assertEqual("parked", seams.settle(step, 10).kind)
        seams.reset()
        self.assertEqual("ended", seams.settle(step, 10).kind)
        self.assertEqual("ended", seams.settle(self.step("test.reset"), 10).kind)

    def test_a_step_in_another_process_parks_through_a_folder(self):
        with tempfile.TemporaryDirectory() as place:
            program = Path(place) / "program.py"
            program.write_text("print('read', flush=True)\n# seam: test.between\nprint('written', flush=True)\n")
            folder = seams.SeamDirectory(Path(place) / "seams")
            folder.arm("a1", "test.between")
            with subprocess.Popen([sys.executable, seams.__file__, str(program)], env=folder.environment_for("a1"),
                                  stdout=subprocess.PIPE, text=True) as step:
                try:
                    self.assertEqual("parked at test.between", repr(folder.settle("a1", step, 20)))
                    self.assertEqual("read\n", step.stdout.readline())
                    self.assertTrue(folder.go("a1"))
                    self.assertEqual("ended", folder.settle("a1", step, 20).kind)
                    self.assertEqual("written\n", step.stdout.read())
                finally:
                    step.kill()


if __name__ == "__main__":
    unittest.main()
