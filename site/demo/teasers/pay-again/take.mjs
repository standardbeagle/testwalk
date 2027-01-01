// The take: what the picture does while each line is spoken.
import {run, speak} from '../speak.mjs';

let D;

export async function setup(d) {
	await d.page.waitForFunction(() => document.body.dataset.ready === '1');
	await d.page.evaluate(() => document.fonts.ready);
	D = await d.page.evaluate(() => window.stage.D);
	await run(d, 'say', 'scene'); await run(d, 'show', 'shop');
	await d.sleep(900);  // the first frame has the headline and the checkout
	await d.hideCursor();
}

export default async function (d) {
	const shop = async (...steps) => { for (const x of steps) await run(d, 'shop', x); };
	let at = await speak(d, 'scene', false);
	await at(.36); await shop('press'); d.sfx('tick');
	await at(.48); await shop('send-1', 'wait');
	await at(.86); await shop('send-2'); d.sfx('tick');
	await at.done();

	at = await speak(d, 'safe'); await at(.2); await shop('keys'); d.sfx('pop');
	await at.done();

	at = await speak(d, 'twice'); await at(.2); await shop('charge-1'); d.sfx('tick');
	await at(.42); await shop('charge-2'); d.sfx('thud'); d.beat('twice');
	await at.done();

	await run(d, 'code', 'rule-code', D.rule); at = await speak(d, 'model'); await run(d, 'show', 'rule');
	await at(.7); await run(d, 'code', 'rule-code', D.rule, D.ruleAt); d.sfx('pop');
	await at.done();

	await run(d, 'ran', D.output); await run(d, 'lanes', D.wrong, D.heads); await run(d, 'lane', 0); await run(d, 'lane', 1);
	at = await speak(d, 'walk'); await run(d, 'show', 'ran');
	await at(.3); await run(d, 'ranOut'); d.sfx('thud'); d.beat('found');
	await at(.58); await run(d, 'say', 'walk-then'); await run(d, 'show', 'lanes');
	for (const [i, share] of [.64, .76, .88, .95].entries()) { await at(share); await run(d, 'lane', i + 2); d.sfx(i === 3 ? 'thud' : 'tick'); }
	await at.done(); await d.sleep(900);

	await run(d, 'code', 'rule-code', D.fix); at = await speak(d, 'fix'); await run(d, 'show', 'rule');
	await at(.26); await run(d, 'lanes', D.right, D.heads); await run(d, 'lane', 0); await run(d, 'lane', 1); await run(d, 'show', 'lanes');
	for (const [i, share] of [.32, .38, .44].entries()) { await at(share); await run(d, 'lane', i + 2); d.sfx('tick'); }
	await run(d, 'once'); await run(d, 'ran', D.passed);
	await at(.52); await run(d, 'say', 'fix-then'); await run(d, 'show', 'ran'); await run(d, 'ranOut'); d.sfx('chime'); d.beat('once');
	await at.done(); await d.sleep(700);
}
