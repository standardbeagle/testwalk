import fs from 'node:fs';
import path from 'node:path';

const median = (v) => { const s = [...v].sort((a, b) => a - b), m = s.length >> 1; return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2; };

export default ({assert, repo}) => {
	const r = JSON.parse(fs.readFileSync(path.join(repo, 'site/demo/teasers/fails-first/replays.json'), 'utf8'));
	const pairs = r.replays.map((x) => { assert(x.testwalk.length >= 3 && x.goTest.length >= 2, x.broken); return {name: x.broken, testwalk: median(x.testwalk), goTest: median(x.goTest)}; })
		.sort((a, b) => b.goTest / b.testwalk - a.goTest / a.testwalk);
	const ratios = pairs.map((p) => p.goTest / p.testwalk);
	// The row of tests: each package as long as it took, in the order go test ran them; what is left over are the short ones.
	const {run} = r, broken = run.packages.filter((p) => !p.ok); assert.equal(broken.length, 1);
	const row = []; let at = 0;
	for (const p of run.packages) { const from = Math.max(at, p.endsAt - p.seconds); if (from - at > 1) row.push({from: at / run.seconds, to: from / run.seconds}); row.push({from: from / run.seconds, to: p.endsAt / run.seconds, bad: !p.ok}); at = p.endsAt; }
	if (run.seconds - at > 1) row.push({from: at / run.seconds, to: 1});
	const first = pairs.find((p) => p.name === run.broken);
	assert(r.failed.length >= 2); assert(r.failed.every((t) => r.replays.find((x) => x.broken === run.broken).tests.includes(t)));
	return {
		figures: {replays: pairs.length, sooner: ratios.filter((x) => x > 1).length, later: ratios.filter((x) => x < 1).length, middle: Number(median(ratios).toFixed(1))},
		pairs, row, seconds: run.seconds, failsAt: broken[0].endsAt, early: first.testwalk / run.seconds, failed: r.failed,
	};
};
