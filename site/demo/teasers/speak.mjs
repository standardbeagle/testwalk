// What every take uses: a line starts, the picture moves while it is spoken, and the take waits for the line's end.
export const run = (d, fn, ...a) => d.page.evaluate(([f, x]) => window.stage[f](...x), [fn, a]);
/** Speaks a line and shows its headline; gives a function that waits until `share` of it is spoken, and `.done()`. */
export async function speak(d, id, headline = true) {
	const t0 = d.now(), len = d.sayDurs[id] * 1000, end = d.say(id, {wait: false});
	if (headline) await run(d, 'say', id);
	const at = async (share) => { const left = t0 + len * share - d.now(); if (left > 0) await d.sleep(left); };
	at.done = () => end; at.ms = len;
	return at;
}
