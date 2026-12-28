// The film's own pages (stage/): one scene per take. A line starts with `say`, the picture moves while it is spoken, and
// the take waits for the line's end. All text and figures on the pages come from data/film.json.
const run = (d, fn, ...a) => d.page.evaluate(([f, x]) => window.stage[f](...x), [fn, a]);
/** Speaks a line and gives a function that waits until `share` of it has been spoken; `.done()` waits for its end. */
const speak = (d, id) => {
	const t0 = d.now(), len = d.sayDurs[id] * 1000, end = d.say(id, {wait: false});
	const at = async (share) => { const left = t0 + len * share - d.now(); if (left > 0) await d.sleep(left); };
	at.done = () => end;
	return at;
};

export async function setup(d) {
	await d.page.waitForFunction(() => document.body.dataset.ready === '1');
	await d.page.evaluate(() => document.fonts.ready);
	await d.hideCursor();
}

const scenes = {
	async tests(d) {
		let at = speak(d, 't1');
		await run(d, 'tests'); d.beat('passed'); d.sfx('tick');
		await at.done();
		at = speak(d, 't2');
		await at(.35); await run(d, 'gap');
		await at.done();
	},
	async model(d) {
		let at = speak(d, 'm1');
		const drawn = run(d, 'model');
		await at(.45); await run(d, 'states'); await drawn;
		await at.done();
		at = speak(d, 'm2');
		await at(.2); await run(d, 'quit'); d.sfx('pop'); d.beat('quit');
		await at.done();
	},
	async walk(d) {
		let at = speak(d, 'w1');
		// The last square is filled just before the voice says how many went wrong.
		await run(d, 'walk', 'before', d.sayDurs.w1 * 850 - 350);
		d.beat('walked'); d.sfx('thud');
		await at.done();
		at = speak(d, 'f1');
		await run(d, 'fail');
		const steps = await d.page.evaluate(() => window.stage.D.fail.steps.length);
		for (let i = 0; i < steps; i++) { await at(.12 + .75 * i / steps); await run(d, 'failStep', i); d.sfx('tick'); }
		await at.done();
		at = speak(d, 'f2');
		await run(d, 'verdict'); d.beat('verdict'); d.sfx('thud');
		await at.done();
	},
	async fix(d) {
		const at = speak(d, 'x1');
		await run(d, 'fix');
		await at(.45); await run(d, 'fixRun'); d.sfx('chime'); d.beat('fixed');
		await at.done();
	},
	async race(d) {
		let at = speak(d, 'r1');
		await run(d, 'race');
		await run(d, 'on', ['r1']); await at(.5); await run(d, 'on', ['r2']); await at(.8); await run(d, 'on', ['r3']);
		await at.done();
		at = speak(d, 'r2');
		await at(.1); await run(d, 'on', ['r4']); d.sfx('whoosh'); await at(.5); await run(d, 'on', ['r5']); d.sfx('thud'); d.beat('mistaken'); await at(.8); await run(d, 'on', ['r6']);
		await at.done();
		at = speak(d, 'r3');
		await run(d, 'raceOut'); await at(.55); await run(d, 'raceOk'); d.sfx('chime');
		await at.done();
	},
	async variants(d) {
		let at = speak(d, 'v1');
		await run(d, 'variants'); await at(.55); await run(d, 'variantRun'); d.beat('breaks'); d.sfx('pop');
		await at.done();
		at = speak(d, 'v2');
		await run(d, 'variantLine');
		await at.done();
	},
	async figures(d) {
		let at = speak(d, 'g1');
		await run(d, 'figures'); d.beat('count'); d.sfx('chime');
		await at(.6); await run(d, 'figTime');
		await at.done();
		at = speak(d, 'g2');
		await run(d, 'growth');
		await at.done();
	},
	async first(d) {
		let at = speak(d, 's1');
		await run(d, 'first');
		const files = await d.page.evaluate(() => window.stage.D.first.files.length);
		for (let i = 0; i < files; i++) { await at(.15 + .7 * i / files); await run(d, 'firstFile', i); d.sfx('tick'); }
		await at.done();
		at = speak(d, 's2');
		await run(d, 'firstRun'); d.sfx('pop');
		await at.done();
	},
};

export default async function (d, {scene}) { await scenes[scene](d); await d.sleep(150); }
