// statewalk's side of a Node driver: the JSON lines on stdin and stdout. Nothing here knows the product.
//
// `testwalk init models` wrote it; it is yours to change. A driver is one function per action, `reset` and `observe`,
// each async or not. Each takes the request and answers one of the replies below. An exception is answered as a fault,
// which is never a verdict on the product. Logs go to stderr (console.error): stdout is the protocol. The types are
// JSDoc, so a TypeScript driver with `allowJs` imports this file with them.
import { createInterface } from "node:readline";
import { setTimeout as sleep } from "node:timers/promises";
import { inspect } from "node:util";

/**
 * @typedef {{ id: number, op: string, protocol?: number, model?: string, adapter?: string, fixture?: string,
 *   machine?: string, action?: string, instance?: string, actor?: string, role?: string, args?: Record<string, string>,
 *   expect?: { machine: string, instance: string, from: string, to: string }[], clockBy?: string, clockTo?: string }} Request
 * @typedef {{ result: string, [key: string]: unknown }} Reply
 * @typedef {(request: Request) => Reply | Promise<Reply>} Binding
 */

/** reset has brought the fixture back; or, from observe, the instance's state and its data.
 * @param {string} [state] @param {Record<string, unknown>} [fields] @returns {Reply} */
export const ok = (state, fields = {}) => (state === undefined ? { result: "ok" } : { result: "ok", state, fields });

/** The product performed the action; the fields are the values the model declares with `report`.
 * @param {Record<string, unknown>} [fields] @returns {Reply} */
export const done = (fields = {}) => ({ result: "done", fields });

/** The product refused the action, with its own code. @param {string} code @returns {Reply} */
export const refused = (code) => ({ result: "refused", code });

/** There is no way to try this here: reported as not checked, never as passed. @param {string} message @returns {Reply} */
export const unsupported = (message) => ({ result: "unsupported", message });

/** Reads until holds(value) and returns that value. After `limitMs` it throws, with the last value seen.
 * @template T @param {string} what @param {() => T | Promise<T>} read @param {(value: T) => boolean} holds
 * @param {number} [limitMs] @returns {Promise<T>} */
export async function waitUntil(what, read, holds, limitMs = 10_000) {
  const end = performance.now() + limitMs;
  for (;;) {
    const value = await read();
    if (holds(value)) return value;
    const left = end - performance.now();
    if (left <= 0) throw new Error(`waited ${limitMs / 1000} s for ${what}; last seen: ${inspect(value)}`);
    await sleep(Math.min(20, left));
  }
}

/**
 * A test clock: give the product `clock.now` for its Date.now, `set` it in reset, and serve with advance: clock.advance.
 *
 * A product that acts on the time by itself needs an advance of your own, which calls this one and then waits until the
 * product has acted. So does a model with `clock to="..."`: `set` the clock to the instant it names.
 */
export class Clock {
  #ms;

  /** @param {number | Date} time */
  constructor(time) {
    this.#ms = Number(time);
  }

  now = () => this.#ms;

  /** @param {number | Date} time */
  set = (time) => {
    this.#ms = Number(time);
  };

  /** @type {(request: Request) => Reply} */
  advance = (request) => {
    if (!request.clockBy) return unsupported(`no advance is bound for clock to ${request.clockTo ?? "no stated time"}`);
    this.#ms += duration(request.clockBy);
    return done();
  };
}

/** The ISO 8601 duration a model's clock moves by, such as P7D or PT31S, in ms. Months and years have no fixed length.
 * @param {string} text */
export function duration(text) {
  const parts = /^P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?)?$/.exec(text)?.slice(1);
  if (!parts?.some(Boolean)) throw new Error(`not a duration in weeks, days, hours, minutes and seconds: ${text}`);
  const [weeks, days, hours, minutes, seconds] = parts.map((part) => Number(part ?? 0));
  return Math.round(((((weeks * 7 + days) * 24 + hours) * 60 + minutes) * 60 + seconds) * 1000);
}

/** Answers statewalk until it says bye. `actions` maps the model's action names to their functions.
 * When it resolves, stop what the driver started.
 * @param {{ name: string, actions: Record<string, Binding>, observe: Binding, reset: Binding, advance?: Binding, adapters?: string[] }} driver */
export async function serve({ name, actions, observe, reset, advance, adapters = ["api"] }) {
  /** @param {Request} request @returns {Promise<Reply>} */
  async function answer(request) {
    switch (request.op) {
      case "hello":
        if (request.protocol !== 1) throw new Error(`this driver speaks protocol 1, not ${request.protocol}`);
        return { result: "ok", driver: name, adapters, capabilities: advance ? ["clock"] : [] };
      case "reset":
        return reset(request);
      case "perform": {
        const action = request.action ?? "";
        if (Object.hasOwn(actions, action)) return actions[action](request);
        return unsupported(`${request.machine}.${action} is not bound yet: bind it to the product's public surface`);
      }
      case "advance":
        return advance ? advance(request) : unsupported("this driver cannot move the product's clock");
      case "observe":
        return observe(request);
      case "bye":
        return ok();
      default:
        throw new Error(`unknown op ${request.op}`);
    }
  }

  for await (const line of createInterface({ input: process.stdin })) {
    if (!line.trim()) continue;
    let request, text;
    try {
      request = JSON.parse(line);
      const reply = await answer(request);
      if (!reply?.result) throw new Error(`the binding answered ${inspect(reply)}, which is not a reply`);
      text = JSON.stringify({ ...reply, id: request.id });
    } catch (fault) {
      console.error(fault);
      text = JSON.stringify({ id: request?.id, result: "fault", message: String(fault) });
    }
    process.stdout.write(text + "\n");
    if (request?.op === "bye") break;
  }
}
