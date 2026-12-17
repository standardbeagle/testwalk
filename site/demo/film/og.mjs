// The site's share image, site/public/og.png (1200 x 630): the landing page's lifecycle diagram, drawn by the built
// site itself, beside the failing line from the sample's run. Run after `npm run build` in site/:
//   node site/demo/film/og.mjs
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import net from 'node:net';
import { chromium } from 'playwright';

const site = new URL('../../', import.meta.url).pathname;
const data = JSON.parse(fs.readFileSync(new URL('data.json', import.meta.url)));
const mismatch = data.failure.match(/state-mismatch: (\w+ expected \w+, observed \w+)/)?.[1];
if (!mismatch) throw new Error(`no state-mismatch in ${data.failure}`);

const port = await new Promise((ok) => { const s = net.createServer().listen(0, () => { const p = s.address().port; s.close(() => ok(p)); }); });
const preview = spawn('npx', ['astro', 'preview', '--port', String(port), '--host', '127.0.0.1'], { cwd: site, stdio: 'ignore', detached: true });
const browser = await chromium.launch();
try {
	const page = await browser.newPage({ viewport: { width: 1200, height: 900 }, colorScheme: 'dark', deviceScaleFactor: 2 });
	for (let i = 0; ; i++) {
		try { await page.goto(`http://127.0.0.1:${port}/testwalk/`); break; } catch (e) { if (i > 50) throw e; await page.waitForTimeout(200); }
	}
	const diagram = await page.locator('figure.lifecycle:has(.edge.wrong) svg').screenshot({ omitBackground: true });
	const icon = fs.readFileSync(`${site}src/assets/icon.svg`, 'utf8');
	await page.setViewportSize({ width: 1200, height: 630 });
	await page.setContent(`<!doctype html><style>
		body { margin: 0; width: 1200px; height: 630px; background: #17181c; color: #e8e9ee; font-family: Inter, 'Segoe UI', sans-serif; position: relative; overflow: hidden; }
		.brand { position: absolute; left: 48px; top: 40px; display: flex; align-items: center; gap: 16px; font: 700 44px Inter, sans-serif; }
		.brand svg { width: 56px; height: 56px; }
		.diagram { position: absolute; left: 30px; top: 130px; width: 640px; }
		.line { position: absolute; left: 700px; top: 220px; width: 460px; font: 500 25px/1.5 'JetBrains Mono', 'DejaVu Sans Mono', monospace; }
		.line b { color: #ff6262; font-weight: 700; } .line .dim { color: #9aa0b4; }
		.url { position: absolute; right: 44px; bottom: 34px; font: 500 22px 'JetBrains Mono', monospace; color: #9aa0b4; }
	</style><div class="brand">${icon}testwalk</div>
	<img class="diagram" src="data:image/png;base64,${diagram.toString('base64')}">
	<div class="line"><span class="dim">state-mismatch:</span><br>${mismatch.replace(/observed (\w+)/, 'observed <b>$1</b>')}<br><br><span class="dim">path:</span><br>invite → remove → restore</div>
	<div class="url">dev.standardbeagle.com/testwalk</div>`);
	await page.screenshot({ path: `${site}public/og.png`, clip: { x: 0, y: 0, width: 1200, height: 630 }, scale: 'css' });
	console.log('og.png', fs.statSync(`${site}public/og.png`).size, 'bytes');
} finally {
	await browser.close();
	process.kill(-preview.pid);
}
