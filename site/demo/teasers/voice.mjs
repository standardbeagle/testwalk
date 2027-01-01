// Makes a teaser's voice files into out/voice.   AGNT_ENGINE_DIR=<engine> MINIMAX_API_KEY=... node voice.mjs <teaser>
import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
const here = path.dirname(fileURLToPath(import.meta.url));
const {synthNarration} = await import(path.resolve(process.env.AGNT_ENGINE_DIR, 'engine/lib/narration.mjs'));
const dir = execFileSync('node', [path.join(here, 'spec.mjs'), process.argv[2], 'wide'], {encoding: 'utf8'}).trim();
const spec = JSON.parse(fs.readFileSync(path.join(dir, 'demo.json'), 'utf8'));
const durs = synthNarration(spec, path.join(dir, 'out', '.work'));
for (const n of spec.narration.segments) console.log(n.id.padEnd(6), durs[n.id].toFixed(1).padStart(5), n.text);
console.log('spoken', Object.values(durs).reduce((a, b) => a + b, 0).toFixed(1), 's');
