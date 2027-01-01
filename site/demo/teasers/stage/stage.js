// The stage of the teasers: a headline on top, one scene under it. A take (<teaser>/take.mjs) calls these; what they show
// comes from the runs, through data.json.
const D = await (await fetch('data.json')).json();
const $ = (id) => document.getElementById(id);
const wait = (ms) => new Promise((ok) => setTimeout(ok, ms));
const esc = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;');
const css = (el, name) => parseFloat(getComputedStyle(el).getPropertyValue(name));
const EMPTY = '#155744', OK = '#74e6a6', BAD = '#ff5c1a';

/** Lays out one empty square per path on a canvas; the function it gives fills them in the order they ran, and counts along. */
function field(canvas, okEl, badEl, paths) {
	const w = canvas.clientWidth, h = canvas.clientHeight, k = devicePixelRatio, n = paths.length;
	canvas.width = w * k; canvas.height = h * k; const cx = canvas.getContext('2d'); cx.scale(k, k);
	let c = 200; while (Math.floor(w / c) * Math.floor(h / c) < n) c -= .5;
	const cols = Math.floor(w / c), gap = c * .16;
	const cell = (i, color) => { cx.fillStyle = color; cx.beginPath(); cx.roundRect((i % cols) * c, Math.floor(i / cols) * c, c - gap, c - gap, c * .16); cx.fill(); };
	for (let i = 0; i < n; i++) cell(i, EMPTY);
	okEl.textContent = badEl.textContent = '0';
	return (ms) => new Promise((ok) => { let done = 0, bad = 0; const t0 = performance.now(), step = () => {
		const to = Math.min(n, Math.round(n * (performance.now() - t0) / ms));
		for (; done < to; done++) { bad += paths[done]; cell(done, paths[done] ? BAD : OK); }
		okEl.textContent = done - bad; badEl.textContent = bad; done < n ? requestAnimationFrame(step) : ok();
	}; requestAnimationFrame(step); });
}
let fill;
const steps = (id, items) => { $(id).innerHTML = items.map(([t, s, cls = '']) => `<li class="${cls}">${esc(t)}${s ? `<small>${s}</small>` : ''}</li>`).join(''); };

