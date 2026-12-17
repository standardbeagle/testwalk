// The narration, one line per beat. `least` is how many seconds the picture needs, when that is longer than the line;
// `rest` the pause after it.
export const VOICE = 'en-US-AndrewMultilingualNeural', RATE = '+2%';

export const chapters = [
	{ id: 'bug', title: 'The bug', lines: [
		{ id: 'b1', text: 'This team app passes all seven of its unit tests. Watch one member.', least: 4 },
		{ id: 'b2', text: 'Invite them, then remove them before they ever sign in.', least: 3.6 },
		{ id: 'b3', text: 'Restore them.', least: 2.4, rest: 0.4 },
		{ id: 'b4', text: 'They should be invited again. The app makes them an active member, and they have never signed in.', rest: 0.6 },
		{ id: 'b5', text: 'Here are the tests. All seven pass.', least: 2.8 },
		{ id: 'b6', text: 'One of them does test restore. It starts with someone who had already signed in.', least: 5.4 },
		{ id: 'b7', text: 'Nobody wrote the one that starts from an invitation.', rest: 0.9 },
	] },
	{ id: 'model', title: 'The model', lines: [
		{ id: 'm1', text: 'testwalk starts from a model. It is a short text file that says what should happen to a member, and nothing about your code.' },
		{ id: 'm2', text: 'Each state is somewhere a member can be.', least: 4.2 },
		{ id: 'm3', text: 'Each action is an arrow: who may take it, where it starts, and where it ends.', least: 7 },
		{ id: 'm4', text: 'Removed is two states here. Someone who never signed in has to come back as invited, so the model keeps them apart. The app shows both as removed, and observe-as says so.', rest: 0.6 },
		{ id: 'm5', text: 'That picture is one member. statewalk, the model checker testwalk runs, explores two at once: thirty-six combined states, and a hundred and ninety-two pairs of steps to try.', rest: 0.8 },
	] },
	{ id: 'adapter', title: 'The adapter', lines: [
		{ id: 'a1', text: 'The model does not know how to reach your app. So you write an adapter: one small function for each action.' },
		{ id: 'a2', text: 'Invite makes one call to the app. That is this arrow.', least: 3.8 },
		{ id: 'a3', text: 'Sign in, suspend and reactivate are the same shape.', least: 4.5 },
		{ id: 'a4', text: 'Remove is three arrows in the model, and still one function.', least: 4 },
		{ id: 'a5', text: 'Restore is two arrows, and one function.', least: 3.4 },
		{ id: 'a6', text: 'Then one function that reads the state. It asks the app, and turns the word the app uses into a state in the model.', least: 7.5 },
		{ id: 'a7', text: 'One function for each action, and one to read the state. That is the adapter.', rest: 0.8 },
	] },
	{ id: 'passes', title: 'The passes', lines: [
		{ id: 'p0', text: 'Now the model does the work. statewalk generates a scenario for every step, for every pair of steps, and for every attempt the model forbids: two hundred and forty-six. Each one is a pass through this picture, against the running app.', rest: 0.4 },
		{ id: 'p1', text: 'Pass one. Invite, then sign in. After each step, observe asks the app where the member really is. The dots count the calls.', least: 7.6 },
		{ id: 'p2', text: 'Pass two goes on to suspend and reactivate. Invite and sign in are the same two functions, called again.', least: 7.4 },
		{ id: 'p3', text: 'Pass three removes someone who had signed in, and restores them. The model says active. So does the app.', least: 7 },
		{ id: 'p4', text: 'Pass four leaves from suspended. Still no new code.', least: 5 },
		{ id: 'p5', text: 'Pass five is remove, then restore. To get there, it invites first.', least: 4.2 },
		{ id: 'p6', text: 'Remove.', least: 1.9, rest: 0 },
		{ id: 'p7', text: 'Restore.', least: 2 },
		{ id: 'p8', text: 'The model says invited. The app says active.', rest: 0.6 },
		{ id: 'p9', text: 'There is the bug. Nobody had to think of that path. It is one more walk through the model, using functions that were already there.', rest: 0.9 },
	] },
	{ id: 'run', title: 'The whole run', lines: [
		{ id: 'r1', text: 'Here is the whole run, as it happened. testwalk runs the unit tests, starts the app, and has statewalk check the model and run all two hundred and forty-six scenarios.', least: 7.4 },
		{ id: 'r2', text: 'Forty-two fail, and every one of them restores somebody who never signed in.' },
		{ id: 'r3', text: 'Each failure says what differed, and the steps that get you there.', least: 5, rest: 0.5 },
		{ id: 'r4', text: 'In that run, the six action functions were called one thousand, nine hundred and nine times.', caption: 'In that run, the six action functions were called 1,909 times.', least: 5, rest: 0.6 },
	] },
	{ id: 'fix', title: 'The fix', lines: [
		{ id: 'f1', text: 'The fix is one line. Restore has to ask whether they ever signed in.', least: 5.4 },
		{ id: 'f2', text: 'Run it again.', least: 4.6, rest: 0 },
		{ id: 'f3', text: 'All two hundred and forty-six scenarios pass. Restoring an invitation gives you back an invitation.', rest: 0.8 },
	] },
	{ id: 'yours', title: 'Try it', lines: [
		{ id: 'y1', text: 'On our own projects, this found six bugs in a C plus plus code indexer, three in a Go dev proxy, and the real version of this one, in a web app.', caption: 'On our own projects, this found six bugs in a C++ code indexer, three in a Go dev proxy, and the real version of this one, in a web app.', rest: 0.5 },
		{ id: 'y2', text: 'The app, the model and the adapter are in the repository, under samples, members. Build testwalk and statewalk as the quick start shows, and run testwalk there. It fails, on purpose. Then fix it.', caption: 'The app, the model and the adapter are in the repository, under samples/members. Build testwalk and statewalk as the quick start shows, and run testwalk there. It fails, on purpose. Then fix it.', rest: 2.5 },
	] },
];
