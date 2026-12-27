// node data.mjs   ->   film.json: every word and figure the stage pages show.
// Figures of runs are read from runs.json (distill.py, from the recordings); a figure that a run no longer gives stops the
// build here. Excerpts are lines of the named file, shortened where they say so. The rest is counted in the evidence file.
import assert from 'node:assert/strict';
import fs from 'node:fs';

const R = JSON.parse(fs.readFileSync(new URL('runs.json', import.meta.url), 'utf8'));
const n = (x) => x.toLocaleString('en-US');
const sum = (r) => { const l = r.last.find((x) => / scenarios: /.test(x)); assert(l, r.command); return l; };
const passed = (r) => { const m = r.last.join('\n').match(/Failed:\s+0, Passed:\s+(\d+)|Tests\s+(\d+) passed/); assert(m && r.exit === 0, `${r.command}: ${r.last}`); return Number(m[1] ?? m[2]); };
const [sb, sa, su] = [R['status-before/run'], R['status-after/run'], R['status-before/unit']];
const [rb, ra, ru] = [R['attach-before/run'], R['attach-after/run'], R['attach-before/unit']];
assert.equal(sb.total, sa.total); assert.equal(sa.failed.length, 0); assert(sb.failed.length > 0);
assert.equal(rb.total, ra.total); assert.equal(ra.failed.length, 0); assert(rb.failed.length > 0);
assert(/ 0 errors/.test(sum(sb)) && / 0 errors/.test(sum(rb)));

const status = 'statewalk run program-status.kdl', attach = 'statewalk run agent-chat-attach.kdl';
const variant = R['variants/check'];
const late = variant.all.findIndex((l) => l.startsWith('variant late:')); assert(late >= 0);
const sample = R['sample/run'];

const film = {
	tests: {
		passed: passed(su), label: 'tests around this feature, all passed',
		lines: [['cmd', 'dotnet test   # ProgramStatus, Activity, StatusHygiene'], ['good', su.last.find((l) => /Passed:/.test(l)).replace(/\s+-\s+\S+\.dll.*$/, '')], ['note', 'Run with the fault in the code.']],
		gap: 'None of them catches the assistant quitting while a task still runs.',
	},
	model: {
		lines: ['// program-status.kdl, shortened', 'machine "Turn" {', '    state "Busy" initial=#true observe-as="Foreground"', '    state "Background" observe-as="Background"', '    state "Rest" observe-as="Foreground"', '}', '', 'action "agentQuits" {', '    move from="Present" to="Gone"', '    effect instance="turn" from="Background" to="Rest"', '}'],
		hl: [7, 8, 9, 10],
	},
	walk: {before: {title: `${n(sb.total)} paths: each move, each pair of moves, each refusal`, total: sb.total, failed: sb.failed, note: `one square is one path, run against BeagleTerm: ${Math.round(sb.seconds)} seconds`}},
	fail: {
		steps: [['A background task starts', 'reportWorking on t1'], ['The turn ends, the task still runs', 'stopRunning on t1'], ['The assistant quits', 'agentQuits on term']],
		expected: 'Nothing is running any more', observed: 'Still working in the background',
		lines: [['cmd', status], ...sb.first.filter((l) => /^  (state-mismatch|instance|turn|shortest path)/.test(l)).map((l) => [/^  turn/.test(l) ? 'hl' : 'mut', l.trim().replace(/ {2}\[the run took this path\]$/, '')]), ['bad', sum(sb).replace(/, 0 errors.*$/, '')]],
	},
	fix: {
		title: 'The fix: when the assistant goes, its background status goes too',
		lines: ['// ManagedProcess.cs, shortened', 'if (_foundAgent is { } previous && previous != found)', '{', '    _programStatus.DropTransient();', '    _reportedBackground = null;', '    _hasReportedBackground = false;', '    _heldFor = null;', '}'],
		marks: {4: 'add', 5: 'add', 6: 'add'},
		run: [['cmd', status], ['good', sum(sa).replace(/, 0 errors.*$/, '')]],
	},
	race: {
		title: 'A fault of timing: two answers cross',
		outTitle: 'The same model, before and after the fix',
		before: [['cmd', `${attach}   # before`], ...rb.first.filter((l) => /^  (instance|ask|shortest path)/.test(l)).map((l) => ['mut', l.trim().replace(/ {2}\[the run took this path\]$/, '')]), ['bad', sum(rb).replace(/, 0 errors.*$/, '')]],
		after: [['cmd', `${attach}   # after`], ['good', sum(ra).replace(/, 0 errors.*$/, '')], ['note', `Took ${ra.seconds.toFixed(1)} seconds.`]],
	},
	variants: {
		lines: ['// agent-chat-attach.kdl, shortened: without the check for a late answer', 'variant "late" expect="still-waited-for" {', '    add "First.firstRefusedLate" {', '        effect instance="ask" from="Waiting" to="GivenUp"', '    }', '}'], marks: {3: 'hl'},
		run: [['cmd', 'statewalk check agent-chat-attach.kdl --variants'], ['good', variant.all[late]], ['mut', variant.all[late + 1].trim()]],
		line: '<b>613</b> of these in BeagleTerm: at least one for every model.',
	},
	figures: {
		scenarios: 20379, label: 'paths walked in one full run', time: '7 min 16 s on a standard GitHub machine',
		chart: 'Models in BeagleTerm, December 2026',
		days: [['15 Dec', 0], ['16 Dec', 2], ['17 Dec', 16], ['18 Dec', 16], ['19 Dec', 16], ['20 Dec', 49], ['21 Dec', 61], ['22 Dec', 95], ['23 Dec', 128], ['24 Dec', 195], ['25 Dec', 292], ['26 Dec', 317], ['27 Dec', 324]], named: [0, 1, 12],
	},
	first: {
		title: 'It began with two files',
		files: [['114 lines', 'the first model', 'lease.kdl'], ['150 lines', 'the second model', 'overuse.kdl'], ['529 lines', 'of code to connect both to the product', 'their driver'], ['Same day', 'the first real fault, found and fixed', 'pull requests 402 and 404']],
		run: [['cmd', 'dotnet tool install -g Testwalk'], ['cmd', 'dotnet tool install -g Statewalk'], ['cmd', 'testwalk   # in samples/members, the small example'], ...sample.all.filter((l) => /^(unit |models {2}\d+ tests)/.test(l)).map((l) => [/fail/.test(l) ? 'bad' : 'good', l]), ['note', 'The 42 come from a fault left in this example for you to find.']],
	},
};
assert.equal(passed(ru) > 0, true);
fs.writeFileSync(new URL('film.json', import.meta.url), JSON.stringify(film, null, 1) + '\n');
console.log({tests: film.tests.passed, race_tests: passed(ru), status: [sum(sb), sb.seconds, sum(sa), sa.seconds], race: [sum(rb), rb.seconds, sum(ra), ra.seconds]});