window.stage = {
	D,
	say(id) { const h = $('line'); h.innerHTML = esc(D.screen[id]).replace(/\S+-\S+/g, '<span>$&</span>');  // a hyphened word stays on one line
		 h.classList.remove('swap'); void h.offsetWidth; h.classList.add('swap'); },
	show(id) { for (const s of document.querySelectorAll('section')) s.classList.toggle('on', s.id === id); },
	/** Loads the app's page into the window, and waits until it shows its rows. */
	async app(solo) { $('app').classList.toggle('solo', solo); const f = $('frame'); await new Promise((ok) => { f.onload = ok; f.src = '/'; }); await wait(250); f.contentWindow.scrollTo(0, 1e4); $('ring').classList.remove('in'); },
	/** Draws the ring round what `selector` finds in the app's page (from its first to its last match). */
	ring(selector, good = false) {
		const all = [...$('frame').contentDocument.querySelectorAll(selector)].map((e) => e.getBoundingClientRect()), z = css($('app'), '--z'), r = $('ring'); r.classList.toggle('good', good);
		if (!all.length) throw new Error(`the app shows no ${selector}`);
		const x = Math.min(...all.map((b) => b.left)) * z, y = Math.min(...all.map((b) => b.top)) * z, x2 = Math.max(...all.map((b) => b.right)) * z, y2 = Math.max(...all.map((b) => b.bottom)) * z;
		Object.assign(r.style, {left: `${x - 6}px`, top: `${y + 2}px`, width: `${x2 - x + 12}px`, height: `${y2 - y - 4}px`}); r.classList.add('in');
	},
	unring() { $('ring').classList.remove('in'); },
	steps, step(id, i, cls = '') { const li = $(id).children[i]; li.classList.add('in'); if (cls) li.classList.add(cls); },
	async tests(ms) { const el = $('tests-out'); el.innerHTML = D.unit.map((l) => `<div>${esc(l).replace(/ok$/, '<b>ok</b>')}</div>`).join(''); $('tests-n').innerHTML = `0<small>unit tests pass</small>`; const n = $('tests-n').firstChild;
		for (const [i, d] of [...el.children].entries()) { d.classList.add('in'); n.data = i + 1; await wait(ms / D.unit.length); } },
	restoreTests() { for (const d of $('tests-out').children) d.classList.toggle('hl', D.restoreTests.some((t) => d.textContent.startsWith(t + ' '))); },
	/** The model: its lines, and the same as a picture (site/src/lib/lifecycle.mjs lays it out from what statewalk writes). */
	model() {
		$('model-code').innerHTML = `<span>${esc(D.model.lines[0])}</span><span class="hl">${esc(D.model.lines[D.model.mark])}</span>`;
		const {nodes, edges, size} = D.model.picture, lit = D.model.lit, svg = $('states'); svg.setAttribute('viewBox', `0 10 ${size.width} ${size.height - 30}`);
		svg.innerHTML = '<defs><marker id="tip" viewBox="0 0 10 10" refX="5" refY="5" markerUnits="userSpaceOnUse" markerWidth="26" markerHeight="26" orient="auto"><path d="M1 1L9 5L1 9z" fill="#8db8a4"/></marker><marker id="tip-lit" viewBox="0 0 10 10" refX="5" refY="5" markerUnits="userSpaceOnUse" markerWidth="40" markerHeight="40" orient="auto"><path d="M1 1L9 5L1 9z" fill="#ff5c1a"/></marker></defs>'
			+ edges.map((e) => `<g class="g edge" data-e="${e.from}>${e.to}"><path class="e" d="${e.d}" marker-end="url(#tip)"/><text x="${e.label.x}" y="${e.label.y}">${esc(e.action)}</text></g>`).join('')
			+ nodes.map((n) => `<g class="g node" data-n="${n.name}"><rect x="${n.x - n.w / 2}" y="${n.y - n.h / 2}" width="${n.w}" height="${n.h}" rx="14"/><text x="${n.x}" y="${n.y + 10}">${n.name}</text></g>`).join('');
		if (!svg.querySelector(`[data-e="${lit}"]`)) throw new Error(`the model has no arrow ${lit}`);
	},
	async draw(ms) { const all = [...document.querySelectorAll('#states .node'), ...document.querySelectorAll('#states .edge')]; for (const g of all) { g.classList.add('in'); await wait(ms / all.length); } },
	mark() {
		$('model-code').classList.add('in');
		const e = document.querySelector(`#states [data-e="${D.model.lit}"]`); e.classList.add('lit'); e.firstChild.setAttribute('marker-end', 'url(#tip-lit)');
		for (const n of D.model.lit.split('>')) document.querySelector(`#states [data-n="${n}"]`).classList.add('lit');
	},
	grid() { fill = field($('dots'), $('ok'), $('bad'), D.walk); $('walk-out').innerHTML = `<div class="in cmd">testwalk</div><div>${esc(D.output).replace(/(\d+ failed)/, '<b class="bad">$1</b>')}</div>`; },
	output() { $('walk-out').lastChild.classList.add('in'); },
	walk: (ms) => fill(ms),
	found() { steps('found-path', D.path.map((p) => [p])); $('expected').textContent = D.expected; $('observed').textContent = D.observed; },
	verdict() { document.querySelector('.verdict').classList.add('in'); },
	fix() { $('fix-code').innerHTML = D.fix.map((l) => `<span class="${l[0] === '+' ? 'add' : 'del'}">${esc(l)}</span>`).join(''); fill = field($('dots2'), $('ok2'), $('bad2'), D.walk.map(() => 0)); },
	rewalk: (ms) => fill(ms),
	/** Lines of code: `hl` is marked, a line of a diff gets its colour. */
	/** The shop's checkout and the payment service. Each step stays: press, send-1, wait, send-2, keys, charge-1, charge-2. */
	shop(step) { $('shop').classList.add(step); },
	code(id, lines, hl = -1) { $(id).innerHTML = lines.map((l, i) => `<span class="${i === hl ? 'hl' : l[0] === '+' ? 'add' : l[0] === '-' ? 'del' : ''}">${esc(l) || ' '}</span>`).join(''); },
	ran(lines) { $('ran-out').innerHTML = `<div class="in cmd">testwalk</div>${lines.map((l) => `<div>${esc(l).replace(/(violated)/, '<b class="bad">$1</b>').replace(/(1 passed|no error)/, '<b>$1</b>')}</div>`).join('')}`; },
	ranOut() { for (const d of $('ran-out').children) d.classList.add('in'); },
	/** Two requests side by side, time running down: `rows` is [lane, text, charges after it], in the order they happened. */
	lanes(rows, heads) {
		$('lanes-path').innerHTML = heads.map((h, i) => `<li class="head" style="grid-area:1/${i + 1}">${esc(h)}</li>`).join('') + rows.map(([lane, text, n], i) => `<li data-n="${n}" style="grid-area:${i + 2}/${lane}">${esc(text)}</li>`).join('');
		const c = $('lanes-count'); c.className = ''; c.lastChild.textContent = '0';
	},
	lane(i) { const li = $('lanes-path').querySelectorAll('li:not(.head)')[i], c = $('lanes-count'), n = Number(li.dataset.n), was = Number(c.lastChild.textContent); li.classList.add('in');
		if (n > was) { li.classList.add(n > 1 ? 'wrong' : 'charge'); c.lastChild.textContent = n; c.className = n > 1 ? 'bad' : ''; } },
	once() { $('lanes-count').className = 'good'; },
};
document.body.dataset.ready = '1';
