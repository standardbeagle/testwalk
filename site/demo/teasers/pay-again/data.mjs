import fs from 'node:fs';
import path from 'node:path';

export default ({run, assert, repo}) => {
	const first = run('testwalk'), fixed = run('fixed');
	assert.equal(first.exit, 1); assert.equal(fixed.exit, 0);
	const told = JSON.parse(first.text.split('\n').find((l) => l.startsWith('{"event":"fail"')));
	assert.equal(told.name, 'tlc Checkout.tla (fixed.cfg)');  // the retry with one key for both tries
	assert.match(told.message, /^invariant ChargedAtMostOnce is violated, shortest trace of 6 states: /);
	// The trace, step by step: which of the two tries moved, and how often the card was charged then.
	const trace = told.message.split(/; (?=\d+\. )/).map((s) => { const m = s.match(/\d+\. (\w+): .*phase=<<"(\w+)", "(\w+)">>.*charges=(\d+)/); assert(m, s); return {step: m[1], phase: [m[2], m[3]], charges: Number(m[4])}; });
	assert.deepEqual(trace.map((t) => t.step), ['Initial', 'Retry', 'Check', 'Check', 'Charge', 'Charge']);
	const words = {Initial: 'sends payment, no answer', Retry: 'sends it again, same key', Check: 'looks up key: new', Charge: 'charges card'};
	const wrong = trace.map((t, i) => [i && t.phase[0] !== trace[i - 1].phase[0] ? 1 : i ? 2 : 1, words[t.step], t.charges]);
	assert.deepEqual(wrong.map(([lane]) => lane), [1, 2, 1, 2, 1, 2]); assert.equal(wrong.at(-1)[2], 2);

	const states = Number(fixed.text.match(/(\d+) distinct states, no error/)?.[1]);
	const spec = fs.readFileSync(path.join(repo, 'samples/checkout-retry/Checkout.tla'), 'utf8').split('\n');
	const rule = 'ChargedAtMostOnce == charges <= 1'; assert(spec.includes(rule));
	const at = spec.indexOf('Charge(t) =='); assert(at > 0);
	const diff = fs.readFileSync(path.join(repo, 'site/demo/teasers/pay-again/fix.diff'), 'utf8').split('\n');
	const change = diff.filter((l) => /^[-+] /.test(l)); assert.equal(change.length, 2);
	// The change with the step it is in, which looks the key up.
	const step = spec.indexOf('Check(t) =='); assert(spec.indexOf(change[0].slice(1)) - step === 3, 'the fix is not in Check');
	// With the fix the look-up takes the key, so by the same rule of the spec the second one is a repeat ("replayed").
	assert(spec.some((l) => l.includes('IF KeyOf(t) \\in seen THEN "replayed" ELSE "checked"')));
	return {
		figures: {states},
		heads: ['First try', 'Second try'], wrong,
		right: [wrong[0], wrong[1], [1, 'claims key', 0], [2, 'key is taken', 0], [1, 'charges card', 1]],
		rule: [...spec.slice(at, at + 3), '', rule], ruleAt: 4,
		output: told.message.match(/^(invariant ChargedAtMostOnce is violated), (shortest trace of 6 states)/).slice(1),
		fix: [`  ${spec[step]}`, ...change.map((l) => l.replace(/^([-+]) +/, '$1   '))],
		passed: fixed.text.match(/models  tlc Checkout\.tla: (1 passed, 0 failed), 0 not checked \((37 distinct states, no error)\)/).slice(1),
	};
};
