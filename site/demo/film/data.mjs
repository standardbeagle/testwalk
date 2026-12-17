// capture/ -> data.json: what the film shows, all of it from the sample's own files and the run capture.sh kept.
// Each pass is a scenario statewalk generated, found in its feature files and matched to the requests and replies the
// adapter really exchanged; a pass that did not happen, or a step that answered otherwise, stops the build.
import fs from 'node:fs';
import { layout, arrow } from '../../src/lib/lifecycle.mjs';

const here = new URL('.', import.meta.url), read = (p) => fs.readFileSync(new URL(p, here), 'utf8');
const sample = (f) => read(`../../../samples/members/${f}`);
const recorded = (f) => JSON.parse(read(`capture/${f}.json`));
const need = (ok, why) => { if (!ok) throw new Error(why); };

need(read('capture/members.mmd') === sample('members.mmd'), 'samples/members/members.mmd is not what statewalk check writes');
const diagram = layout(sample('members.mmd'));

// The scenarios, by the actions they take.
const scenarios = ['transitions', 'pairs'].flatMap((f) => read(`capture/features/${f}.feature`).split('Scenario: ').slice(1).map((text) => ({
	name: text.split('\n')[0], steps: [...text.matchAll(/^\s+Do (\w+) on (\w+) as (\w+)/gm)].map(([, action, member, actor]) => ({ action, member, actor })),
})));

// What the adapter was asked and answered, split at each reset.
const runs = [], calls = {}; let observes = 0;
for (const line of read('capture/trace.jsonl').trim().split('\n')) {
	const { request: q, reply: r } = JSON.parse(line);
	if (q.op === 'reset') runs.push([]);
	if (q.op === 'perform') { calls[q.action] = (calls[q.action] ?? 0) + 1; if (r.result === 'done') runs.at(-1).push({ action: q.action, member: q.instance }); }
	if (q.op === 'observe') { observes++; const last = runs.at(-1).at(-1); if (last?.member === q.instance) last.app ??= r.state; }
}

const passes = [['sign_in'], ['sign_in', 'suspend', 'reactivate'], ['sign_in', 'remove', 'restore'], ['sign_in', 'suspend', 'remove'], ['remove', 'restore']].map((rest) => {
	const actions = ['invite', ...rest], same = (steps) => steps.length === actions.length && steps.every((s, i) => s.action === actions[i] && s.member === 'm1');
	const scenario = scenarios.findLast((s) => same(s.steps)), run = runs.find(same);
	need(scenario && run, `no run of ${actions}`);
	let at = 'None';
	return {
		name: scenario.name,
		steps: run.map(({ action, app }) => {
			const edge = diagram.edges.find((e) => e.action === action && e.from === at);
			at = edge.to;
			return { action, edge: edge.id, from: edge.from, model: edge.to, app, agrees: app === (diagram.observed[edge.to] ?? edge.to) };
		}),
	};
});
need(passes.slice(0, 4).every((p) => p.steps.every((s) => s.agrees)), 'an early pass disagreed');
const bug = passes[4].steps.at(-1);
need(!bug.agrees && bug.model === 'Invited' && bug.app === 'Active', 'the last pass is not the restore bug');

// What `statewalk gen` wrote: how many scenarios of each kind, a run of their names, and one member's pairs as arrows.
const kinds = Object.fromEntries(['transitions', 'pairs', 'refusals'].map((f) => [f, read(`capture/features/${f}.feature`).split('\nScenario: ').slice(1).map((x) => x.split('\n')[0])]));
const moveId = (m) => { const [, action, from, to] = m.match(/^(\w+) m1: (\w+) -> (\w+)$/); return `${action}-${from}-${to}`; };
const pairs = kinds.pairs.filter((n) => !n.includes('m2')).map((n) => n.split(', then ').map(moveId));
const total = Object.values(kinds).reduce((n, k) => n + k.length, 0); need(total === 246, `${total} scenarios`);

const terminal = Object.fromEntries(['unit', 'check', 'run', 'fixed'].map((f) => [f, recorded(f)]));
const printed = terminal.run.out.map(([, t]) => t).join('');
need(/204 passed, 42 failed/.test(printed) && terminal.run.exit === 1, 'the run is not 204 passed, 42 failed');
need(/246 passed, 0 failed/.test(terminal.fixed.out.map(([, t]) => t).join('')) && terminal.fixed.exit === 0, 'the fixed run did not pass');

const cut = (text, from, to) => { const a = text.indexOf(from), b = text.indexOf(to, a); need(a >= 0 && b > a, `no "${from}"`); return text.slice(a, b).trimEnd(); };
const driver = sample('driver.py');
fs.writeFileSync(new URL('data.json', here), JSON.stringify({
	diagram, bug: arrow('RemovedInvite', 'Active', 0).d, passes,
	calls, observes, performs: Object.values(calls).reduce((a, b) => a + b, 0), scenarios: total, kinds: Object.fromEntries(Object.entries(kinds).map(([k, v]) => [k, v.length])), names: [...kinds.transitions, ...kinds.pairs.slice(0, 60)], pairs,
	terminal, failure: printed.split('\n').find((l) => l.startsWith('FAIL')),
	code: {
		model: cut(sample('members.kdl'), 'machine "Member"', '\n}\n') + '\n}',
		adapter: cut(driver, 'def invite', '\n\ndef reset').replace(/\n\n\n/g, '\n\n'),
		test: cut(sample('test_app.py'), '    def test_remove_and_restore', '\n\n').replace(/^ {4}/gm, ''),
		app: cut(sample('app.py'), '        elif action == "restore"', '        else:').replace(/^ {8}/gm, ''),
	},
}, null, '\t') + '\n');
console.log('data.json', passes.map((p) => p.name), calls, observes);
