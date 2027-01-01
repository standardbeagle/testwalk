// Writes a teaser's demo.json for one format:   node spec.mjs <teaser> <wide|tall>   ->   prints the folder, out/<teaser>-<format>
// Both formats play the same script (<teaser>/film.json) and the same take (<teaser>/take.mjs); only the frame differs, and
// the stage lays itself out for it.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const FORMATS = {
	wide: {viewport: {width: 1920, height: 1080}, captionBand: 100},
	tall: {viewport: {width: 1080, height: 1350}, captionBand: 110, captionMaxChars: 30},
};
const [teaser, format] = process.argv.slice(2);
const film = JSON.parse(fs.readFileSync(path.join(here, teaser, 'film.json'), 'utf8'));
if (!FORMATS[format]) throw new Error(`format: ${Object.keys(FORMATS).join(' or ')}`);
const url = 'http://127.0.0.1:8392/stage/';
const last = film.lines.at(-1);

const spec = {
	name: `${teaser}-${format}`, ...FORMATS[format], fps: 30, capture: {scale: 2, slow: 2},
	lint: {strict: true, maxOutro: 3.8},
	env: {TEASER: teaser},
	setup: {upstream: '../../upstream.mjs', waitFor: url},
	// The narrow frame has no room for the logo beside the captions, and on the pale closing card it cannot be read.
	...(format === 'wide' ? {brand: {image: '../../../sb-logo-light.png', position: 'band', width: 150, opacity: 0.6}} : {}),
	cardBrand: {name: 'testwalk'},
	segments: [
		{id: 'story', type: 'browser', script: `../../${teaser}/take.mjs`, raw: true, contentFrame: 'top', url},
		{id: 'end', type: 'card', dur: film.closing ?? 3.2, title: last.screen, cta: {url: film.address}, ...(film.chip ? {chip: film.chip} : {})},
	],
	narration: {
		provider: 'minimax', voice: 'English_captivating_female1', minimax: {model: 'speech-2.8-hd', speed: 1.15, pitch: -1, timbre: -10},
		segments: film.lines.map(({id, say, minimax}) => ({id, text: say, ...(minimax ? {minimax} : {}), ...(id === last.id ? {at: 'end+0.1'} : {})})),
	},
};
const dir = path.join(here, 'out', spec.name);
fs.mkdirSync(path.join(dir, 'out', '.work'), {recursive: true});
// One voice for both formats: the takes of the voice are cached by their text.
const cache = path.join(dir, 'out', '.work', 'cache'), shared = path.join(here, 'out', 'voice');
fs.mkdirSync(shared, {recursive: true});
if (!fs.existsSync(cache)) fs.symlinkSync(path.relative(path.dirname(cache), shared), cache);
fs.writeFileSync(path.join(dir, 'demo.json'), JSON.stringify(spec, null, 2) + '\n');
console.log(dir);
