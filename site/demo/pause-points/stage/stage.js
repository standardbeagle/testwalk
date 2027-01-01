// The film's pictures: a headline on top, one scene under it. take.mjs calls these; code, output, steps and counts come from
// the runs, through data.json. The job card of the first scene is a drawing.
const D = await (await fetch('data.json')).json();
const $ = (id) => document.getElementById(id);
const wait = (ms) => new Promise((ok) => setTimeout(ok, ms));
const esc = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;');
const WHO = {worker: 'Worker', canceller: 'Cancel'}, DOES = {worker: 'saves it as completed', canceller: 'saves it as cancelled'};
const code = (id, lines, cls = () => '') => { $(id).innerHTML = lines.map((l, i) => `<span class="${cls(l, i)}">${esc(l) || ' '}</span>`).join(''); };
const dots = (id, n, cls) => { $(id).innerHTML = Array.from({length: n}, (_, i) => `<i class="${cls(i)}"></i>`).join(''); };
const reveal = async (els, ms) => { for (const e of els) { e.classList.add('in'); await wait(ms / els.length); } };
/** What a step [does, side, state read] says on its card. */
const text = ([does, side, read = 'running']) => does === 'read' ? `reads the job: ${read}` : does === 'drop' ? 'drops its result' : DOES[side];

window.stage = {
	D,
	say(id) { const h = $('line'); h.textContent = D.screen[id]; h.classList.remove('swap'); void h.offsetWidth; h.classList.add('swap'); },
	show(id) { for (const s of document.querySelectorAll('section')) s.classList.toggle('on', s.id === id); },
	/** The opening's job card. Each step stays: done, press, told, completed. */
	job(step) { $('job').classList.add(step); },
	tests() { $('tests-list').innerHTML = D.names.map((n) => `<li>${esc(n)}<b>passed</b></li>`).join(''); },
	testsIn: (ms) => reveal([...$('tests-list').children], ms),
	plain() { dots('plain-dots', D.plain.length, (i) => D.plain[i] ? 'bad' : 'good'); },
	async plainIn(ms) { await reveal([...$('plain-dots').children], ms); $('plain-count').textContent = `${D.plain.filter(Boolean).length} of ${D.plain.length} failed`; $('plain-count').classList.add('in'); },
	/** Worker and cancel side by side, time running down, in the order `which`: 'trace', the failing run, or 'works', the unit test that cancels first. `held` marks the worker at its pause point. */
	lanes(which, held) {
		this.order = D[which];
		const rows = D[which].map((t, i) => `<li data-side="${t[1]}" data-i="${i}" style="grid-area:${i + 2}/${t[1] === 'worker' ? 1 : 2}">${text(t)}</li>`).join('');
		const hold = held ? '<li class="hold" style="grid-area:3/1/5/2"><span>held at the pause point</span></li>' : '';
		$('lanes-path').innerHTML = ['worker', 'canceller'].map((s, i) => `<li class="head" style="grid-area:1/${i + 1}">${WHO[s]}</li>`).join('') + rows + hold;
		$('lanes-job').className = ''; $('lanes-job').children[1].textContent = 'Running';
	},
	lane(i) {
		const [does, side] = this.order[i], last = i === this.order.length - 1, wrong = last && does === 'save'; $('lanes-path').querySelector(`[data-i="${i}"]`).classList.add('in', ...(last ? [wrong ? 'wrong' : 'fine'] : []));
		if (does === 'save') { $('lanes-job').children[1].textContent = side === 'worker' ? D.observed : D.expected; $('lanes-job').classList.add('told'); $('lanes-job').classList.toggle('bad', wrong); }
		if (does === 'drop') $('lanes-job').classList.add('good');
	},
	hold(on) { const h = $('lanes-path').querySelector('.hold'); h.classList.toggle('in', on); if (!on) h.classList.add('gone'); },
	code() { $('code-label').textContent = 'The worker, when it has finished the job'; code('code-lines', D.point); for (const [i, note] of [[0, 'reads'], [3, 'saves']]) $('code-lines').children[i].dataset.note = note; },
	other() { $('code-other').innerHTML = `The cancel has one too: <code>${esc(D.other)}</code>`; $('code-other').classList.add('in'); },
	/** The file, and beside each part what it says in plain words. */
	model() { code('model-lines', D.model); for (const [i, note] of D.modelNotes) $('model-lines').children[i].dataset.note = note; },
	modelIn: (ms) => reveal([...$('model-lines').children], ms),
	modelRule() { $('model-lines').lastChild.classList.add('hl'); },
	mark() { const l = $('code-lines').children[D.pointAt]; l.className = 'hl'; l.dataset.note = 'pauses'; },
	run() {
		$('run-out').innerHTML = `<div class="cmd in">testwalk</div><div>${esc(D.summary[0]).replace(/(\d+ failed)/, '<b class="bad">$1</b>')}</div>`;
		$('run-path').innerHTML = D.trace.map((t) => `<li><small>${WHO[t[1]]}</small>${text(t)}</li>`).join(''); $('expected').textContent = D.expected; $('observed').textContent = D.observed;
	},
	runOut() { $('run-out').lastChild.classList.add('in'); },
	runStep(i) { $('run-path').children[i].classList.add('in'); },
	verdict() { document.querySelector('.verdict').classList.add('in'); },
	repeat() { $('repeat-rows').innerHTML = D.repeat.map(({pass, fail}, n) => `<li><span>Run ${n + 1}</span><div>${'<i class="bad in"></i>'.repeat(fail)}${'<i class="good in"></i>'.repeat(pass)}</div><b>${fail} fail</b></li>`).join(''); },
	repeatRow(i) { $('repeat-rows').children[i].classList.add('in'); },
	fix() { code('fix-lines', D.fix, (l) => l[0] === '+' ? 'add' : ''); dots('fix-dots', D.figures.scenarios, () => 'good'); $('fix-out').innerHTML = `<div class="cmd in">testwalk</div><div>${esc(D.summary[1]).replace(/(\d+ passed)/, '<b>$1</b>')}</div>`; },
	/** Why the save is refused: whose version is which. Then the run takes its place. */
	copies() { $('fix-copies').innerHTML = D.copies.map(([t, v]) => `<li>${esc(t)}<b>${esc(v)}</b></li>`).join(''); },
	copy(i) { $('fix-copies').children[i].classList.add('in'); },
	async fixIn(ms) { $('fix').classList.add('ran'); await reveal([...$('fix-dots').children], ms); $('fix-out').lastChild.classList.add('in'); },
	fixJob() { $('fix-state').textContent = D.expected; $('fix-job').classList.add('in'); },
	ship() { code('ship-test', D.point, (_, i) => i === D.pointAt ? 'hl' : ''); code('ship-normal', D.point, (_, i) => i === D.pointAt ? 'leaves' : ''); $('ship-check').innerHTML = `<span>${esc(D.names.at(-1))}</span><b>passed</b>`; },
	drop() { $('ship-normal').children[D.pointAt].classList.add('out'); },
	limit() { $('limit-orders').innerHTML = `race.kdl <b>${D.figures.scenarios} scenarios</b>`; code('limit-places', [D.point[D.pointAt], D.other], () => 'hl'); },
	limitIn(i) { $('limit').children[i].classList.add('in'); },
	check() { $('ship-check').classList.add('in'); },
};
document.body.dataset.ready = '1';
