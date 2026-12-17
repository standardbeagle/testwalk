// The narration, one line per beat. `least` is how many seconds the picture needs, when that is longer than the line;
// `rest` the pause after it.
export const VOICE = 'en-US-AndrewMultilingualNeural', RATE = '+2%';

export const chapters = [
	{ id: 'bug', title: 'The bug', lines: [
		{ id: 's1', text: 'Sally owns a team in this app. She invites Jeff.', least: 4.6 },
		{ id: 's2', text: 'Before Jeff accepts the invitation, Sally removes him.', least: 4 },
		{ id: 's3', text: 'Later she changes her mind, and restores him.', least: 4 },
		{ id: 's4', text: 'The app now lists Jeff as an active member. He never accepted the invitation and never signed in. He is shown with access he never set up, he gets no new invitation, and the member list is wrong.', rest: 0.7 },
		{ id: 'b2', text: 'In the model, Sally\'s first two actions are invite and remove.', least: 3.8 },
		{ id: 'b3', text: 'Her third action is restore.', least: 2.4, rest: 0.4 },
		{ id: 'b4', text: 'The model says Jeff should be invited again. The app makes him active.', rest: 0.6 },
		{ id: 'b5', text: 'These are the app\'s unit tests. All seven pass.', least: 2.8 },
		{ id: 'b6', text: 'The restore test starts with a member who has already signed in.', least: 5.4 },
		{ id: 'b7', text: 'No test restores a member who was removed before signing in.', rest: 0.9 },
	] },
	{ id: 'model', title: 'The model', lines: [
		{ id: 'm1', text: 'testwalk works from a model: a text file that lists the states a member can be in, and the actions that move them between states. It says nothing about the app\'s code.' },
		{ id: 'm2', text: 'Each box is a state.', least: 4.2 },
		{ id: 'm3', text: 'Each arrow is an action, with the role allowed to take it and the states it moves from and to.', least: 7 },
		{ id: 'm4', text: 'The model has two removed states, because restore must send a member who never signed in back to invited. The app reports both as removed, and the observe-as line records that.', rest: 0.6 },
		{ id: 'm5', text: 'The diagram shows one member. statewalk, the model checker that testwalk runs, explores two members together: thirty-six combined states, eighteen transitions and a hundred and ninety-two pairs of transitions.', rest: 0.8 },
	] },
	{ id: 'adapter', title: 'The adapter', lines: [
		{ id: 'a1', text: 'The model does not know how to call the app. You write an adapter for that, with one function for each action.' },
		{ id: 'a2', text: 'The invite function makes one call to the app. It serves this arrow.', least: 3.8 },
		{ id: 'a3', text: 'Sign in, suspend and reactivate each work the same way.', least: 4.5 },
		{ id: 'a4', text: 'The remove function serves three arrows.', least: 4 },
		{ id: 'a5', text: 'The restore function serves two.', least: 3.4 },
		{ id: 'a6', text: 'One more function reads the state. It asks the app for the member, and maps the app\'s status to a state in the model.', least: 7.5 },
		{ id: 'a7', text: 'The adapter is these seven functions: one for each action, and one to read the state.', rest: 0.8 },
	] },
	{ id: 'passes', title: 'The passes', lines: [
		{ id: 'p0', text: 'statewalk generates two hundred and forty-six scenarios from the model: eighteen single transitions and a hundred and ninety-two pairs of transitions, each reached by the shortest route from the start, and thirty-six refusal scenarios that try actions the model forbids. testwalk runs each scenario against the app, as a pass through this diagram.', rest: 0.4 },
		{ id: 'p1', text: 'Pass one: invite, then sign in. After each step, observe asks the app which state the member is in. Each dot is one call.', least: 7.6 },
		{ id: 'p2', text: 'Pass two continues with suspend and reactivate. It calls the same invite and sign-in functions again.', least: 7.4 },
		{ id: 'p3', text: 'Pass three removes a member who has signed in, then restores them. The model expects active, and the app reports active.', least: 7 },
		{ id: 'p4', text: 'Pass four removes a member from suspended, with the same functions.', least: 5 },
		{ id: 'p5', text: 'Pass five is remove followed by restore. It first invites the member, to reach the invited state.', least: 4.2 },
		{ id: 'p6', text: 'Second step: remove.', least: 1.9, rest: 0 },
		{ id: 'p7', text: 'Third step: restore.', least: 2 },
		{ id: 'p8', text: 'The model expects invited. The app reports active.', rest: 0.6 },
		{ id: 'p9', text: 'This pass fails. statewalk generated it from the model, and it used only the functions already in the adapter.', rest: 0.9 },
	] },
	{ id: 'run', title: 'The whole run', lines: [
		{ id: 'r1', text: 'This is the full run. testwalk runs the unit tests, starts the app, then has statewalk check the model and run all two hundred and forty-six scenarios.', least: 7.4 },
		{ id: 'r2', text: 'Forty-two scenarios fail. Each one restores a member who never signed in.' },
		{ id: 'r3', text: 'Each failure lists the state that differs and the steps that lead to it.', least: 5, rest: 0.5 },
		{ id: 'r4', text: 'During the run, the six action functions were called one thousand, nine hundred and nine times.', caption: 'During the run, the six action functions were called 1,909 times.', least: 5, rest: 0.6 },
	] },
	{ id: 'fix', title: 'The fix', lines: [
		{ id: 'f1', text: 'The fix is one line: restore checks whether the member ever signed in.', least: 5.4 },
		{ id: 'f2', text: 'The run is repeated.', least: 4.6, rest: 0 },
		{ id: 'f3', text: 'All two hundred and forty-six scenarios pass. A restored invitation is invited again.', rest: 0.8 },
	] },
	{ id: 'races', title: 'Races', lines: [
		{ id: 'c1', text: 'The same method works for races between processes. tman, our process runner, should record a run that was killed on request with exit code 75. On a busy machine, one of its models runs once recorded 130 instead.' },
		{ id: 'c2', text: 'Two tman processes can write that record: the run\'s own runner, and a sweep that every tman command starts to clean up runs whose runner has died.', least: 7.5 },
		{ id: 'c3', text: 'The model gives each process its steps. statewalk checks every order of those steps, and generates the scenarios the driver runs.', rest: 0.4 },
		{ id: 'c4', text: 'The driver forces each order through real tman processes. It holds a process at a pause point until the scenario lets it continue.', least: 6 },
		{ id: 'c5', text: 'In this scenario, tman kill asks the run to stop, and the runner is held before it writes the result.', least: 6 },
		{ id: 'c6', text: 'A sweep reads the record while the run is still going, and is held with that copy.', least: 5.4 },
		{ id: 'c7', text: 'The runner writes killed, exit 75, removes the kill request, and exits.', least: 5 },
		{ id: 'c8', text: 'The sweep then continues with its old copy. It finds the runner gone and no kill request, and records exit 130. That was the build with the fix taken out.', least: 9 },
		{ id: 'c9', text: 'In the fixed build, the sweep reads the record again under a lock before it writes, sees the run has finished, and leaves it. The record keeps exit 75.', least: 8.5 },
		{ id: 'c10', text: 'The pause points are compiled only into a test build. Other builds have none of their names: a unit test checks the ordinary build, and CI checks the published binary.', rest: 0.5 },
		{ id: 'c11', text: 'BeagleTerm has an open pull request for seven races in its fleet manager, found by code review. Each fix has a model. Five of the models are driven through pause points: they fail on the unfixed code and pass with the fix.', rest: 0.8 },
	] },
	{ id: 'yours', title: 'Try it', lines: [
		{ id: 'y1', text: 'We wrote models for our own projects too. In lci-cpp, a C plus plus code indexer, they found six bugs, and the test for one fix found a seventh. In agnt, a Go dev proxy, generated scenarios found two bugs and writing the adapter found a third. A private web app had the original of this restore bug.', caption: 'We wrote models for our own projects too. In lci-cpp, a C++ code indexer, they found six bugs, and the test for one fix found a seventh. In agnt, a Go dev proxy, generated scenarios found two bugs and writing the adapter found a third. A private web app had the original of this restore bug.', rest: 0.5 },
		{ id: 'y2', text: 'The app, the model and the adapter are in the repository, under samples, members. Build testwalk and statewalk from source, then run testwalk in that folder. It fails until you apply the fix.', caption: 'The app, the model and the adapter are in the repository, under samples/members. Build testwalk and statewalk from source, then run testwalk in that folder. It fails until you apply the fix.', rest: 2.5 },
	] },
];
