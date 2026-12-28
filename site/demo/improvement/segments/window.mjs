// BeagleTerm's own window, one of the two builds upstream.mjs runs. A scripted stand-in for a coding assistant
// (window/claude) starts work in the background, the user quits it, and the list on the left shows what BeagleTerm makes of
// that. Nothing in the window is drawn by the film: the take checks the words BeagleTerm shows and fails on any other.
import path from 'node:path';

const row = (page) => page.locator('[data-testid="process-row"]').filter({hasText: /claude|bash/i}).last();
const rowText = async (page) => (await row(page).innerText()).replace(/\s+/g, ' ');
const until = async (page, test, what, ms = 15_000) => {
	const end = Date.now() + ms;
	for (;;) {
		const t = await rowText(page);
		if (test(t)) return t;
		if (Date.now() > end) throw new Error(`the row never showed ${what}; it says: ${t}`);
		await page.waitForTimeout(80);
	}
};
const BG = 'working in background';

export async function setup(d, {build}) {
	const h = await import(path.join(process.env.FILM_BT, build, 'scripts/demo-video/lib/beagle.mjs'));
	const page = d.page;
	await h.openApp(page, `http://127.0.0.1:${build === 'before' ? 5391 : 5392}/?auto-session`);
	await h.runCommand(page, '/tile bash', {delay: 0, jitter: 0, wait: false});
	await page.waitForTimeout(3500);
	await h.focusPty(page);
	await page.keyboard.type('claude\n');
	await h.waitScreen(page, /Coding assistant/);
	if (build === 'after') { await page.keyboard.type('Run the tests\n'); await until(page, (t) => t.includes(BG), BG); }
	await page.waitForTimeout(1500);
	await d.stage();
	await d.hideCursor();
	return h;
}

export default async function (d, {build}) {
	const page = d.page;
	if (build === 'before') {
		const line = d.say('h1', {wait: false});
		// Towards the list, with the terminal beside it still in the picture: the story is what the list says of it.
		d.push(row(page), {scale: 1.7, ms: 4000});
		await page.keyboard.type('Run the tests', {delay: 55});
		await page.keyboard.press('Enter');
		await until(page, (t) => t.includes(BG), BG);
		await line;
		const quit = d.say('h2', {wait: false});
		await page.keyboard.type('/exit', {delay: 70});
		await page.keyboard.press('Enter');
		await d.prep.waitScreen(page, /Bye\./);
		d.beat('gone');
		// Longer than the fixed build ever takes, so the row is no longer about to change.
		await d.sleep(900);
		await d.focus(row(page), {scale: 2.1, ms: 900});
		await d.label(row(page), 'Nobody is working here', {tone: 'bad', side: 'bottom'});
		await quit;
		await d.say('h3');
		const t = await rowText(page);
		if (!t.includes(BG)) throw new Error(`the old build was to keep "${BG}"; the row says: ${t}`);
	} else {
		const line = d.say('x2', {wait: false});
		d.push(row(page), {scale: 1.7, ms: 1500});
		await page.keyboard.type('/exit', {delay: 60});
		await page.keyboard.press('Enter');
		await d.prep.waitScreen(page, /Bye\./);
		await d.focus(row(page), {scale: 2.1, ms: 800});
		await until(page, (t) => !t.includes(BG) && !/working/.test(t), 'that the work is over');
		d.beat('clear');
		await d.label(row(page), 'Cleared', {tone: 'good', side: 'bottom'});
		d.sfx('chime');
		await line;
	}
	await d.sleep(300);
}
