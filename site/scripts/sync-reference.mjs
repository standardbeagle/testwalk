// Copies the repository's reference docs (../docs/*.md) into the site, so the site and the repository
// say the same thing from one source. Run by `npm run build` and `npm run dev`; the copies are gitignored.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const site = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const repo = path.dirname(site);
const out = path.join(site, 'src/content/docs/reference');
const BASE = '/testwalk';
const GITHUB = 'https://github.com/standardbeagle/testwalk/blob/main';

const pages = {
	'config.md': { slug: 'config', description: 'Every node of testwalk.kdl: builds, services, tiers, drivers, the models tier, the env contract, the ledger and the verdicts.' },
	'driver-protocol.md': { slug: 'driver-protocol', description: 'The JSON-lines protocol a driver speaks, and the built-in drivers.' },
	'scheduling.md': { slug: 'scheduling', description: 'The order a driver tier runs its tests in, the history, flakes, fail-fast and live notification.' },
};

const link = (target) => {
	if (/^[a-z]+:/i.test(target) || target.startsWith('#')) return target;
	const [file, anchor] = target.split('#');
	const name = path.basename(file);
	if (path.dirname(file) === '.' && pages[name]) return `${BASE}/reference/${pages[name].slug}/${anchor ? '#' + anchor : ''}`;
	const resolved = path.posix.normalize(path.posix.join('docs', file));
	return `${GITHUB}/${resolved}${anchor ? '#' + anchor : ''}`;
};

fs.mkdirSync(out, { recursive: true });
for (const [file, { slug, description }] of Object.entries(pages)) {
	const text = fs.readFileSync(path.join(repo, 'docs', file), 'utf8');
	const lines = text.split('\n');
	const h1 = lines.findIndex((l) => l.startsWith('# '));
	const title = h1 >= 0 ? lines[h1].slice(2).trim() : slug;
	const body = (h1 >= 0 ? lines.slice(h1 + 1) : lines).join('\n').replace(/\]\(([^)\s]+)\)/g, (_, t) => `](${link(t)})`);
	const front = [
		'---',
		`title: ${JSON.stringify(title)}`,
		`description: ${JSON.stringify(description)}`,
		'editUrl: ' + JSON.stringify(`https://github.com/standardbeagle/testwalk/edit/main/docs/${file}`),
		'---',
		'',
		`:::note[Generated]`,
		`This page is [docs/${file}](${GITHUB}/docs/${file}) from the repository, copied at build time.`,
		':::',
		'',
	].join('\n');
	fs.writeFileSync(path.join(out, `${slug}.md`), front + body.trimStart());
	console.log(`reference/${slug}.md  <-  docs/${file}`);
}
