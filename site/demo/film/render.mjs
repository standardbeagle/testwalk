// Draws the film: node render.mjs            every frame, then build/testwalk-demo.{mp4,webm}
//                 node render.mjs --at 3,9.5  just those seconds, as build/at-<s>.png
import { chromium } from 'playwright';
import { spawn, execFileSync } from 'node:child_process';
import http from 'node:http'; import fs from 'node:fs'; import path from 'node:path';

const here = new URL('.', import.meta.url).pathname, root = path.dirname(path.dirname(here)), FPS = 30, WORKERS = Number(process.env.WORKERS ?? 6);
const types = { '.html': 'text/html', '.js': 'text/javascript', '.json': 'application/json', '.css': 'text/css', '.png': 'image/png', '.woff2': 'font/woff2', '.woff': 'font/woff' };
const server = http.createServer((q, r) => { const f = path.join(root, path.normalize(q.url.split('?')[0])); fs.readFile(f, (e, b) => { r.writeHead(e ? 404 : 200, { 'content-type': types[path.extname(f)] ?? '' }); r.end(b); }); });
await new Promise((ok) => server.listen(0, '127.0.0.1', ok));
const browser = await chromium.launch();
const open = async () => { const page = await browser.newPage({ viewport: { width: 1920, height: 1080 } }); page.on('pageerror', (e) => { console.error(e.stack); process.exit(1); }); await page.goto(`http://127.0.0.1:${server.address().port}/demo/film/film.html`); await page.waitForFunction('window.ready'); return page; };
const build = `${here}build/`, at = process.argv.indexOf('--at');
if (at > 0) {
	const page = await open(); for (const t of process.argv[at + 1].split(',')) { await page.evaluate((x) => window.show(x), Number(t)); await page.screenshot({ path: `${build}at-${t}.png` }); }
} else {
	const pages = await Promise.all(Array.from({ length: WORKERS }, open)), frames = Math.ceil(await pages[0].evaluate('window.end') * FPS), part = Math.ceil(frames / WORKERS);
	await Promise.all(pages.map(async (page, w) => { // each worker encodes its own stretch, losslessly enough to cut together
		const enc = spawn('ffmpeg', ['-v', 'error', '-y', '-f', 'image2pipe', '-framerate', `${FPS}`, '-c:v', 'mjpeg', '-i', '-', '-c:v', 'libx264', '-preset', 'veryfast', '-crf', '10', '-pix_fmt', 'yuv420p', `${build}part-${w}.mp4`], { stdio: ['pipe', 'inherit', 'inherit'] });
		for (let f = w * part; f < Math.min(frames, (w + 1) * part); f++) { await page.evaluate((x) => window.show(x), f / FPS); if (!enc.stdin.write(await page.screenshot({ type: 'jpeg', quality: 96 }))) await new Promise((ok) => enc.stdin.once('drain', ok)); }
		enc.stdin.end(); await new Promise((ok) => enc.on('close', ok));
	}));
	fs.writeFileSync(`${build}parts.txt`, pages.map((_, w) => `file part-${w}.mp4`).join('\n'));
	const ff = (...a) => execFileSync('ffmpeg', ['-v', 'error', '-y', ...a], { cwd: build, stdio: 'inherit' });
	const whole = ['-f', 'concat', '-i', 'parts.txt', '-i', 'voice.wav', '-i', 'chapters.txt', '-map', '0:v', '-map', '1:a', '-map_metadata', '2', '-map_chapters', '2'];
	ff(...whole, '-c:v', 'libx264', '-preset', 'slow', '-crf', '21', '-tune', 'animation', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-b:a', '128k', '-movflags', '+faststart', 'testwalk-demo.mp4');
	ff(...whole, '-c:v', 'libvpx-vp9', '-crf', '33', '-b:v', '0', '-row-mt', '1', '-cpu-used', '3', '-c:a', 'libopus', '-b:a', '96k', 'testwalk-demo.webm');
	for (let w = 0; w < WORKERS; w++) fs.unlinkSync(`${build}part-${w}.mp4`);
}
await browser.close(); server.close();
