// Pause points that let a statewalk race model drive this project's real code through one exact interleaving.
// `testwalk init models ts --seams` wrote this file; it is yours to change. It needs Node 22.15 or later.
//
// A pause point is a comment on a line of its own, between two steps that something else can come between (a row read,
// a request answered, a file closed):
//
//   const row = await db.read(id);
//   // seam: orders.approve.read
//   await db.write(id, approve(row));
//
// In a normal run it is only a comment, and this file is not loaded. Only a process that called install(), or was
// started with register.mjs, turns it into the statement `await at("orders.approve.read");`, so it stands between two
// statements of an async function or of a module's top level (never under an `if` without braces). In a function that is
// not async write `// seam-sync: a.name`: it stops the whole thread, so only a driver in another process can let it go.
// statewalk_seams.test.mjs checks both.
//
// In the driver's own process, for steps that are promises:
//
//   import { arm, install, settle } from "../seams/statewalk_seams.mjs";
//   install();                                            // before the product is imported
//   const orders = await import("../../src/orders.mjs");
//   arm("orders.approve.read");
//   const step = orders.approve(7);
//   const outcome = await settle(step);                   // { kind: "parked", point, release() }, "ended" or "blocked"
//
// For a step in another process, start it with register.mjs and stop it through a folder:
//
//   const folder = new SeamDirectory(path);
//   folder.arm("a1", "orders.approve.read");
//   const step = spawn("node", ["--import", "./models/seams/register.mjs", "app.mjs"], { env: folder.environmentFor("a1") });
//   await folder.settle("a1", step);
//   folder.go("a1");
//
// The folder's files and variables are those of .NET's Statewalk.Seams, so either side can be in another language.
// Sources are changed as Node loads them, so run the driver on the sources: a bundle may have no comment left to find.
import { existsSync, mkdirSync, readdirSync, renameSync, rmSync, writeFileSync } from "node:fs";
import * as nodeModule from "node:module";
import { join, resolve } from "node:path";
import { setTimeout as sleep } from "node:timers/promises";

export const DIRECTORY_VARIABLE = "STATEWALK_SEAMS_DIR";
export const ACTOR_VARIABLE = "STATEWALK_SEAMS_ACTOR";
/** How long a point waits for a driver in another process, so that a dead driver never wedges a product. */
export const MAX_PAUSE_MS = 120_000;
/** How long without a park or an end until a step counts as blocked. */
export const SETTLE_MS = 400;
const POLL_MS = 5;

const NAME = "[A-Za-z0-9_-]+(?:\\.[A-Za-z0-9_-]+)*";
const MARK = new RegExp(`^([ \\t]*)//[ \\t]*seam(-sync)?:[ \\t]*(${NAME})[ \\t]*(?=\\r?$)`, "gm");
const LIKE_A_MARK = /(\/\/|\/\*)[ \t]*seam(-\w+)?:/;

// --- the product's side ---

/** Holds the caller when a driver armed point, until the driver lets it go. */
export async function at(point) {
  if (takeArm(point)) {
    await new Promise((release) => {
      const parked = { kind: "parked", point, release: () => held.delete(parked) && release() };
      held.add(parked);
      pending.push(parked);
    });
    return;
  }
  const hit = takeFile(point);
  if (!hit) return;
  for (const limit = Date.now() + MAX_PAUSE_MS; !existsSync(goOf(hit)) && Date.now() < limit; ) await sleep(POLL_MS);
  leave(hit);
}

/** at() for a function that is not async: it stops the whole thread, so only a folder can arm it. */
export function atSync(point) {
  if (armed.get(point)) throw new Error(`${point} is a seam-sync point: it stops the thread the driver runs on, so arm it through a SeamDirectory`);
  const hit = takeFile(point);
  if (!hit) return;
  const nothing = new Int32Array(new SharedArrayBuffer(4));
  for (const limit = Date.now() + MAX_PAUSE_MS; !existsSync(goOf(hit)) && Date.now() < limit; ) Atomics.wait(nothing, 0, 0, POLL_MS);
  leave(hit);
}

function takeArm(point) {
  const left = armed.get(point) ?? 0;
  if (left > 0) armed.set(point, left - 1);
  return left !== 0;
}

/** Takes this process's arm for point, if there is one: a rename, so exactly one process takes it. */
function takeFile(point) {
  const directory = process.env[DIRECTORY_VARIABLE];
  const actor = process.env[ACTOR_VARIABLE];
  if (!directory || !actor) return null;
  const hit = join(directory, `${actor}.${point}.${process.pid}.hit`);
  try {
    renameSync(join(directory, `${actor}.${point}.arm`), hit);
    return hit;
  } catch {
    return null;
  }
}

const goOf = (hit) => hit.replace(/\.hit$/, ".go");

// The hit first: while it is there, its go beside it says that it was let go.
function leave(hit) {
  rmSync(hit, { force: true });
  rmSync(goOf(hit), { force: true });
}

// --- the driver's side, in the same process ---

const armed = new Map(); // point -> arrivals still to park; negative: every arrival
const held = new Set(); // parked and not released
let pending = []; // parked and not yet returned by settle, oldest first

/** Parks the next n arrivals at point; a negative n parks every arrival, and 0 none. */
export function arm(point, n = 1) {
  checkPoint(point);
  armed.set(point, n);
}

/**
 * Disarms every point and releases all that is parked: what a driver's reset calls between two scenarios. The released
 * steps run on; await the end of each before the next arm(), or one of them parks in the new scenario.
 */
