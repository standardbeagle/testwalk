// Serves the film's pages (stage/) and what the runs gave (/data.json). Loopback only.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const TYPES = {'.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.json': 'application/json'};
const server = http.createServer((req, res) => {
	const name = path.posix.normalize(decodeURIComponent(new URL(req.url, 'http://x').pathname)).replace(/^\/$/, '/index.html');
	const file = name === '/data.json' ? path.join(here, 'out/data.json') : path.join(here, 'stage', name);
	if (!fs.existsSync(file) || !fs.statSync(file).isFile()) { res.writeHead(404).end('not found'); return; }
	res.writeHead(200, {'Content-Type': TYPES[path.extname(file)] || 'application/octet-stream', 'Cache-Control': 'no-store'}).end(fs.readFileSync(file));
});
server.maxConnections = 32; server.requestTimeout = 10_000;
server.listen(Number(process.env.PORT || 8393), '127.0.0.1', () => console.log('stage ready'));
