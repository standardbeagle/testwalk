// The take: what the picture does while each line is spoken.
import {run, speak} from '../teasers/speak.mjs';

export async function setup(d) {
	await d.page.waitForFunction(() => document.body.dataset.ready === '1');
	await d.page.evaluate(() => document.fonts.ready);
	await run(d, 'say', 'scene'); await run(d, 'show', 'job');
	await d.sleep(700);  // the first frame has the headline and the job
	await d.hideCursor();
}

export default async function (d) {
	const {D} = await d.page.evaluate(() => ({D: window.stage.D}));
	let at = await speak(d, 'scene', false);
	await at(.3); await run(d, 'job', 'done');
	await at(.55); await run(d, 'job', 'press'); d.sfx('tick');
	await at(.7); await run(d, 'job', 'told'); d.sfx('pop');
	await at(.9); await run(d, 'job', 'completed'); d.sfx('thud'); d.beat('completed');
	await at.done(); await d.sleep(500);

	await run(d, 'tests'); await run(d, 'plain'); at = await speak(d, 'tests'); await run(d, 'show', 'tests'); await run(d, 'testsIn', at.ms * .25); d.sfx('tick');
	await at(.5); await run(d, 'say', 'tests-then'); await run(d, 'show', 'plain'); await run(d, 'plainIn', at.ms * .3); d.beat('comes and goes');
	await at.done();

	await run(d, 'lanes', 'works', false); at = await speak(d, 'why'); await run(d, 'show', 'lanes');
	for (const [i, share] of [.05, .13, .2, .32].entries()) { await at(share); await run(d, 'lane', i); d.sfx('tick'); }
	await at(.41); await run(d, 'say', 'why-then'); await run(d, 'lanes', 'trace', false);
	for (const [i, share] of [.44, .5, .56, .64].entries()) { await at(share); await run(d, 'lane', i); d.sfx(i === 3 ? 'thud' : 'tick'); }
	await at.done();

	await run(d, 'code'); at = await speak(d, 'point'); await run(d, 'show', 'code');
	await at(.17); await run(d, 'mark'); d.sfx('pop'); d.beat('pause point');
	await at(.32); await run(d, 'other');
	await at(.44); await run(d, 'lanes', 'trace', true); await run(d, 'say', 'point-then'); await run(d, 'show', 'lanes'); await run(d, 'lane', 0); await run(d, 'hold', true); d.sfx('tick');
	await at(.53); await run(d, 'lane', 1); await at(.61); await run(d, 'lane', 2); d.sfx('tick');
	await at(.8); await run(d, 'hold', false); await run(d, 'lane', 3); d.sfx('thud');
	await at.done();

	await run(d, 'model'); await run(d, 'run'); await run(d, 'repeat'); at = await speak(d, 'run'); await run(d, 'show', 'model'); await run(d, 'modelIn', at.ms * .14);
	await at(.17); await run(d, 'modelRule'); d.sfx('pop');
	await at(.36); await run(d, 'show', 'run'); await run(d, 'say', 'run-then');
	await at(.56); await run(d, 'runOut'); d.sfx('pop'); d.beat('six fail');
	for (const i of D.trace.keys()) { await at(.6 + .025 * i); await run(d, 'runStep', i); d.sfx('tick'); }
	await at(.7); await run(d, 'verdict');
	await at(.76); await run(d, 'say', 'run-last'); await run(d, 'show', 'repeat');
	for (const i of D.repeat.keys()) { await at(.78 + .03 * i); await run(d, 'repeatRow', i); d.sfx('tick'); }
	d.beat('the same six'); await at.done(); await d.sleep(300);

	await run(d, 'fix'); await run(d, 'copies'); at = await speak(d, 'fix'); await run(d, 'show', 'fix');
	for (const [i, share] of [.2, .3, .56].entries()) { await at(share); await run(d, 'copy', i); d.sfx('tick'); }
	await at(.69); await run(d, 'say', 'fix-then'); await run(d, 'fixIn', at.ms * .16); d.sfx('chime'); d.beat('all pass');
	await at(.88); await run(d, 'fixJob'); d.sfx('pop');
	await at.done(); await d.sleep(600);

	await run(d, 'ship'); at = await speak(d, 'ship'); await run(d, 'show', 'ship');
	await at(.06); await run(d, 'drop'); d.sfx('pop');
	await at(.62); await run(d, 'check'); d.sfx('tick');
	await at.done(); await d.sleep(300);

	await run(d, 'limit'); at = await speak(d, 'limit'); await run(d, 'show', 'limit');
	await run(d, 'limitIn', 0); await at(.68); await run(d, 'limitIn', 1); d.sfx('tick');
	await at.done(); await d.sleep(500);
}