export function reset() {
  armed.clear();
  pending = [];
  for (const parked of [...held]) parked.release();
}

/**
 * Waits until step (a promise) parks or ends, or until ms are over: then it waits for something, a lock that a parked
 * step holds for example. An arrival belongs to the step that was started or released last, so let one step go at a
 * time. Once a blocked step goes on, two run: arm a different point for each. A step that threw has ended; await it for
 * its error.
 */
export async function settle(step, ms = SETTLE_MS) {
  let ended = false;
  Promise.resolve(step).then(() => (ended = true), () => (ended = true));
  for (const limit = Date.now() + ms; ; await sleep(POLL_MS)) {
    await new Promise(setImmediate); // what is ready to run has run
    const late = Date.now() >= limit;
    if (pending.length > 0) return pending.shift();
    if (ended) return { kind: "ended" };
    if (late) return { kind: "blocked" };
  }
}

// --- the driver's side, for steps in other processes ---

/**
 * Pause points across processes, through files in one folder that the driver owns: `<actor>.<point>.arm`: armed;
 * `<actor>.<point>.<pid>.hit`: parked there; `<actor>.<point>.<pid>.go`: let go.
 */
export class SeamDirectory {
  constructor(path) {
    this.path = resolve(path);
    mkdirSync(this.path, { recursive: true });
  }

  /** The environment to start actor's process with: this process's, and the folder and the actor's name. */
  environmentFor(actor) {
    checkActor(actor);
    return { ...process.env, [DIRECTORY_VARIABLE]: this.path, [ACTOR_VARIABLE]: actor };
  }

  /** actor's process stops at each of points, the next time it reaches it. */
  arm(actor, ...points) {
    checkActor(actor);
    points.forEach(checkPoint);
    for (const point of points) writeFileSync(join(this.path, `${actor}.${point}.arm`), "");
  }

  /** The point where actor is parked, or null. */
  parkedAt(actor) {
    return this.#hit(actor)?.split(".").slice(1, -2).join(".") ?? null;
  }

  /** Waits until actor parks or child (a ChildProcess) exits, or until ms are over. */
  async settle(actor, child, ms = SETTLE_MS) {
    for (const limit = Date.now() + ms; ; await sleep(POLL_MS)) {
      const late = Date.now() >= limit;
      if (child.exitCode !== null || child.signalCode !== null) return { kind: "ended" };
      const point = this.parkedAt(actor);
      if (point) return { kind: "parked", point, release: () => this.go(actor) };
      if (late) return { kind: "blocked" };
    }
  }

  /** Lets a parked actor go on. False when it was not parked. */
  go(actor) {
    const hit = this.#hit(actor);
    if (hit) writeFileSync(join(this.path, goOf(hit)), "");
    return hit !== undefined;
  }

  /** Disarms every point and lets every parked process go. */
  reset() {
    for (const file of readdirSync(this.path)) {
      if (file.endsWith(".arm")) rmSync(join(this.path, file), { force: true });
      if (file.endsWith(".hit")) writeFileSync(join(this.path, goOf(file)), "");
    }
  }

  #hit(actor) {
    checkActor(actor);
    // Looked at again after its go: a process that was let go removes the hit first, then the go.
    return readdirSync(this.path).find((file) => file.startsWith(`${actor}.`) && file.endsWith(".hit")
      && !existsSync(join(this.path, goOf(file))) && existsSync(join(this.path, file)));
  }
}

function checkActor(actor) {
  if (!/^[A-Za-z0-9_-]+$/.test(actor)) throw new TypeError(`an actor's name is letters, digits, '_' and '-': '${actor}'`);
}

function checkPoint(point) {
  if (!new RegExp(`^${NAME}$`).test(point)) throw new TypeError(`a point's name is letters, digits, '_' and '-', with dots between: '${point}'`);
}

// --- turning the comments into calls ---

const KEY = "statewalk.seams";

/** The points source marks, and the lines with a comment that looks like a mark and is none. */
export function pointsIn(source) {
  const points = [...source.matchAll(MARK)].map((mark) => mark[3]);
  const wrong = source.replace(MARK, "").split("\n").flatMap((line, i) => (LIKE_A_MARK.test(line) ? [i + 1] : []));
  return { points, wrong };
}

/** source with a call in the place of each mark, on the same line, so that every line keeps its number. */
export function withPoints(source) {
  return source.replace(MARK, (_, indent, sync, point) =>
    `${indent};${sync ? "" : "await "}globalThis[Symbol.for("${KEY}")].${sync ? "atSync" : "at"}("${point}");`);
}

/** Every module loaded from now on has its pause points. Call it before the product is imported. */
export function install() {
  if (globalThis[Symbol.for(KEY)]) return;
  if (!nodeModule.registerHooks) throw new Error(`pause points need Node 22.15 or later; this is ${process.version}`);
  globalThis[Symbol.for(KEY)] = { at, atSync };
  nodeModule.registerHooks({
    load(url, context, nextLoad) {
      const loaded = nextLoad(url, context);
      if (!url.startsWith("file:") || loaded.source == null || loaded.format === "json" || loaded.format === "wasm") return loaded;
      const source = typeof loaded.source === "string" ? loaded.source : new TextDecoder().decode(loaded.source);
      return LIKE_A_MARK.test(source) ? { ...loaded, source: withPoints(source) } : loaded;
    },
  });
}
