// What the stage shows, from the runs just made:   node data.mjs <teaser>   ->   out/<teaser>/data.json
// <teaser>/data.mjs reads the runs and gives {figures, ...}. The build stops here when a run no longer gives a figure of
// film.json, or when the script says a number that is not one of them.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url)), teaser = process.argv[2];
const film = JSON.parse(fs.readFileSync(path.join(here, teaser, 'film.json'), 'utf8'));
const out = path.join(here, 'out', teaser);
/** What a command printed (film/record.py kept it), without colours. */
const run = (name) => {
	const r = JSON.parse(fs.readFileSync(path.join(out, `${name}.json`), 'utf8'));
	return {...r, text: r.out.map(([, t]) => t).join('').replace(/\x1b\[[0-9;?]*[A-Za-z]/g, '')};
};
const data = (await import(`./${teaser}/data.mjs`)).default({run, assert, repo: path.resolve(here, '../../..')});
assert.deepEqual(data.figures, film.figures, 'the runs no longer give the figures of film.json');
const known = new Set(Object.values(film.figures).map(String));
for (const l of film.lines) {
	for (const [x] of `${l.say.replace(/<#.*?#>/g, '')} ${l.screen} ${l.then ?? ''}`.matchAll(/\d[\d,.]*\d|\d/g)) assert(known.has(x.replace(/,/g, '')), `line ${l.id} says ${x}, which is no figure of the runs`);
}
fs.writeFileSync(path.join(out, 'data.json'), JSON.stringify({...data, screen: Object.fromEntries(film.lines.flatMap((l) => [[l.id, l.screen], ...(l.then ? [[`${l.id}-then`, l.then]] : [])]))}, null, 1) + '\n');
console.log(teaser, JSON.stringify(data.figures));
