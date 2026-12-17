// The README's lifecycle diagram is the one the model draws: fails the build when it is not.
import fs from 'node:fs';
import { mermaid } from '../src/lib/lifecycle.mjs';

const read = (file) => fs.readFileSync(new URL(`../../${file}`, import.meta.url), 'utf8');
const wanted = mermaid(read('samples/members/members.mmd'));
if (!read('README.md').includes('```mermaid\n' + wanted + '\n```')) {
	console.error(`README.md's diagram is not samples/members/members.mmd's. It should be:\n\n${wanted}`);
	process.exit(1);
}
