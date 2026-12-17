// The members lifecycle as a picture. The states and arrows come from samples/members/members.mmd, which
// `statewalk check` writes from members.kdl (a test keeps the two the same); only where things sit is decided here.
// Used by the docs (Lifecycle.astro), the demo film (demo/film) and the README's diagram check.

export const SIZE = { width: 1210, height: 690 };
const BOX = { w: 220, h: 84 };

// Centre of each state, then how far each arrow bows out and where its label sits from the arrow's middle.
const PLACES = {
	None: [112, 130], Invited: [442, 130], Active: [772, 130], Suspended: [1098, 130],
	RemovedInvite: [442, 590], Removed: [772, 590],
};
const ARROWS = {
	'invite None Invited': { bow: 0, label: [0, -18] },
	'sign_in Invited Active': { bow: 0, label: [0, -18] },
	'suspend Active Suspended': { bow: -92, label: [0, -16] },
	'reactivate Suspended Active': { bow: -92, label: [0, 30] },
	'remove Invited RemovedInvite': { bow: 76, label: [-52, 6] },
	'restore RemovedInvite Invited': { bow: 76, label: [56, 6] },
	'remove Active Removed': { bow: 76, label: [-52, 6] },
	'restore Removed Active': { bow: 76, label: [56, 6] },
	'remove Suspended Removed': { bow: -64, label: [56, 14] },
};

export function parse(mmd) {
	const edges = [], observed = {};
	for (const line of mmd.split('\n')) {
		const move = line.match(/^\s+(\w+) --> (\w+) : (\w+) by (\w+)$/);
		if (move) edges.push({ from: move[1], to: move[2], action: move[3], role: move[4] });
		const note = line.match(/^\s+note right of (\w+) : observed as (\w+)/);
		if (note) observed[note[1]] = note[2];
	}
	const states = [...new Set(edges.flatMap((e) => [e.from, e.to]))];
	return { states, edges, observed, actions: [...new Set(edges.map((e) => e.action))] };
}

const at = (a, c, b, t) => [0, 1].map((i) => (1 - t) ** 2 * a[i] + 2 * t * (1 - t) * c[i] + t ** 2 * b[i]);
const inside = ([x, y], [cx, cy], pad) => Math.abs(x - cx) < BOX.w / 2 + pad && Math.abs(y - cy) < BOX.h / 2 + pad;

/** A bowed arrow from one state's edge to another's: its SVG path and the point half way along. */
export function arrow(from, to, bow) {
	const a = PLACES[from], b = PLACES[to];
	const len = Math.hypot(b[0] - a[0], b[1] - a[1]);
	const side = [-(b[1] - a[1]) / len, (b[0] - a[0]) / len];
	const c = [0, 1].map((i) => (a[i] + b[i]) / 2 + side[i] * bow);
	let s = 0, e = 1;
	while (inside(at(a, c, b, s), a, 3)) s += 0.002;
	while (inside(at(a, c, b, e), b, 13)) e -= 0.002;
	const p = at(a, c, b, s), q = at(a, c, b, e);
	const mid = [0, 1].map((i) => (1 - s) * (1 - e) * a[i] + ((1 - s) * e + s * (1 - e)) * c[i] + s * e * b[i]);
	return { d: `M${p.map((n) => n.toFixed(1))} Q${mid.map((n) => n.toFixed(1))} ${q.map((n) => n.toFixed(1))}`, middle: at(a, c, b, 0.5) };
}

export function layout(mmd) {
	const model = parse(mmd);
	const key = (e) => `${e.action} ${e.from} ${e.to}`;
	const drawn = new Set(Object.keys(ARROWS)), wanted = new Set(model.edges.map(key));
	const stray = [...drawn].filter((k) => !wanted.has(k)).concat([...wanted].filter((k) => !drawn.has(k)))
		.concat(model.states.filter((s) => !PLACES[s]), Object.keys(PLACES).filter((s) => !model.states.includes(s)));
	if (stray.length) throw new Error(`the diagram and the model differ: ${stray.join(', ')} (place them in site/src/lib/lifecycle.mjs)`);
	return {
		...model,
		nodes: model.states.map((name) => ({ name, x: PLACES[name][0], y: PLACES[name][1], ...BOX, shows: model.observed[name] })),
		edges: model.edges.map((e) => {
			const { bow, label } = ARROWS[key(e)];
			const { d, middle } = arrow(e.from, e.to, bow);
			return { ...e, id: key(e).replaceAll(' ', '-'), d, label: { x: middle[0] + label[0], y: middle[1] + label[1] } };
		}),
	};
}

/** The same diagram for a README: GitHub draws Mermaid itself. */
export function mermaid(mmd) {
	const { edges, states, observed } = parse(mmd);
	return ['stateDiagram-v2', '    direction LR', ...edges.map((e) => `    ${e.from} --> ${e.to} : ${e.action}`),
		...states.filter((s) => observed[s]).map((s) => `    note right of ${s} : the app shows "${observed[s].toLowerCase()}" too`)].join('\n');
}
