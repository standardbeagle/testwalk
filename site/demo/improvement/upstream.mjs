// Serves the film's own pages (stage/, data/) and runs the two BeagleTerm builds beside them: before on 5391, after on
// 5392 (window/prepare.sh builds them, FILM_BT is their folder). Loopback only. It listens once both windows answer, so a
// take never starts on half a stage.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import {spawn} from 'node:child_process';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const TYPES = {'.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.json': 'application/json'};
const server = http.createServer((req, res) => {
	const name = path.normalize(decodeURIComponent(new URL(req.url, 'http://x').pathname)).replace(/^\/$/, '/index.html');
	const file = name.startsWith('/data/') ? path.join(here, name) : path.join(here, 'stage', name);
	if (!fs.existsSync(file) || !fs.statSync(file).isFile()) { res.writeHead(404).end('not found'); return; }
	res.writeHead(200, {'Content-Type': TYPES[path.extname(file)] || 'application/octet-stream', 'Cache-Control': 'no-store'}).end(fs.readFileSync(file));
});
server.maxConnections = 32; server.requestTimeout = 10_000;

if (process.env.FILM_BT) {
	const stacks = spawn(path.join(here, 'window', 'stacks.sh'), [process.env.FILM_BT], {stdio: 'inherit'});
	let code = 1; // the stacks ended by themselves
	const gone = new Promise((ok) => stacks.once('exit', ok).once('error', ok)).then(() => { console.error('the BeagleTerm stacks have ended'); process.exit(code); });
	const stop = (c) => { code = c; stacks.kill('SIGTERM'); return gone; };
	server.once('error', (e) => { console.error(e.message); stop(1); });
	process.on('SIGTERM', () => stop(0)); process.on('SIGINT', () => stop(0));
	for (const port of [5391, 5392]) {
		for (let i = 0; ; i++) {
			if (await fetch(`http://127.0.0.1:${port}/`, {signal: AbortSignal.timeout(2000)}).then((r) => r.ok, () => false)) break;
			if (i > 170) { console.error(`BeagleTerm on ${port} never answered`); await stop(1); }
			await new Promise((ok) => setTimeout(ok, 1000));
		}
	}
}
server.listen(Number(process.env.PORT || 8391), '127.0.0.1', () => console.log('stage ready'));
