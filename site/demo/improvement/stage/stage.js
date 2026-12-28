// The film's own pictures. Everything a scene shows comes from data/film.json, which data.mjs makes from recorded runs.
const D = await (await fetch('data/film.json')).json();
const $ = (id) => document.getElementById(id);
const wait = (ms) => new Promise((ok) => setTimeout(ok, ms));
const esc = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;');
const n = (x) => x.toLocaleString('en-US');

const show = (id) => { for (const s of document.querySelectorAll('section')) s.classList.toggle('on', s.id === id); };
/** Prints a recording's lines: [class, text]. */
async function print(id, lines, gap = 160) {
	const el = $(id); el.replaceChildren();
	for (const [cls, text] of lines) { const d = document.createElement('div'); d.innerHTML = `<span class="${cls}">${esc(text) || '&nbsp;'}</span>`; el.append(d); await wait(cls === 'cmd' ? gap * 3 : gap); }
}
function code(id, lines, marks = {}) {
	$(id).innerHTML = lines.map((l, i) => `<span class="${marks[i] ?? ''}">${esc(l).replace(/(\/\/.*)$/, '<i>$1</i>') || ' '}</span>`).join('');
	return [...$(id).children];
}
const reveal = async (els, gap = 90) => { for (const e of els) { e.classList.add('in'); await wait(gap); } };

// --- the state picture of the first model ---------------------------------------------------------------------------
const box = (x, y, w, t, id, sub = '') => `<g class="g" id="${id}"><rect x="${x}" y="${y}" width="${w}" height="76" rx="12" fill="#0b3b2e" stroke="#8db8a4" stroke-width="2"/><text x="${x + w / 2}" y="${y + (sub ? 34 : 46)}" text-anchor="middle" font-size="23" font-weight="650">${t}</text>${sub ? `<text x="${x + w / 2}" y="${y + 59}" text-anchor="middle" font-size="16" style="fill:#8db8a4">${sub}</text>` : ''}</g>`;
const arrow = (d, id, t, x, y, color = '#8db8a4', anchor = 'start') => `<g class="g" id="${id}"><path d="${d}" fill="none" stroke="${color}" stroke-width="${color === '#8db8a4' ? 3 : 5}" marker-end="url(#m${color === '#8db8a4' ? 'a' : 'b'})"/><text x="${x}" y="${y}" font-size="19" text-anchor="${anchor}" ${color === '#8db8a4' ? '' : 'font-weight="650"'}>${t}</text></g>`;
const heads = (k) => `<defs><marker id="${k}a" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto"><path d="M0 0L10 5L0 10z" fill="#8db8a4"/></marker><marker id="${k}b" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="5" markerHeight="5" orient="auto"><path d="M0 0L10 5L0 10z" fill="#ff5c1a"/></marker></defs>`; // ids are the page's, so each picture has its own
const on = async (ids, gap = 260) => { for (const i of ids) { $(i).classList.add('in'); await wait(gap); } };

// --- the scenario field ----------------------------------------------------------------------------------------------
const cv = $('dots'), cx = cv.getContext('2d');
let grid = null;
function field(total) { // the largest square cell that lets `total` cells fill the canvas
	let c = 200; while (Math.floor(cv.width / c) * Math.floor(cv.height / c) < total) c--;
	return { c, cols: Math.floor(cv.width / c) };
}
function cell(i, color, grow = 0) { const { c, cols } = grid, g = Math.max(2, c * .16) - grow; cx.fillStyle = color; cx.beginPath(); cx.roundRect((i % cols) * c + g / 2, Math.floor(i / cols) * c + g / 2, c - g, c - g, c * .16); cx.fill(); }
const EMPTY = '#0f4636', OK = '#74e6a6', BAD = '#ff5c1a';

