// Speaks each line with edge-tts and lays the lines end to end: build/voice.wav and build/timeline.json, plus the
// captions (.vtt) and chapters (.chapters.vtt, and ffmpeg's own format for the mp4).
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import { chapters, VOICE, RATE } from './script.mjs';

const out = new URL('build/', import.meta.url).pathname; fs.mkdirSync(out, { recursive: true });
const run = (cmd, args) => execFileSync(cmd, args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit'] });
const LEAD = 0.35, REST = 0.3, CHAPTER = 0.9;

let t = 0.6; const lines = {}, spans = [], clips = [];
for (const chapter of chapters) {
	const start = t; t += LEAD;
	for (const { id, text, caption = text, least = 0, rest = REST } of chapter.lines) {
		// Kept by what is said, so a change to one line speaks only that line again.
		const raw = `${out}say-${createHash('sha1').update(VOICE + RATE + text).digest('hex').slice(0, 12)}.mp3`, clip = `${out}${id}.wav`;
		for (let tries = 0; !fs.existsSync(raw); tries++) { // the service drops a connection now and then
			try { run('edge-tts', ['--voice', VOICE, `--rate=${RATE}`, '--text', text, '--write-media', `${raw}.part`]); fs.renameSync(`${raw}.part`, raw); } catch (e) { if (tries === 5) throw e; }
		}
		const trim = 'silenceremove=start_periods=1:start_threshold=-45dB';
		run('ffmpeg', ['-v', 'error', '-y', '-i', raw, '-af', `${trim},areverse,${trim},areverse,apad=pad_dur=0.05`, '-ar', '48000', '-ac', '1', clip]);
		const said = Number(run('ffprobe', ['-v', 'error', '-show_entries', 'format=duration', '-of', 'csv=p=0', clip]));
		clips.push([clip, t]);
		lines[id] = { s: t, said, e: t + Math.max(said, least), caption };
		t = lines[id].e + rest;
	}
	spans.push({ id: chapter.id, title: chapter.title, s: start, e: t }); t += CHAPTER - LEAD;
}
const end = t;
const inputs = clips.flatMap(([c]) => ['-i', c]);
const graph = clips.map(([, s], i) => `[${i}]adelay=${Math.round(s * 1000)}[a${i}]`).join(';')
	+ `;${clips.map((_, i) => `[a${i}]`).join('')}amix=inputs=${clips.length}:normalize=0,apad,loudnorm=I=-16:TP=-1.5:LRA=11[out]`;
run('ffmpeg', ['-v', 'error', '-y', ...inputs, '-filter_complex', graph, '-map', '[out]', '-t', String(end), '-ar', '48000', `${out}voice.wav`]);

// Captions: at most 56 characters at a time, broken at punctuation where there is some.
const captions = Object.values(lines).flatMap(({ s, said, caption }) => {
	// Sentences first, then each split into the fewest pieces of at most 56 characters, of about equal length.
	const parts = caption.split(/(?<=[.:;]) /).flatMap((sentence) => {
		const n = Math.ceil(sentence.length / 56), size = sentence.length / n, out = [''];
		for (const word of sentence.split(' ')) { const last = out.at(-1); if (last && out.length < n && last.length + word.length / 2 > size) out.push(word); else out[out.length - 1] = `${last} ${word}`.trim(); }
		return out;
	});
	let at = s; return parts.map((text) => { const c = { text, s: at, e: at += said * text.length / (caption.length - parts.length + 1) }; return c; });
});
const clock = (x) => new Date(x * 1000).toISOString().slice(11, 23);
const vtt = (cues) => `WEBVTT\n\n${cues.map((c) => `${clock(c.s)} --> ${clock(c.e)}\n${c.text}\n`).join('\n')}`;
fs.writeFileSync(`${out}testwalk-demo.vtt`, vtt(captions));
fs.writeFileSync(`${out}testwalk-demo.chapters.vtt`, vtt(spans.map((c, i) => ({ s: i ? c.s : 0, e: spans[i + 1]?.s ?? end, text: c.title }))));
fs.writeFileSync(`${out}chapters.txt`, `;FFMETADATA1\n${spans.map((c, i) => `[CHAPTER]\nTIMEBASE=1/1000\nSTART=${Math.round((i ? c.s : 0) * 1000)}\nEND=${Math.round((spans[i + 1]?.s ?? end) * 1000)}\ntitle=${c.title}\n`).join('')}`);
fs.writeFileSync(`${out}timeline.json`, JSON.stringify({ end, lines, chapters: spans, captions }, null, '\t'));
console.log(`${end.toFixed(1)} s`, spans.map((c) => `${c.title} ${clock(c.s).slice(3, 8)}`).join(' | '));
