// Serves the stage on /stage/ (its pages, and <teaser>/ data as /stage/data.json) and, on every other path, the sample app the
// teaser films, so the app's own page can stand in a frame on the stage. Loopback only.
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import {execFileSync, spawn} from 'node:child_process';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const teaser = process.env.TEASER;
const app = JSON.parse(fs.readFileSync(path.join(here, teaser, 'film.json'), 'utf8')).app;  // {dir, run: [command, ...args], fix: a patch}
const TYPES = {'.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.json': 'application/json'};
const freePort = () => new Promise((ok) => { const s = net.createServer().listen(0, '127.0.0.1', () => { const {port} = s.address(); s.close(() => ok(port)); }); });

// The app as it is and, when the film has a fix, a copy with it applied. POST /stage/app/fixed changes which one the page talks to.
const ports = {}; let on = 'app';
if (app) {
	const children = [], tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'teaser-'));
	let stopping = false;
	const stop = (code) => { stopping = true; for (const c of children) c.kill(); fs.rmSync(tmp, {recursive: true, force: true}); process.exit(code); };
	for (const s of ['SIGTERM', 'SIGINT']) process.on(s, () => stop(0));
	const dirs = {app: path.join(here, app.dir)};
	if (app.fix) {
		dirs.fixed = path.join(tmp, 'fixed'); fs.cpSync(dirs.app, dirs.fixed, {recursive: true});
		execFileSync('patch', ['-s', '-p1', '-i', path.join(here, teaser, app.fix)], {cwd: dirs.fixed});
	}
	for (const [name, cwd] of Object.entries(dirs)) {
		const port = ports[name] = await freePort();
		const child = spawn(app.run[0], app.run.slice(1).map((a) => a.replace('{port}', port)), {cwd, stdio: 'inherit'}); children.push(child);
		child.once('exit', (c) => { if (!stopping) { console.error(`${name} ended (${c})`); stop(1); } });
		for (let i = 0; !await fetch(`http://127.0.0.1:${port}/`).then((r) => r.ok, () => false); i++) {
			if (i > 100) { console.error(`${name} never answered`); stop(1); }
			await new Promise((ok) => setTimeout(ok, 100));
		}
	}
}
const server = http.createServer((req, res) => {
	const name = path.posix.normalize(decodeURIComponent(new URL(req.url, 'http://x').pathname));
	if (!name.startsWith('/stage/')) {
		if (!ports.app) { res.writeHead(404).end('not found'); return; }
		const up = http.request({port: ports[on], host: '127.0.0.1', path: req.url, method: req.method, headers: req.headers}, (r) => { res.writeHead(r.statusCode, r.headers); r.pipe(res); });
		up.on('error', (e) => res.writeHead(502).end(e.message)); req.pipe(up); return;
	}
	if (req.method === 'POST' && name.startsWith('/stage/app/')) { const to = name.slice(11); if (ports[to]) on = to; res.writeHead(ports[to] ? 204 : 404).end(); return; }
	const file = name === '/stage/data.json' ? path.join(here, 'out', teaser, 'data.json') : path.join(here, name.endsWith('/') ? `${name}index.html` : name);
	if (!fs.existsSync(file) || !fs.statSync(file).isFile()) { res.writeHead(404).end('not found'); return; }
	res.writeHead(200, {'Content-Type': TYPES[path.extname(file)] || 'application/octet-stream', 'Cache-Control': 'no-store'}).end(fs.readFileSync(file));
});
server.maxConnections = 32; server.requestTimeout = 10_000;
server.listen(Number(process.env.PORT || 8392), '127.0.0.1', () => console.log('stage ready'));
