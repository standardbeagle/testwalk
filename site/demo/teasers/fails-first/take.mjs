// The take: what the picture does while each line is spoken.
import {run, speak} from '../speak.mjs';

export async function setup(d) {
	await d.page.waitForFunction(() => document.body.dataset.ready === '1');
	await d.page.evaluate(() => document.fonts.ready);
	await run(d, 'suite', true); await run(d, 'say', 'scene'); await run(d, 'show', 'suite');
	await d.sleep(600); await d.hideCursor();
}

export default async function (d) {
	let at = await speak(d, 'scene', false); await run(d, 'play', 0, .45, at.ms);
	await at.done();
	at = await speak(d, 'late'); await run(d, 'play', .45, .85, at.ms * .9); d.beat('late');
	await at(.7); d.sfx('thud'); await at.done();

	at = await speak(d, 'pieces'); await run(d, 'suite'); d.sfx('tick');
	await at(.28); await run(d, 'cut'); d.sfx('pop');
	await at(.55); await run(d, 'say', 'pieces-then'); await run(d, 'order'); d.sfx('pop'); d.beat('order');
	await at.done();

	at = await speak(d, 'early'); await run(d, 'play', 0, .5, at.ms * 1.1);
	await at(.2); d.sfx('thud'); await at(.45); await run(d, 'fixing', at.ms * .5); d.sfx('pop'); d.beat('early');
	await at.done();

	await run(d, 'pairs'); at = await speak(d, 'proof'); await run(d, 'show', 'pairs');
	for (let i = 0; i < 7; i++) { await at(.03 + i * .055); await run(d, 'pair', i); d.sfx('tick'); }
	await at(.64); await run(d, 'say', 'proof-then'); await at(.74); await run(d, 'mark'); d.sfx('pop'); d.beat('proof');
	await at.done(); await d.sleep(600);

	await run(d, 'all'); at = await speak(d, 'all'); await run(d, 'show', 'all');
	for (let i = 0; i < 6; i++) { await at(.01 + i * .05); await run(d, 'allOut', i); d.sfx('tick'); }
	await at(.58); await run(d, 'say', 'all-then'); await run(d, 'desk'); d.sfx('pop');
	await at.done(); await d.sleep(500);
}
