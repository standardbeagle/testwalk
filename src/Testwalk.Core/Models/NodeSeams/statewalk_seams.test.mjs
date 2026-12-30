// The pause points work when they are asked for, and a normal run of this project holds none.
// Run it with `node --test models/seams/statewalk_seams.test.mjs`.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtempSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { arm, at, pointsIn, reset, SeamDirectory, settle, withPoints } from "./statewalk_seams.mjs";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "../..");
// Folders that hold none of the project's own sources. Add yours.
const skip = new Set(["node_modules", "dist", "build", "out", "coverage"]);
// What your release is made of, if a bundler or a compiler makes it: folders or files, from the project's root. The test
// fails when one is missing, so build before it.
const releases = [];

// The pause points' own files and the driver, which use the machinery by right.
const own = [join(root, "models", "seams"), join(root, "models", "driver")];

const CALL = "statewalk.seams";

function* files(folder, all = false) {
  for (const entry of readdirSync(folder, { withFileTypes: true })) {
    const path = join(folder, entry.name);
    if (entry.isDirectory()) {
      if (all || (!skip.has(entry.name) && !own.includes(path) && !entry.name.startsWith("."))) yield* files(path, all);
    } else if (/\.[cm]?[jt]sx?$/.test(entry.name)) yield path;
  }
}

test("no normal run holds a pause point", (t) => {
  const points = [];
  for (const path of files(root)) {
    const source = readFileSync(path, "utf8");
    if (!source.includes("seam")) continue;
    const marks = pointsIn(source);
    assert.deepEqual(marks.wrong, [], `${path}: a pause point is a comment alone on its line, \`// seam: a.dotted.name\`; these lines are not`);
    // The points are comments, so all that a run could hold is a use of the machinery itself.
    assert.ok(!/statewalk[._]seams/.test(source), `${path}: uses statewalk_seams itself; write the point as a comment`);
    const driven = withPoints(source);
    for (const point of marks.points) {
      points.push(point);
      const text = `"${point}"`;
      assert.ok(!source.includes(text), `${path}: a normal run holds ${text}; give the point a name that appears nowhere else`);
      // The same search where the point has to be, so that it cannot pass by looking for the wrong thing.
      assert.ok(driven.includes(CALL) && driven.includes(text), `${path}: ${text} is in no code even with its points, so its absence proves nothing`);
    }
  }
  for (const release of releases) {
    const path = join(root, release);
    for (const file of statSync(path).isDirectory() ? files(path, true) : [path]) {
      const built = readFileSync(file, "utf8");
      // A comment that a compiler keeps is no pause point; a call is.
      for (const trace of [CALL, ...points.map((p) => `"${p}"`)]) assert.ok(!built.includes(trace), `${file}: the release holds ${trace}`);
    }
  }
  if (points.length === 0) t.skip("no pause point in the sources yet");
});

test("an armed point parks and an unarmed one does not", async (t) => {
  t.after(reset);
  arm("test.first");
  const step = (async () => {
    await at("test.other");
    await at("test.first");
    await at("test.first");
  })();
  const parked = await settle(step, 10_000);
  assert.equal(parked.point, "test.first");
  assert.equal((await settle(step, 50)).kind, "blocked");
  parked.release();
  assert.equal((await settle(step, 10_000)).kind, "ended");
});

test("reset releases what is parked and disarms", async (t) => {
  t.after(reset);
  arm("test.reset", -1);
  const step = at("test.reset");
  assert.equal((await settle(step, 10_000)).kind, "parked");
  reset();
  assert.equal((await settle(step, 10_000)).kind, "ended");
  assert.equal((await settle(at("test.reset"), 10_000)).kind, "ended");
});

for (const kind of ["seam", "seam-sync"]) {
  test(`a step in another process parks at a ${kind} through a folder`, async (t) => {
    const place = mkdtempSync(join(tmpdir(), "seams-"));
    const program = join(place, "program.mjs");
    writeFileSync(program, `import { writeSync } from "node:fs";\nwriteSync(1, "read ");\n// ${kind}: test.between\nwriteSync(1, "written");\n`);
    const folder = new SeamDirectory(join(place, "seams"));
    folder.arm("a1", "test.between");
    const register = new URL("./register.mjs", import.meta.url).href;
    const step = spawn(process.execPath, ["--import", register, program], { env: folder.environmentFor("a1"), stdio: ["ignore", "pipe", "inherit"] });
    t.after(() => {
      step.kill();
      rmSync(place, { recursive: true, force: true });
    });
    let said = "";
    step.stdout.on("data", (data) => (said += data));
    const closed = new Promise((done) => step.on("close", done));

    assert.equal((await folder.settle("a1", step, 20_000)).point, "test.between");
    while (said === "") await new Promise((next) => setTimeout(next, 5));
    assert.equal(said, "read ");
    assert.ok(folder.go("a1"));
    assert.equal((await folder.settle("a1", step, 20_000)).kind, "ended");
    await closed;
    assert.equal(said, "read written");
  });
}
