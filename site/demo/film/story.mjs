// Sally and Jeff in the sample's own page: start the app, do what Sally does in a browser, and keep a screenshot and
// Jeff's record (GET /members/jeff) after each step. node story.mjs <sample dir> <out dir>
import { chromium } from 'playwright';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import net from 'node:net';

const [sample, out] = process.argv.slice(2);
const port = await new Promise((ok) => { const s = net.createServer().listen(0, () => { const p = s.address().port; s.close(() => ok(p)); }); });
const app = spawn('python3', ['app.py', '--port', String(port)], { cwd: sample, stdio: 'inherit' });
const url = `http://127.0.0.1:${port}`;
for (let i = 0; ; i++) { try { await fetch(`${url}/health`); break; } catch { if (i > 100) throw new Error('the app did not start'); await new Promise((ok) => setTimeout(ok, 50)); } }

const browser = await chromium.launch(), page = await browser.newPage({ viewport: { width: 900, height: 470 }, deviceScaleFactor: 2 });
await page.goto(url);
const steps = [];
async function keep(step, action) {
	await action();
	await page.waitForFunction((n) => document.querySelectorAll('#rows tr').length === n, step === 'start' ? 0 : 1);
	if (step !== 'start') await page.waitForFunction((s) => document.querySelector('#rows .status')?.textContent === s, { invited: 'invited', remove: 'removed', restore: 'active' }[step]);
	const shot = `story-${steps.length}.png`;
	await page.screenshot({ path: `${out}/${shot}` });
	const record = step === 'start' ? null : await (await fetch(`${url}/members/jeff`)).json();
	steps.push({ step, shot, record });
}
await keep('start', async () => {});
await keep('invited', async () => { await page.fill('input[name=id]', 'jeff'); await page.click('#invite button'); });
await keep('remove', () => page.click('tr[data-member=jeff] button'));
await keep('restore', () => page.click('tr[data-member=jeff] button'));
fs.writeFileSync(`${out}/story.json`, JSON.stringify({ url: '/', steps }, null, '\t'));
await browser.close(); app.kill();
console.log('story', steps.map((s) => `${s.step}: ${JSON.stringify(s.record)}`).join(' | '));
