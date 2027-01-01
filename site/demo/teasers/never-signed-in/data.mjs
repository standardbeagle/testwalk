import fs from 'node:fs';
import path from 'node:path';
import {layout, SIZE} from '../../../src/lib/lifecycle.mjs';

export default ({run, assert, repo}) => {
	const unit = run('unit'), first = run('testwalk'), walk = run('walk'), fixed = run('fixed'), fixedWalk = run('fixed-walk');
	const last = (r) => { const m = r.text.match(/models {2}statewalk run members\.kdl: (\d+) passed, (\d+) failed, 0 not checked/); assert(m, 'testwalk gave no count'); return [Number(m[1]), Number(m[2])]; };
	const order = (r) => [...r.text.matchAll(/^(PASSED|FAILED) {2}/gm)].map((m) => m[1] === 'FAILED');
	const [ok, bad] = last(first), [okAfter, badAfter] = last(fixed);
	const tests = Number(unit.text.match(/Ran (\d+) tests/)?.[1]);
	assert.equal(unit.exit, 0); assert.match(unit.text, /^OK$/m); assert.match(first.text, /^unit .* ok$/m);
	assert.equal(badAfter, 0); assert.equal(okAfter, ok + bad);
	const before = order(walk), after = order(fixedWalk);
	assert.equal(before.length, ok + bad); assert.equal(before.filter(Boolean).length, bad); assert.equal(after.length, ok + bad); assert(!after.includes(true));
	// Every failure is the same fault: somebody restored who never signed in.
	const fails = first.text.split('\n').filter((l) => l.startsWith('FAIL '));
	assert.equal(fails.length, bad);
	for (const f of fails) assert.match(f, /state-mismatch: (\w+) expected Invited, observed Active; path: invite on \1 as sally → remove on \1 as sally → restore on \1 as sally/);
	assert.match(fails[0], /jeff expected Invited, observed Active/);
	const model = fs.readFileSync(path.join(repo, 'samples/members/members.kdl'), 'utf8').split('\n');
	const at = model.findIndex((l) => l.includes('action "restore"')); assert(at > 0);
	const code = model.slice(at, at + 5).map((l) => l.slice(4)); assert(code[2].includes('from="RemovedInvite" to="Invited"'), code[2]);
	const app = fs.readFileSync(path.join(repo, 'samples/members/app.py'), 'utf8'); assert(app.includes('            m["status"] = "active"\n'));
	const output = first.text.split('\n').find((l) => l.startsWith('models  statewalk run members.kdl:'));
	return {
		figures: {tests, paths: ok + bad, differ: bad},
		unit: unit.text.split('\n').filter((l) => / \.\.\. ok$/.test(l)).map((l) => l.replace(/ \(.*?\)/, '')),
		restoreTests: ['test_remove_and_restore', 'test_restore_a_suspended_member'],
		model: {name: 'members.kdl', lines: code, mark: 2, lit: 'RemovedInvite>Invited', picture: {...layout(fs.readFileSync(path.join(repo, 'samples/members/members.mmd'), 'utf8')), size: SIZE}},
		walk: before.map(Number),
		path: ['invite', 'remove', 'restore'], expected: 'Invited', observed: 'Active',
		output,
		fix: ['- m["status"] = "active"', '+ m["status"] = "active" if m["signed_in"] else "invited"'],
	};
};
