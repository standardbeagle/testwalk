// Makes the narration's sound files into out/.work/cache, where the engine looks for them, so that no key has to reach the
// machine that records.   AGNT_ENGINE_DIR=<engine> MINIMAX_API_KEY=... node voice.mjs
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
const here = path.dirname(fileURLToPath(import.meta.url));
const {synthNarration} = await import(path.resolve(process.env.AGNT_ENGINE_DIR, 'engine/lib/narration.mjs'));
const spec = JSON.parse(fs.readFileSync(path.join(here, 'demo.json'), 'utf8'));
const durs = synthNarration(spec, path.join(here, 'out', '.work'));
for (const n of spec.narration.segments) console.log(n.id.padEnd(4), durs[n.id].toFixed(1).padStart(5), n.text);
console.log('spoken', Object.values(durs).reduce((a, b) => a + b, 0).toFixed(1), 's');
