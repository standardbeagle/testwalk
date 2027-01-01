// The take: what the picture does while each line is spoken.
import {run, speak} from '../speak.mjs';

const quick = {ms: 240, after: 40};  // the hand keeps up with the voice
const app = 'http://127.0.0.1:8392';
const post = async (path, role, body = '{}') => { const r = await fetch(app + path, {method: 'POST', headers: {'X-Role': role, 'Content-Type': 'application/json'}, body}); if (!r.ok) throw new Error(`${path}: ${r.status}`); };
const use = (which) => post(`/stage/app/${which}`, '');
/** Starts from an empty team and does Sally's steps to Jeff over the app's API. */
const sally = async (...steps) => { await post('/reset', 'owner'); for (const s of steps) await (s === 'invite' ? post('/members', 'owner', '{"id":"jeff"}') : post(`/members/jeff/${s}`, 'owner')); };
/** The take stops when the app shows Jeff in another state than the film says. */
const jeff = async (status, signedIn) => { const m = await (await fetch(`${app}/members/jeff`)).json(); if (m.status !== status || m.signed_in !== signedIn) throw new Error(`the app has jeff as ${JSON.stringify(m)}, the film says ${status}`); };

export async function setup(d) {
	await use('app'); await sally('invite', 'remove', 'restore');
	await jeff('active', false);
	await d.page.waitForFunction(() => document.body.dataset.ready === '1');
	await d.page.evaluate(() => document.fonts.ready);
	await run(d, 'say', 'hook'); await run(d, 'app', true); await run(d, 'show', 'app');
	await d.hideCursor();
}

export default async function (d) {
	const frame = d.page.frameLocator('#frame');
	let at = await speak(d, 'hook');
	await at(.12); await run(d, 'ring', 'td.status, td.no'); d.sfx('thud'); d.beat('active');
	await at.done();

	await sally(); await run(d, 'app', false);
	await run(d, 'steps', 'app-path', [['Invite', 'invited'], ['Remove', 'removed'], ['Restore', 'active, <em>should be invited</em>', 'wrong']]);
	at = await speak(d, 'how');
	await d.type(frame.locator('input[name=id]'), 'jeff', quick);
	await at(.2); await d.click(frame.locator('#invite button'), quick); await frame.locator('td.status', {hasText: 'invited'}).waitFor(); await run(d, 'step', 'app-path', 0);
	await at(.36); await d.click(frame.locator('button[data-do=remove]'), quick); await frame.locator('td.status', {hasText: 'removed'}).waitFor(); await run(d, 'step', 'app-path', 1);
	await at(.54); await d.click(frame.locator('button[data-do=restore]'), quick); await frame.locator('td.status', {hasText: 'active'}).waitFor(); await jeff('active', false); await run(d, 'step', 'app-path', 2); await run(d, 'ring', 'td.status'); d.sfx('thud');
	await at.done(); await d.hideCursor();

	at = await speak(d, 'tests'); await run(d, 'show', 'tests');
	await run(d, 'tests', Math.min(1400, at.ms * .4)); d.sfx('tick');
	await at(.5); await run(d, 'restoreTests');
	await at.done();

	await run(d, 'model'); at = await speak(d, 'model'); await run(d, 'show', 'model');
	run(d, 'draw', at.ms * .4); await at(.5); await run(d, 'mark'); d.sfx('pop');
	await at.done();

	await run(d, 'grid'); await run(d, 'found'); at = await speak(d, 'walk'); await run(d, 'show', 'walk');
	await at(.22); await run(d, 'walk', at.ms * .26); await run(d, 'output'); d.sfx('thud'); d.beat('walked');  // the output line stands until the steps are named
	await at(.76); await run(d, 'show', 'found');
	for (let i = 0; i < 3; i++) { await at(.79 + .07 * i); await run(d, 'step', 'found-path', i); d.sfx('tick'); }
	await at(.96); await run(d, 'verdict'); d.sfx('pop');
	await at.done(); await d.sleep(500);

	await run(d, 'fix'); at = await speak(d, 'fix'); await run(d, 'show', 'fix');
	await use('fixed'); await sally('invite', 'remove', 'restore'); await jeff('invited', false); await run(d, 'app', true);  // the fixed app, off camera
	await at(.36); await run(d, 'rewalk', at.ms * .2); d.beat('fixed');
	await at(.72); await run(d, 'show', 'app'); await at(.78); await run(d, 'ring', 'td.status', true); d.sfx('chime');
	await at.done(); await d.sleep(300);
}
