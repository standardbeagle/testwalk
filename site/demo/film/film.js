// The film as a function of time: show(t) draws the frame at t seconds. Times come from build/timeline.json (when each
// line is spoken), everything shown from data.json.
const [data, { lines: L, chapters, captions, end }] = await Promise.all(['data.json', 'build/timeline.json'].map((f) => fetch(f).then((r) => r.json())));
await document.fonts.ready;
const $ = (s) => document.querySelector(s), { diagram } = data;
const AMBER = '#ffd166', BLUE = '#6ec3ff', GREEN = '#6bcb77', RED = '#ff6262', IDLE = '#4d546e';
const ease = (x) => (x = Math.max(0, Math.min(1, x)), x * x * (3 - 2 * x));
const ramp = (t, at, over = 0.4) => ease((t - at) / over);
const during = (t, a, b, over = 0.4) => Math.min(ramp(t, a, over), 1 - ramp(t, b - over, over));
const mix = (a, b, p) => a + (b - a) * p;
const esc = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;');

// ---- the pieces on the page ----
$('#nav').innerHTML = chapters.map((c) => `<span>${c.title}</span>`).join('');
const colour = (line) => esc(line).replace(/(\/\/.*|^\s*#.*|  # .*)|("[^"]*")|\b(def|return|if|else|elif|and|state|action|move|roles|machine|instance)\b/g,
	(m, c, s, k) => `<span class="${c ? 'c' : s ? 's' : 'k'}">${m}</span>`);
function panel(id, file, { height, rows, term } = {}) {
	const el = document.createElement('div'); el.className = `panel${term ? ' term' : ''}`; el.id = id;
	el.innerHTML = `<div class="file">${file}</div><div class="body"></div>`; $('#panels').append(el);
	if (height) el.style.height = `${height}px`;
	if (rows) el.lastChild.innerHTML = rows.map((r) => `<div>${colour(r)}</div>`).join('');
	return el;
}
const code = (id, file, text, height) => Object.assign(panel(id, file, { height, rows: text.split('\n') }), { rows: text.split('\n') });
const model = code('model', 'members.kdl', data.code.model, 830), adapter = code('adapter', 'driver.py', data.code.adapter, 830), test = code('test', 'test_app.py', data.code.test);
test.style.top = '480px';
const terms = {}; for (const [id, top, height, left, width] of [['unit', 120, 320, 50, 850], ['check', 120, 285, 50, 850], ['run', 120, 830, 50, 1820], ['fixed', 480, 470, 50, 850]]) {
	terms[id] = panel(`t-${id}`, 'samples/members', { height, term: true }); Object.assign(terms[id].style, { top: `${top}px`, left: `${left}px`, width: `${width}px` });
}
const diff = panel('diff', 'app.py'); {
	const [head, note, was] = data.code.app.split('\n');
	diff.lastChild.innerHTML = `<div>${colour(head)}</div><div>${colour(note)}</div><div class="del">${colour(was)}</div><div class="add">${colour(`${was} if m["signed_in"] else "invited"`)}</div>`;
}
const failure = panel('failure', 'the first of the 42 FAIL lines, split into its parts'); {
	const [, name, differed, path, where, repro] = data.failure.match(/^FAIL models (.*?) \([\d.]+ s\): state-mismatch: (.*?); path: (.*?) \((.*?)\) — repro: (.*)$/);
	failure.lastChild.outerHTML = `<dl><dt>scenario</dt><dd>${esc(name)}</dd><dt>differs</dt><dd style="color:${RED};font-weight:700">${differed}</dd><dt>path</dt><dd style="color:${AMBER}">${path}</dd><dt>at</dt><dd>${where}</dd><dt>rerun</dt><dd>${esc(repro)}</dd></dl>`;
	Object.assign(failure.style, { left: '150px', width: '1620px', top: '190px' });
}
const gen = panel('gen', 'statewalk gen members.kdl', { height: 830, rows: data.names });
gen.insertAdjacentHTML('beforeend', `<div class="tally">${[['transitions', 'single transitions'], ['pairs', 'pairs of transitions'], ['refusals', 'refusal scenarios']].map(([k, d]) => `<div><strong>${data.kinds[k]}</strong>${d}</div>`).join('')}</div>`);
const story = panel('story', 'the sample’s own page, in a browser · http://127.0.0.1/ (signed in as Sally)');
story.lastChild.outerHTML = `<img alt=""><div class="rec"></div>`;
// The races chapter: two lanes, one per tman process, and the five steps of the scenario in the order the driver forced.
const R = data.races, LANES = { r1: 0, s1: 1 }, laneName = [['A: the run’s own tman', 'its runner'], ['B: a sweep', 'any other tman command, here tman list']];
const raceSteps = R.fixed.steps.map((s, i) => ({ ...s, x: 440 + i * 312, lane: LANES[s.instance] }));
const WORDS = { start: ['start', 'tman run'], killHeld: ['kill', 'tman kill; the runner is held at runner.final'], read: ['read', 'reads the record (running); held at reap.loaded'], runnerWrites: ['write', 'the runner writes killed, exit 75, and exits'], resume: ['continue', 'the sweep goes on with its copy'] };
$('#lanes').innerHTML = laneName.map(([n, d], i) => `<rect x="0" y="${30 + i * 230}" width="1820" height="190" rx="14" fill="#171a24" stroke="#2e3346"/><text x="24" y="${90 + i * 230}" style="text-anchor:start">${n}</text><text class="small" x="24" y="${122 + i * 230}" style="text-anchor:start">${d}</text>`).join('')
	+ raceSteps.map((s, i) => `<g id="rs${i}" opacity="0"><rect x="${s.x - 115}" y="${58 + s.lane * 230}" width="230" height="134" rx="12" fill="#1f2333" stroke="#4d546e" stroke-width="3"/><text class="mono" x="${s.x}" y="${96 + s.lane * 230}" text-anchor="middle">${i + 1}. ${WORDS[s.action][0]}</text><foreignObject x="${s.x - 108}" y="${108 + s.lane * 230}" width="216" height="80"><div xmlns="http://www.w3.org/1999/xhtml" style="font:400 18px/1.3 Inter;color:#aab0c4;text-align:center">${WORDS[s.action][1]}</div></foreignObject></g>`).join('')
	+ raceSteps.slice(1).map((s, i) => `<path id="ra${i}" d="M${raceSteps[i].x + 115} ${125 + raceSteps[i].lane * 230} C${raceSteps[i].x + 145} ${125 + raceSteps[i].lane * 230} ${s.x - 145} ${125 + s.lane * 230} ${s.x - 115} ${125 + s.lane * 230}" fill="none" stroke="#6d7390" stroke-width="3" opacity="0"/>`).join('')
	+ ['p1', 'p2'].map((id) => `<g id="${id}" opacity="0"><rect width="150" height="34" rx="8" fill="${AMBER}"/><text x="75" y="24" style="font:700 19px Inter;fill:#0f1117;text-anchor:middle">⏸ held</text></g>`).join('');
const verdictOf = (b) => { const r = b.steps.at(-1).run; return `${r.state} · exit ${r.exit ?? '?'}`; };
const seamTable = () => { // "plain build: reap.loaded x0, ..." and "seams build: ..." as one table, a row per pause point
	const count = (l) => Object.fromEntries(l.split(': ')[1].split(', ').map((p) => p.split(' x')));
	const [plain, seams] = R.seams.map(count);
	return ['pause point      ordinary build   test build', ...Object.keys(plain).map((n) => `${n.padEnd(17)}${plain[n].padEnd(17)}${seams[n]}`)];
};
const raceOut = (k) => [R[k].summary, ...R[k].failure.filter((l) => !/^(state-mismatch|at: )/.test(l))].join('\n');
$('#builds').innerHTML = `<div id="b-intro"><h3>What tman should record</h3><div class="say">tman kill &lt;run&gt; asks a run to stop.<br>Its record should then read <b>killed, exit 75</b>.<br>In one run of its models, on a busy machine, it read <b style="color:${RED}">exit 130</b>.</div></div>`
	+ `<div id="b-check"><h3>statewalk check race-outcome.kdl <span style="font-weight:400;color:var(--dim)">(recorded)</span></h3><div class="out">${esc(R.check.join('\n'))}</div></div>`
	+ [['before', 'tman with the fix taken out of the sweep', RED], ['fixed', 'tman main (PR #50)', GREEN]].map(([k, title, c]) => `<div id="b-${k}"><h3>${title} <span style="font-weight:400;color:var(--dim)">(recorded)</span></h3><div class="verdict" style="color:${c}">${esc(verdictOf(R[k]))}</div><div class="out">${esc(raceOut(k))}</div></div>`).join('')
	+ `<div id="b-seams"><h3>Pause point names in each build of tman <span style="font-weight:400;color:var(--dim)">(recorded)</span></h3><div class="out">${esc([...seamTable(), 'SeamsCompiledOutTests: ' + R.seamtest[0].replace(/ - Tman.*$/, '').replace(/\s+/g, ' ')].join('\n'))}</div></div>`
	+ `<div id="b-bt"><h3>BeagleTerm, pull request #411 (open)</h3><div class="say" style="font-size:25px">Seven races in the fleet manager, found by code review.<br>Each fix has a model. Five of the models are driven through pause points: on main with only the pause points added they fail, and with the fixes they pass.</div><div class="out" style="margin-top:10px">github.com/standardbeagle/beagle-term/pull/411</div><div class="say" style="font-size:24px;margin-top:14px">How to model and drive races: <b>dev.standardbeagle.com/testwalk/models/races</b></div></div>`;
const NAMES = [...diagram.actions, 'observe'];
const handlers = document.createElement('div'); handlers.className = 'panel'; handlers.id = 'handlers'; handlers.style.height = '830px'; $('#panels').append(handlers);
handlers.innerHTML = `<h2></h2><div class="name"></div>${NAMES.map((n) => `<div class="row"><b>${n}()</b><span class="dots"></span><u></u></div>`).join('')}<p style="font:400 22px/1.4 Inter;color:var(--dim);margin-top:24px"></p>`;
$('#cover').innerHTML = `<span></span>${diagram.edges.map(() => '<i></i>').join('')}`;
$('#grid .cells').innerHTML = '<i></i>'.repeat(36);

const defs = `<defs><marker id="tip" viewBox="0 0 10 10" refX="5" refY="5" markerWidth="5.5" markerHeight="5.5" orient="auto"><path d="M1 1 L9 5 L1 9 Z" style="fill:context-stroke;stroke:none"/></marker></defs>`;
$('#diagram').innerHTML = defs + diagram.edges.map((e) => `<g class="edge" id="${e.id}"><path d="${e.d}" marker-end="url(#tip)"/><text x="${e.label.x}" y="${e.label.y}">${e.action}</text></g>`).join('')
	+ `<path id="wrong" d="${data.bug}" marker-end="url(#tip)" stroke="${RED}" stroke-width="6" stroke-dasharray="15 12"/>`
	+ diagram.nodes.map((n) => `<g class="node" id="n-${n.name}"><rect x="${n.x - n.w / 2}" y="${n.y - n.h / 2}" width="${n.w}" height="${n.h}" rx="14"/><text x="${n.x}" y="${n.y + 10}">${n.name}</text></g>`).join('')
	+ ['should', 'did'].map((id) => `<g class="tag" id="${id}"><rect height="44" rx="10"/><text y="30"></text></g>`).join('')
	+ `<g id="ghost"><circle r="25" fill="${AMBER}33" stroke="${AMBER}" stroke-width="4" stroke-dasharray="7 6"/></g><g id="token"><rect x="-36" y="-22" width="72" height="44" rx="22"/><text y="8" style="fill:#0f1117;font:700 21px 'JetBrains Mono'">jeff</text></g>`;
const node = Object.fromEntries(diagram.nodes.map((n) => [n.name, { ...n, el: $(`#n-${n.name}`) }]));
const edge = Object.fromEntries(diagram.edges.map((e) => { const el = $(`#${e.id}`), p = el.querySelector('path'); return [e.id, { ...e, el, p, len: p.getTotalLength() }]; }));
const wrong = { p: $('#wrong'), len: $('#wrong').getTotalLength(), to: 'Active' };
const rest = (n) => [node[n].x - node[n].w / 2 + 30, node[n].y - node[n].h / 2 - 8];
function along(e, from, to, p) { // from a state's corner, along the arrow, to the next state's corner
	const q = (d) => { const { x, y } = e.p.getPointAtLength(d * e.len); return [x, y]; };
	const [a, b, k] = p < 0.18 ? [rest(from), q(0), p / 0.18] : p > 0.82 ? [q(1), rest(to), (p - 0.82) / 0.18] : [null, null, (p - 0.18) / 0.64];
	return a ? [mix(a[0], b[0], ease(k)), mix(a[1], b[1], ease(k))] : q(k);
}

// ---- a frame's state, gathered by the chapters and drawn at the end ----
let N, E, S;
const FULL = { x: 148, y: 100, k: 1.34 }, SIDE = { x: 940, y: 150, k: 0.785 };
const light = (map, id, c, p) => { if (p > (map[id]?.p ?? 0)) map[id] = { c, p }; };
const linkTo = [];
function link(panelEl, row, scroll, target, c, p) { linkTo.push({ panelEl, row, scroll, target, c, p }); }
const mid = (e) => { const { x, y } = e.p.getPointAtLength(e.len / 2); return [x, y]; };

function rowsOf(p, test) { return p.rows.flatMap((r, i) => (test(r) ? [i] : [])); }
function mark(p, i, c, on) { const el = p.lastChild.children[i]; if (on > 0) { el.style.background = `${c}${Math.round(on * 38).toString(16).padStart(2, '0')}`; el.style.borderLeftColor = `${c}${Math.round(on * 255).toString(16).padStart(2, '0')}`; } }
function wipe(p) { for (const el of p.lastChild.children) { el.style.background = ''; el.style.borderLeftColor = 'transparent'; } }
const bodyOf = (p) => p.querySelector('.body');
const scrollTo = (p, px) => { if (!p.classList.contains('term')) px = Math.round(px / 31) * 31; bodyOf(p).style.transform = `translateY(${-px}px)`; };
const rowY = (p, i) => p.lastChild.children[i].offsetTop + p.lastChild.children[i].offsetHeight / 2;
const limit = (p) => Math.max(0, p.lastChild.scrollHeight - (p.clientHeight - p.firstChild.offsetHeight));

/** A step of a pass: the action is called, the member moves, then observe reads where it landed. `at`..`at + d`. */
function step(t, s, at, d) {
	const p = (t - at) / d; if (p < 0) return;
	const move = ease((p - 0.1) / 0.45), seen = ease((p - 0.6) / 0.12), c = s.agrees ? GREEN : RED;
	S.token = s.agrees ? along(edge[s.edge], s.from, s.model, move) : along(wrong, s.from, s.app, move);
	S.tokenOn = 1;
	if (p < 1 || !s.agrees) { light(E, s.edge, AMBER, 1); S.active = { name: p < 0.58 ? s.action : 'observe', c: p < 0.58 ? AMBER : BLUE }; }
	if (!s.agrees) { S.ghost = along(edge[s.edge], s.from, s.model, move); S.wrong = move; if (seen > 0) { N[s.model] = { c: AMBER, p: seen }; N[s.app] = { c: RED, p: seen }; } S.tokenColour = seen > 0.5 ? RED : '#fff'; }
	else if (seen > 0) N[s.model] = { c: p < 1 ? BLUE : GREEN, p: p < 1 ? seen : 0.75 };
	S.verdict = { s, seen, c, p: Math.min(1, p * 5) };
}

const TAP = 0.6; // how long typing a command takes
function replay(el, rec, t, at, speed = 1) {
	const typed = Math.max(0, (t - at) / TAP), body = el.lastChild, now = (t - at - TAP - 0.15) * speed;
	const out = rec.out.filter(([s]) => s <= now).map(([, text]) => text).join('');
	body.innerHTML = `<div><span class="c">$</span> ${esc(rec.command.slice(0, Math.ceil(typed * rec.command.length)))}</div>` + out.replace(/\n$/, '').split('\n').map((l) => `<div${/^-+$/.test(l) ? ' class="rule"' : ''}>${esc(l)
		.replace(/^FAIL/, '<span class="bad">FAIL</span>').replace(/expected Invited, observed Active/, '<span class="bad">$&</span>').replace(/\b(\d{2,} failed|fail$)/g, '<span class="bad">$1</span>').replace(/(\bok$|^OK$|\d{2,} passed)/g, '<span class="ok">$1</span>')}</div>`).join('');
	scrollTo(el, limit(el));
}

function coverage(upto) { // arrows walked, in the order the passes walk them
	const seen = new Set(); for (const s of upto) seen.add(s.edge); return seen;
}

// ---- the chapters ----
const passAt = [['p1'], ['p2'], ['p3'], ['p4'], ['p5', 'p6', 'p7']].map((ids, i) => {
	const { steps } = data.passes[i];
	if (ids.length === steps.length) return steps.map((s, j) => ({ ...s, at: L[ids[j]].s + (j ? 0 : 0.9), d: j === 2 ? 2 : 1.75 }));
	const { s, e } = L[ids[0]], d = (e - s - 0.5) / steps.length; return steps.map((x, j) => ({ ...x, at: s + 0.4 + j * d, d }));
});
const allSteps = passAt.flat();

const scenes = {
	bug(t, a, b) {
		const first = data.passes[4].steps, p = ramp(t, L.b5.s - 0.2, 0.9); S.pose = p;
		// Sally and Jeff in the app's page: the screenshot and Jeff's record after each of her steps.
		const shot = t < L.s1.s + 1.6 ? 0 : t < L.s2.s + 1.4 ? 1 : t < L.s3.s + 1.6 ? 2 : 3, kept = data.story.steps[shot];
		const img = story.querySelector('img'); if (!img.src.endsWith(kept.shot)) img.src = `capture/${kept.shot}`;
		story.querySelector('.rec').innerHTML = kept.record ? `GET /members/jeff → ${esc(JSON.stringify(kept.record))}`.replace(/"status":"active"|"signed_in":false/g, (m) => (shot === 3 && t > L.s4.s ? `<b>${m}</b>` : m)) : 'Jeff is not a member yet.';
		S.hide = 1 - ramp(t, L.b2.s - 0.5, 0.5);
		if (t < L.b5.s - 0.3) { step(t, first[0], L.b2.s, 1.7); step(t, first[1], L.b2.s + 1.75, 1.8); step(t, first[2], L.b3.s + 0.2, 2); if (S.verdict) S.verdict = null; S.active = null; S.tokenOn = ramp(t, L.b2.s - 0.3); S.token ??= rest('None'); S.tags = ramp(t, L.b4.s + 0.2); }
		S.show = { story: during(t, a, L.b2.s - 0.2), unit: during(t, L.b5.s, b - 0.1), test: during(t, L.b6.s - 0.1, b - 0.1) };
		replay(terms.unit, data.terminal.unit, t, L.b5.s + 0.1);
		const good = data.passes[2].steps, rows = rowsOf(test, (r) => r.includes('change(')), w = (L.b6.e - L.b6.s) / 4;
		const lit = t > L.b6.s && t < L.b7.s;
		if (lit) { S.tokenOn = 1; S.token = rest('Invited');
			good.slice(1).forEach((s, i) => { const at = L.b6.s + 0.5 + i * w; step(t, s, at, w); mark(test, rows[i], GREEN, ramp(t, at)); if (t > at + w) light(E, s.edge, GREEN, 1); }); S.active = null; S.verdict = null; }
		if (t >= L.b7.s) { const q = ramp(t, L.b7.s + 0.2); light(E, first[0].edge, RED, q); light(E, first[1].edge, RED, q); S.wrong = q; N.RemovedInvite = { c: RED, p: q }; N.Active = { c: RED, p: q }; }
	},
	model(t, a, b) {
		S.pose = 1; const states = rowsOf(model, (r) => /^ {4}state /.test(r)), moves = rowsOf(model, (r) => /^ {8}move /.test(r));
		const inA = L.m2.s + 0.3, dA = (L.m2.e - inA) / states.length, inB = L.m3.s + 0.4, dB = (L.m3.e - inB) / moves.length;
		S.drawn = {}; S.placed = {};
		states.forEach((i, j) => { const at = inA + j * dA, name = model.rows[i].match(/"(\w+)"/)[1]; S.placed[name] = ramp(t, at); const on = during(t, at, at + dA + 0.3, 0.25); mark(model, i, BLUE, on); light(N, name, BLUE, on); });
		moves.forEach((i, j) => { const at = inB + j * dB, [, from, to] = model.rows[i].match(/from="(\w+)" to="(\w+)"/), act = model.rows.slice(0, i).findLast((r) => r.includes('action ')).match(/"(\w+)"/)[1]; const id = `${act}-${from}-${to}`; S.drawn[id] = ramp(t, at, 0.5); const on = during(t, at, at + dB + 0.3, 0.25); mark(model, i, AMBER, on); light(E, id, AMBER, on); });
		const max = limit(model), down = max * ease((t - inB) / (L.m3.e - inB)), back = ramp(t, L.m4.s - 0.1, 0.8);
		const toState = Math.min(max, rowY(model, states[5]) - 300), toMove = Math.min(max, rowY(model, moves[4]) - 420), half = ramp(t, (L.m4.s + L.m4.e) / 2, 0.8);
		scrollTo(model, mix(down, mix(toState, toMove, half), back));
		if (t > L.m4.s) { const q = during(t, L.m4.s + 0.3, L.m5.s); const apart = [states[5], ...moves.filter((i) => /RemovedInvite/.test(model.rows[i]))]; apart.forEach((i) => mark(model, i, AMBER, q)); N.RemovedInvite = { c: AMBER, p: q }; N.Removed = { c: BLUE, p: q }; light(E, 'restore-RemovedInvite-Invited', AMBER, q); light(E, 'restore-Removed-Active', BLUE, q); }
		S.show = { model: during(t, a, L.m5.s + 0.1), check: during(t, L.m5.s, b - 0.1) };
		replay(terms.check, data.terminal.check, t, L.m5.s + 0.1);
		S.grid = during(t, L.m5.s + 0.6, b - 0.1); S.gridFill = (t - L.m5.s - 1.2) / 2.6;
	},
	adapter(t, a, b) {
		S.pose = 1; S.show = { adapter: during(t, a, b - 0.1) };
		const row = (name) => rowsOf(adapter, (r) => r.startsWith(`def ${name}(`))[0];
		const down = ramp(t, L.a6.s - 0.1, 1) * limit(adapter); scrollTo(adapter, down);
		const serve = (name, from, to) => { const on = during(t, from, to, 0.35); if (on <= 0) return; const i = row(name); mark(adapter, i, AMBER, on); mark(adapter, i + 1, AMBER, on);
			Object.values(edge).filter((e) => e.action === name).forEach((e) => { light(E, e.id, AMBER, on); link(adapter, i, down, mid(e), AMBER, on); }); };
		serve('invite', L.a2.s + 0.1, L.a3.s); const w = (L.a4.s - L.a3.s) / 3; ['sign_in', 'suspend', 'reactivate'].forEach((n, i) => serve(n, L.a3.s + i * w, L.a3.s + (i + 1) * w + 0.2));
		serve('remove', L.a4.s + 0.1, L.a5.s); serve('restore', L.a5.s + 0.1, L.a6.s);
		for (const n of diagram.actions) { const at = { invite: L.a3.s, sign_in: L.a3.s + w, suspend: L.a3.s + 2 * w, reactivate: L.a4.s, remove: L.a5.s, restore: L.a6.s }[n]; if (t > at) Object.values(edge).filter((e) => e.action === n).forEach((e) => light(E, e.id, GREEN, 0.75 * ramp(t, at))); }
		const i = row('observe'), words = rowsOf(adapter, (r) => /^ {4}"\w+": /.test(r)), in6 = L.a6.s + 1, on6 = during(t, in6, L.a7.s, 0.4); [i, i + 1, i + 2].forEach((j) => mark(adapter, j, BLUE, on6));
		const each = (L.a7.s - in6 - 1.6) / words.length;
		words.forEach((r, j) => { const at = in6 + 1.4 + j * each, word = adapter.rows[r].match(/"(\w+)": "(\w+)"/); const to = Object.values(node).filter((n) => n.name === word[2] || n.shows === word[2]); const on = during(t, at, at + each + 0.15, 0.25); mark(adapter, r, BLUE, on); to.forEach((n) => { light(N, n.name, BLUE, Math.max(on, 0.75 * ramp(t, at + 0.2))); link(adapter, r, down, [n.x - n.w / 2, n.y], BLUE, on); }); });
		if (t > in6 + 0.6) light(N, 'None', BLUE, 0.75 * ramp(t, in6 + 0.6));
		const all = ramp(t, L.a7.s); if (all > 0) { for (const e in edge) light(E, e, AMBER, all); for (const n of diagram.actions) mark(adapter, row(n), AMBER, all); mark(adapter, i, BLUE, all); }
	},
	passes(t, a, b) {
		S.pose = 1; S.show = { gen: during(t, a, L.p1.s - 0.1), handlers: during(t, L.p1.s - 0.1, b - 0.1) };
		if (t < L.p1.s) { // each step on its own, then each pair of steps one member can take
			const steps = t - L.p0.s - 1.6, pairsIn = t - L.p0.s - 4.6; scrollTo(gen, Math.max(0, steps) * 150);
			if (steps > 0 && pairsIn < 0) light(E, diagram.edges[Math.floor(steps / 3 * diagram.edges.length) % diagram.edges.length].id, AMBER, 1);
			if (pairsIn >= 0) data.pairs[Math.floor(pairsIn / 0.42) % data.pairs.length].forEach((id) => light(E, id, AMBER, 1));
			[...gen.lastChild.children].forEach((el, j) => { el.style.opacity = ramp(t, L.p0.s + [1.6, 4.4, 5.6][j]); }); return; }
		const now = passAt.findLastIndex((p) => t >= p[0].at - 0.4), done = allSteps.filter((s) => t >= s.at + s.d * 0.12), walked = coverage(allSteps.filter((s) => t >= s.at + s.d * 0.55));
		for (const id of walked) light(E, id, GREEN, 0.7);
		const hold = now >= 0 ? passAt[now] : []; hold.forEach((s) => step(t, s, s.at, s.d)); if (now >= 0 && !S.token) { S.token = rest('None'); S.tokenOn = ramp(t, hold[0].at - 0.4); }
		const last = allSteps.at(-1), over = t >= last.at + last.d * 0.7; if (over) S.tags = ramp(t, L.p8.s);
		S.cover = { p: during(t, L.p1.s, b - 0.1), n: walked.size, bad: over };
		if (t >= L.p8.s) S.active = null;
		S.pass = { now, done: Object.fromEntries(NAMES.map((n) => [n, n === 'observe' ? allSteps.filter((s) => t >= s.at + s.d * 0.6).length : done.filter((s) => s.action === n).length])) };
	},
	run(t, a, b) {
		S.pose = 1; S.hide = 1 - ramp(t, L.r4.s, 0.5);
		S.show = { run: during(t, a, L.r3.s), failure: during(t, L.r3.s, L.r4.s - 0.1), handlers: during(t, L.r4.s, b - 0.1) };
		replay(terms.run, data.terminal.run, t, L.r1.s + 0.1);
		if (t > L.r2.s) for (const el of terms.run.lastChild.children) { const key = /42 failed, 0 not/.test(el.textContent); el.style.opacity = key ? 1 : mix(1, 0.35, ramp(t, L.r2.s)); if (key) el.style.background = `${RED}22`; }
		S.totals = t >= L.r4.s - 0.1 ? ease((t - L.r4.s - 0.2) / 2) : null;
		if (S.totals !== null) for (const e in edge) light(E, e, GREEN, 0.6);
	},
	fix(t, a, b) {
		S.pose = 1; S.show = { diff: during(t, L.f1.s - 0.2, b - 0.1), fixed: during(t, L.f2.s - 0.1, b - 0.1) };
		replay(terms.fixed, data.terminal.fixed, t, L.f2.s + 0.1);
		diff.lastChild.children[3].style.opacity = ramp(t, L.f1.s + 1.6); diff.lastChild.children[2].style.opacity = 1;
		const steps = data.passes[4].steps.map((s) => ({ ...s, app: s.agrees ? s.app : 'Invited', agrees: true })), d = 1.5; // the fixed run passed this scenario
		if (t < L.f2.s) { const q = during(t, L.f1.s, L.f2.s); S.wrong = q; N.Active = { c: RED, p: q }; N.RemovedInvite = { c: IDLE, p: 0 }; }
		if (t >= L.f3.s - 0.6) { steps.forEach((s, i) => step(t, s, L.f3.s + i * d, d)); S.token ??= rest('None'); S.active = null; for (const s of steps) if (t > L.f3.s + steps.indexOf(s) * d + d) light(E, s.edge, GREEN, 1); if (S.verdict) S.verdict.p *= 1 - ramp(t, b - 0.5); }
	},
	races(t, a, b) {
		S.hide = 1; S.pose = 1; S.racesOn = ramp(t, a + 0.1);
		const at = [L.c5.s, L.c5.s + 2.6, L.c6.s, L.c7.s, L.c8.s];
		raceSteps.forEach((s, i) => { const on = ramp(t, at[i]); $(`#rs${i}`).setAttribute('opacity', on); if (i) $(`#ra${i - 1}`).setAttribute('opacity', on); });
		$('#rs1 rect').setAttribute('stroke', t > at[1] && t < at[3] ? AMBER : '#4d546e'); $('#rs2 rect').setAttribute('stroke', t > at[2] && t < at[4] ? AMBER : '#4d546e');
		const pin = (id, i, on) => { const s = raceSteps[i]; $(id).setAttribute('opacity', on); $(id).setAttribute('transform', `translate(${s.x - 75},${20 + s.lane * 230})`); };
		pin('#p1', 1, during(t, at[1] + 0.3, at[3] + 0.4)); pin('#p2', 2, during(t, at[2] + 0.3, at[4] + 0.4));
		$('#rs4 foreignObject div').textContent = t >= L.c9.s ? 'the sweep re-reads under the lock, sees killed, and leaves it' : WORDS.resume[1];
		const last = $('#rs4 rect'); if (t > L.c8.s + 3) last.setAttribute('stroke', t < L.c9.s ? RED : GREEN);
		const show = (id, from, to) => { const on = t >= from && t < to; $(id).style.display = on ? 'block' : 'none'; $(id).style.opacity = on ? ramp(t, from) * during(t, a, b) : 0; };
		show('#b-intro', a, L.c3.s); show('#b-check', L.c3.s, L.c5.s);
		show('#b-before', L.c8.s + 4, L.c10.s); show('#b-fixed', L.c9.s + 0.5, L.c11.s);
		show('#b-seams', L.c10.s, b + 1); show('#b-bt', L.c11.s, b + 1);
	},
	yours(t) { S.hide = 1; S.pose = 1; S.numbers = during(t, L.y1.s - 0.2, L.y2.s - 0.1); S.yours = ramp(t, L.y2.s - 0.1); },
};

function show(t) {
	N = {}; E = {}; S = { pose: 0, show: {}, hide: 0 }; linkTo.length = 0; [model, adapter, test].forEach(wipe);
	const i = Math.max(0, chapters.findLastIndex((c) => t >= c.s - 0.35)), c = chapters[i], until = chapters[i + 1] ? chapters[i + 1].s - 0.35 : end;
	scenes[c.id](t, c.s - 0.3, until);
	[...$('#nav').children].forEach((el, j) => el.classList.toggle('on', j === i));
	for (const el of $('#panels').children) el.style.opacity = S.show[el.id.replace('t-', '')] ?? 0;
	$('#caption').textContent = captions.findLast((x) => t >= x.s && t < x.e + 0.12)?.text ?? '';

	const pose = ['x', 'y', 'k'].reduce((o, k) => ({ ...o, [k]: mix(FULL[k], SIDE[k], S.pose) }), {});
	$('#diagram').style.transform = `translate(${pose.x}px,${pose.y}px) scale(${pose.k})`; $('#diagram').style.opacity = 1 - S.hide;
	for (const [id, e] of Object.entries(edge)) { const on = E[id] ?? { p: 0 }, drawn = S.drawn?.[id] ?? 1; e.p.setAttribute('stroke', on.p > 0 ? `color-mix(in srgb, ${on.c} ${on.p * 100}%, ${IDLE})` : IDLE); e.p.setAttribute('stroke-width', mix(3, 6, on.p)); e.el.style.opacity = drawn; e.el.lastChild.style.fill = on.p > 0 ? `color-mix(in srgb, ${on.c} ${on.p * 100}%, #aab0c4)` : '#aab0c4'; }
	for (const n of Object.values(node)) { const on = N[n.name] ?? { p: 0, c: IDLE }, r = n.el.firstChild; r.setAttribute('stroke', `color-mix(in srgb, ${on.c} ${on.p * 100}%, ${IDLE})`); r.setAttribute('stroke-width', mix(2.5, 5, on.p)); r.setAttribute('fill', `color-mix(in srgb, ${on.c} ${on.p * 20}%, #1a1d27)`); n.el.style.opacity = S.placed?.[n.name] ?? 1; }
	const put = (id, at, on) => { $(id).style.opacity = on; if (at) $(id).setAttribute('transform', `translate(${at})`); };
	put('#token', S.token, S.tokenOn ?? 0); $('#token rect').setAttribute('fill', S.tokenColour ?? '#fff'); put('#ghost', S.ghost, S.ghost ? 1 : 0);
	wrong.p.style.opacity = S.wrong ? 1 : 0; wrong.p.style.clipPath = ''; if (S.wrong) wrong.p.setAttribute('stroke-dashoffset', 0), wrong.p.style.opacity = S.wrong;
	for (const [id, n, text, col] of [['#should', 'Invited', 'model: should be here', AMBER], ['#did', 'Active', 'app: is here', RED]]) { const el = $(id), w = text.length * 12.4 + 26; el.style.opacity = S.tags ?? 0; el.setAttribute('transform', `translate(${node[n].x - w / 2},${node[n].y - 122})`); el.firstChild.setAttribute('width', w); el.firstChild.setAttribute('fill', col); el.lastChild.setAttribute('x', w / 2); el.lastChild.textContent = text; }

	[...$('#links').children].forEach((p, j) => { const l = linkTo[j]; p.style.opacity = l?.p ?? 0; if (!l) return; const y = l.panelEl.offsetTop + l.panelEl.firstChild.offsetHeight + rowY(l.panelEl, l.row) - l.scroll, x = 900, tx = pose.x + l.target[0] * pose.k, ty = pose.y + l.target[1] * pose.k; p.setAttribute('stroke', l.c); p.setAttribute('d', `M${x} ${y} C${x + 90} ${y} ${mix(x, tx, 0.5)} ${ty} ${tx} ${ty}`); });

	const v = S.verdict; $('#verdict').style.opacity = v ? v.p : 0;
	if (v) { const shown = node[v.s.model].shows; $('#says').innerHTML = `<small>the model says</small>${v.s.model}${shown ? ` <span style="font-size:20px;color:var(--dim)">(shown as ${shown})</span>` : ''}`; $('#says').style.borderColor = AMBER; $('#shows').innerHTML = `<small>observe reads</small>${v.seen > 0 ? v.s.app : '…'}`; $('#shows').style.borderColor = BLUE; $('#same').innerHTML = `<small>&nbsp;</small>${v.seen > 0.5 ? (v.s.agrees ? 'same' : 'different') : ''}`; Object.assign($('#same').style, { borderColor: v.seen > 0.5 ? v.c : 'transparent', color: v.c, flex: '0 0 190px' }); }
	$('#cover').style.opacity = S.cover?.p ?? 0; if (S.cover) { $('#cover span').textContent = `${S.cover.n} of 9 arrows walked`; [...$('#cover').querySelectorAll('i')].forEach((el, j) => { el.style.background = j < S.cover.n ? (S.cover.bad && j === 8 ? RED : GREEN) : '#2e3346'; }); }
	$('#grid').style.opacity = S.grid ?? 0; if (S.grid) [...$('#grid .cells').children].forEach((el, j) => { el.style.opacity = 0.14 + 0.86 * ease((S.gridFill * 14 - (j % 6) - Math.floor(j / 6)) / 2); });
	$('#numbers').style.opacity = S.numbers ?? 0; $('#races').style.opacity = S.racesOn ?? 0; $('#yours').style.opacity = S.yours ?? 0;

	if (S.pass || S.totals != null) {
		const pass = S.pass?.now >= 0 ? data.passes[S.pass.now] : null;
		handlers.querySelector('h2').textContent = S.pass ? (pass ? `Pass ${S.pass.now + 1} of 5 shown` : 'The adapter’s functions') : 'Calls over the whole run';
		handlers.querySelector('.name').textContent = S.pass ? (pass ? `${pass.name}${pass.steps.length > pass.name.split(', then ').length ? `, reached by ${pass.steps.slice(0, pass.steps.length - pass.name.split(', then ').length).map((s) => s.action).join(' → ')}` : ''}` : '') : `${data.scenarios} scenarios: single transitions, pairs of transitions, and refusal scenarios`;
		[...handlers.querySelectorAll('.row')].forEach((row, j) => { const n = NAMES[j], c = n === 'observe' ? BLUE : AMBER, on = S.active?.name === n; const [b, dots, u] = row.children; b.style.color = c; row.style.background = on ? `${c}2e` : 'transparent'; row.style.boxShadow = on ? `inset 0 0 0 2px ${c}` : 'none';
			if (S.pass) { const k = S.pass.done[n]; dots.innerHTML = `<i style="background:${c}"></i>`.repeat(k); u.textContent = k ? `× ${k}` : ''; }
			else { const total = n === 'observe' ? data.observes : data.calls[n]; dots.innerHTML = `<i style="background:${c};border-radius:6px;height:22px;width:${total / data.observes * S.totals * 100}%"></i>`; u.textContent = Math.round(total * S.totals).toLocaleString('en'); } });
		handlers.querySelector('p').textContent = S.pass ? (pass ? 'Each dot is one call. The counts add up over the passes so far.' : '') : S.totals < 1 ? 'Counting the calls as the run makes them.' : `${data.performs.toLocaleString('en')} action calls and ${data.observes.toLocaleString('en')} observes, counted by a proxy between statewalk and the adapter.`;
	}
}
window.show = show; window.end = end; show(0); window.ready = true;
