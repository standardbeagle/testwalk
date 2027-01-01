// What the stage shows, from the runs runs.sh just made:   node data.mjs   ->   out/data.json
// It stops when a run no longer gives what the film says, or when the script says a number that is not one of the figures.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url)), out = path.join(here, 'out'), sample = path.resolve(here, '../../../samples/cancel-race');
const read = (file) => fs.readFileSync(path.join(sample, file), 'utf8').split('\n');
/** What a command printed (../film/record.py kept it), without colours. */
const run = (name) => {
	const r = JSON.parse(fs.readFileSync(path.join(out, 'runs', `${name}.json`), 'utf8'));
	return {...r, text: r.out.map(([, t]) => t).join('').replace(/\x1b\[[0-9;?]*[A-Za-z]/g, '')};
};
const line = (r, re) => { const m = r.text.match(re); assert(m, `${r.command}: no ${re}`); return m[0]; };
const failures = (r) => r.text.split('\n').filter((l) => l.startsWith('{"event":"fail"')).map((l) => JSON.parse(l)).map(({name, message}) => ({name, message})).sort((a, b) => a.name.localeCompare(b.name));
const scenarios = (r) => { const [, pass, fail, not] = r.text.match(/statewalk run race\.kdl: (\d+) passed, (\d+) failed, (\d+) not checked/); assert.equal(not, '0'); return {pass: Number(pass), fail: Number(fail)}; };

// The unit tests as the sample ships, and the plain concurrent test: it must pass and fail, or "sometimes" is not true.
const first = run('testwalk'), fixed = run('fixed');
assert.equal(first.exit, 1); assert.equal(fixed.exit, 0);
const unit = line(first, /^unit  5 tests .*ok$/m), names = [...read('Jobs.Tests/JobTests.cs').join('\n').matchAll(/public void (\w+)\(\)/g)].map((m) => m[1]);
assert.equal(names.length, 5); assert.equal(names[4], 'A_normal_build_carries_no_pause_point');
const plain = run('plain-once').text.trim().split('\n').map((l) => Number(l.match(/^([01]) of 1 lost a write$/)[1]));
assert.equal(plain.length, 60); const lost = plain.reduce((a, b) => a + b); assert(lost >= 6 && lost <= 54, `the plain test failed ${lost} of 60 times`);

// The same failures with the same steps, each of the five times.
const runs = [first, ...[1, 2, 3, 4].map((n) => run(`again-${n}`))], found = runs.map(failures), {pass, fail} = scenarios(first);
for (const [i, f] of found.entries()) { assert.deepEqual(f, found[0], `run ${i + 1} gave other failures`); assert.deepEqual(scenarios(runs[i]), {pass, fail}); }
assert.equal(found[0].length, fail);
const shown = found[0].find((f) => f.name === 'run race.kdl > save worker: Stale -> Lost');
const [, expected, observed, told, steps] = shown.message.match(/^state-mismatch: j1 expected (\w+), observed (\w+), worker expected Lost, observed (\w+); path: (.*?)(?: \(|$)/);
assert.deepEqual([expected, observed, told], ['Cancelled', 'Completed', 'Saved']);
const trace = steps.split(' → ').map((s) => s.match(/^(read|save) on (worker|canceller) as sys$/).slice(1));
assert.deepEqual(trace, [['read', 'worker'], ['read', 'canceller'], ['save', 'canceller'], ['save', 'worker']]);

// With the one-line fix.
const after = scenarios(fixed), all = pass + fail; assert.deepEqual(after, {pass: all, fail: 0});
const diff = fs.readFileSync(path.join(here, 'fix.diff'), 'utf8').split('\n'), added = diff.filter((l) => /^\+ /.test(l)), removed = diff.filter((l) => /^- /.test(l));
assert.equal(added.length, 1); assert.equal(removed.length, 0);

// The version each copy has, by the store's own code: a job starts at 1 and every save adds 1.
assert(read('Jobs/JobStore.cs').some((l) => l.includes('new Job(id, JobState.Running, null, 1)')));
const copies = [['The worker read', 'version 1'], ['After the cancel, the job is', 'version 2'], ['The worker’s save', 'refused']];

// The code on screen is the sample's own.
const actions = read('Jobs/JobActions.cs'), store = read('Jobs/JobStore.cs'), at = actions.findIndex((l) => l.includes('Seams.At("complete.read")')); assert(at > 0);
const dedent = (ls) => { const n = Math.min(...ls.filter((l) => l.trim()).map((l) => l.match(/^ */)[0].length)); return ls.map((l) => l.slice(n)); };
// Shortened for the screen: the comment behind the check, and what Save's answer is turned into.
const point = dedent(actions.slice(at - 2, at + 2)).map((l) => l.replace(/ \/\/ .*$/, '').replace(/ \? Completion\..*$/, ' …'));
const other = actions.find((l) => l.includes('Seams.At("cancel.read")')).trim();
const save = store.findIndex((l) => l.includes('var stored ='));
const fix = dedent([store[save], added[0].slice(1), store[save + 1]]).map((l, i) => `${i === 1 ? '+' : ' '} ${l}`);
// The order that works, as the third unit test runs it: the cancel first, then the worker, which finds the job cancelled.
assert.equal(names[2], 'A_cancelled_job_drops_the_result_that_comes_in_after');
const works = [['read', 'canceller'], ['save', 'canceller'], ['read', 'worker', 'cancelled'], ['drop', 'worker']];
// The model, shortened to what each side does and the rule the failure breaks. Every line is in race.kdl, in this order.
const model = read('race.kdl'), picked = []; let from = 0;
for (const l of ['machine "Worker" {', '    action "read" {', '        move from="Working" to="Read"', '    action "save" {', '        move from="Read" to="Saved" {', 'machine "Canceller" {', '    action "read" {', '        move from="Idle" to="Read"', '    action "save" {', '        move from="Read" to="Confirmed" {', 'invariant "a-confirmed-cancel-holds" "canceller is Confirmed => j1 is Cancelled"']) {
	const i = model.indexOf(l, from); assert(i >= from, `race.kdl has no ${l}`); picked.push(l.replace(/ \{$/, '')); from = i + 1;
}

// Four of the unit tests make the calls of the film; the fifth is the check on the build.
const figures = {tests: names.length, calls: names.length - 1, scenarios: all, failing: fail, runs: runs.length, line: added.length};
const spec = JSON.parse(fs.readFileSync(path.join(here, 'demo.json'), 'utf8')), screen = JSON.parse(fs.readFileSync(path.join(here, 'screen.json'), 'utf8'));
const WORDS = {one: 1, two: 2, three: 3, four: 4, five: 5, six: 6}, known = new Set(Object.values(figures));
for (const text of [...spec.narration.segments.map((s) => s.text.replace(/<#.*?#>/g, '')), ...Object.values(screen)]) {
	for (const [x] of text.matchAll(/\d+/g)) assert(known.has(Number(x)), `"${text}" says ${x}, which is no figure of the runs`);
	for (const [x] of text.toLowerCase().matchAll(/\b(three|four|five|six)\b/g)) assert(known.has(WORDS[x]), `"${text}" says ${x}`);
}
fs.writeFileSync(path.join(out, 'data.json'), JSON.stringify({
	figures, screen, unit, names: names.map((n) => n.replaceAll('_', ' ')), plain, point, pointAt: 2, other, trace, works, model: picked, modelNotes: [[0, 'Worker: reads, then saves'], [5, 'Cancel: reads, then saves'], [9, 'Rule: a confirmed cancel stays cancelled']], copies, expected, observed,
	summary: [line(first, /race\.kdl: \d+ passed, 6 failed.*$/m), line(fixed, /race\.kdl: 24 passed.*$/m)],
	// Each run as its counts; that the failures are the same ones, with the same steps, was compared above.
	repeat: runs.map((r) => scenarios(r)), fix,
}, null, 1) + '\n');
console.log(JSON.stringify(figures), `plain test failed ${lost} of 60`);