window.stage = {
	D, show,
	async tests() { show('tests'); $('tests-n').textContent = n(D.tests.passed); $('tests-l').textContent = D.tests.label; await print('t-tests', D.tests.lines, 220); },
	gap() { $('tests-gap').textContent = D.tests.gap; $('tests-gap').classList.add('in'); },
	async model() {
		const s = $('model-svg');
		s.innerHTML = heads('m') + box(20, 20, 190, 'Working', 'm1', 'its turn') + box(220, 175, 200, 'Background', 'm2', 'a task still runs') + box(20, 340, 190, 'At rest', 'm3', 'nothing runs')
			+ arrow('M165 100 L262 168', 'a1', 'turn ends', 236, 122) + arrow('M110 100 L110 330', 'a2', 'turn ends', 20, 226)
			+ arrow('M300 255 L218 345', 'a3', 'assistant quits', 278, 322, '#ff5c1a');
		show('model'); const lines = code('model-code', D.model.lines); await reveal(lines, 130);
	},
	states: () => on(['m1', 'm2', 'm3', 'a1', 'a2']),
	quit: async () => { const l = [...$('model-code').children]; l.forEach((e, i) => e.classList.add(D.model.hl.includes(i) ? 'hl' : 'dim')); await on(['a3']); },
	/** Which: 'before' or 'after'. ms: how long the field takes to fill; the note says how long the run really took. */
	async walk(which, ms) {
		const w = D.walk[which], total = w.total, bad = new Set(w.failed); grid = field(total);
		$('walk-h').textContent = w.title; $('walk-note').textContent = w.note; $('walk-ok').textContent = $('walk-bad').textContent = '0';
		cx.clearRect(0, 0, cv.width, cv.height); for (let i = 0; i < total; i++) cell(i, EMPTY); show('walk'); await wait(350);
		const t0 = performance.now(); let done = 0, b = 0;
		await new Promise((ok) => { const step = () => {
			const to = Math.min(total, Math.round(total * (performance.now() - t0) / ms));
			for (; done < to; done++) { const f = bad.has(done); if (f) b++; cell(done, f ? BAD : OK, f ? 3 : 0); }
			$('walk-ok').textContent = n(done - b); $('walk-bad').textContent = n(b); done < total ? requestAnimationFrame(step) : ok();
		}; requestAnimationFrame(step); });
	},
	async fail() { $('fail-path').innerHTML = D.fail.steps.map(([t, s]) => `<li>${esc(t)}<small>${esc(s)}</small></li>`).join(''); $('fail-verdict').innerHTML = `<p><b>The model expects</b>${esc(D.fail.expected)}</p><p class="bad"><b>BeagleTerm said</b>${esc(D.fail.observed)}</p>`; $('t-fail').replaceChildren(); show('fail'); await wait(200); },
	failStep: (i) => $('fail-path').children[i].classList.add('in'),
	async verdict() { $('fail-verdict').classList.add('in'); await wait(500); await print('t-fail', D.fail.lines, 160); },
	async fix() { $('fix-h').textContent = D.fix.title; const l = code('fix-code', D.fix.lines, D.fix.marks); $('t-fix').replaceChildren(); show('fix'); await reveal(l, 100); },
	fixRun: () => print('t-fix', D.fix.run, 260),
	race() {
		$('race-h').textContent = D.race.title;
		const life = (x, t, c = '#8db8a4') => `<text x="${x}" y="28" text-anchor="middle" font-size="25" font-weight="650">${t}</text><path d="M${x} 46V490" stroke="${c}" stroke-width="3" stroke-dasharray="3 9"/>`;
		const msg = (id, x1, y1, x2, y2, t, color, dy = -14) => `<g class="g" id="${id}"><path d="M${x1} ${y1}L${x2} ${y2}" stroke="${color}" stroke-width="5" marker-end="url(#r${color === '#ff5c1a' ? 'b' : 'a'})"/><text x="600" y="${(y1 + y2) / 2 + dy}" text-anchor="middle" font-size="24" font-weight="600">${t}</text></g>`;
		$('race-svg').innerHTML = heads('r') + life(330, 'The chat') + life(870, 'The machine it runs on')
			+ msg('r1', 330, 90, 860, 90, 'First try: connect', '#8db8a4')
			+ `<g class="g" id="r2"><text x="300" y="160" text-anchor="end" font-size="24">No answer.</text><text x="300" y="192" text-anchor="end" font-size="24">You press Retry.</text></g>`
			+ msg('r3', 330, 205, 860, 205, 'Second try: connect', '#8db8a4')
			+ msg('r4', 870, 300, 342, 340, 'The first try failed', '#ff5c1a', -22)
			+ `<g class="g" id="r5"><rect x="20" y="300" width="284" height="88" rx="10" fill="#cf2a10"/><text x="162" y="337" text-anchor="middle" font-size="23" font-weight="650" style="fill:#fff">Takes it for the second.</text><text x="162" y="369" text-anchor="middle" font-size="23" font-weight="650" style="fill:#fff">Gives up.</text></g>`
			+ msg('r6', 870, 430, 342, 430, 'Second try: here is your assistant', '#8db8a4');
		show('race');
	},
	on,
	async raceOut() { $('raceout-h').textContent = D.race.outTitle; $('t-race-ok').replaceChildren(); show('raceout'); await print('t-race', D.race.before, 200); },
	raceOk: () => print('t-race-ok', D.race.after, 240),
	async variants() { const l = code('var-code', D.variants.lines, D.variants.marks); $('t-var').replaceChildren(); $('var-line').innerHTML = D.variants.line; show('variants'); await reveal(l, 160); },
	variantRun: () => print('t-var', D.variants.run, 260),
	variantLine: () => $('var-line').classList.add('in'),
	async figures(ms = 1200) {
		$('fig-l').textContent = D.figures.label; $('fig-t').textContent = D.figures.time; $('fig-h').textContent = ''; $('fig-svg').innerHTML = ''; show('figures');
		const t0 = performance.now(); await new Promise((ok) => { const f = () => { const k = Math.min(1, (performance.now() - t0) / ms); $('fig-n').textContent = n(Math.round(D.figures.scenarios * (1 - (1 - k) ** 3))); k < 1 ? requestAnimationFrame(f) : ok(); }; f(); });
	},
	figTime: () => $('fig-t').classList.add('in'),
	async growth() {
		$('fig-h').textContent = D.figures.chart;
		const pts = D.figures.days, W = 720, base = 380, top = 40, max = Math.max(...pts.map((p) => p[1])), step = W / pts.length, bw = step - 14;
		$('fig-svg').innerHTML = `<path d="M0 ${base}H${W}" stroke="#3d6b59" stroke-width="2"/>` + pts.map(([d, v], i) => { const h = (base - top) * v / max, x = i * step + 7; const label = D.figures.named.includes(i);
			return `<g class="g" id="c${i}">${v ? `<path d="M${x} ${base}v${-Math.max(h - 4, 0)}q0 -4 4 -4h${bw - 8}q4 0 4 4v${Math.max(h - 4, 0)}z" fill="#74e6a6"/>` : ''}${label ? `<text x="${x + bw / 2}" y="${base - h - 12}" text-anchor="middle" font-size="25" font-weight="650">${v}</text>` : ''}${i === 0 || i === pts.length - 1 ? `<text x="${i ? x + bw : x}" y="${base + 32}" text-anchor="${i ? 'end' : 'start'}" font-size="20">${d}</text>` : ''}</g>`; }).join('');
		await wait(60); await on(pts.map((_, i) => `c${i}`), 90);
	},
	first() { $('first-h').textContent = D.first.title; $('first-files').innerHTML = D.first.files.map(([b, t, s]) => `<div><b>${esc(b)}</b><small>${esc(t)}</small>${esc(s)}</div>`).join(''); $('t-first').replaceChildren(); show('first'); },
	firstFile: (i) => $('first-files').children[i].classList.add('in'),
	firstRun: () => print('t-first', D.first.run, 200),
};
document.body.dataset.ready = '1';
