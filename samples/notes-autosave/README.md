# notes-autosave: a pending save lands on the note you just opened

A notes editor's React hook with autosave, running under
[@standardbeagle/virtual-router](https://github.com/standardbeagle/beagle-core/tree/main/virtual-router), its
Vitest unit tests, and the testwalk setup that finds what happens to a pending save when the route changes. The
adapter uses statewalk's [React-hooks driver kit](https://github.com/standardbeagle/statewalk/tree/main/drivers/react-hooks)
and its router harness.

## The app

The editor lives at `/notes/:id`. `useNoteEditor` reads the note's id from the path, loads its text, and saves
the draft one second after the last keystroke, so a burst of typing is one save. The delayed save needs the open
note's id, and the code keeps it in a ref so the timer "never reads an old one":

```ts
const idRef = useRef(id);
idRef.current = id;
// ...
timer.current = setTimeout(() => {
  setStatus('saving');
  api.save(idRef.current, text).then(() => setStatus('saved'));
}, SAVE_DELAY_MS);
```

## What goes wrong

A person types into note a ("groceries, milk") and opens note b within the second. The timer fires on b's page.
`text` is what they typed into a, and `idRef.current` is now `b`. The save writes a's text over note b. Note a
keeps its old text, and b's own text is gone from the server.

The ref is the usual advice for a timer that must not read a stale value. Here the stale value is the right one:
the save belongs to the note that was open when the person typed.

The four unit tests in `src/use-note-editor.test.tsx` pass: load, debounce to one save, open another note, and
save an edit made after opening another note. None of them changes the route while a save is waiting.

## The model

`models/note-editor.kdl` is the editor across one route change. It opens on note a (`mount`); typing (`edit`)
makes it `OnADirty`; opening b (`open_b`) from there leaves a's save pending (`OnBPendingA`, which looks like
`OnB` on screen); the second passing (`autosave`, a clock step) sends the pending save. The model carries the
server's two notes as data, and the invariant says note b keeps its text:

```kdl
invariant "b-keeps-its-text" "bText == 'standup notes'"
```

`statewalk check` explores 5 states (9 with the notes' text). `statewalk gen` writes one scenario for each of its 6
transitions and 7 pairs, each reached by the shortest route, and the run uses those 13.

## The adapter

`models/note-editor.model.test.ts` renders the hook inside the kit's virtual-router harness at `/notes/a`,
over an in-memory notes server, and binds the two actions the kit does not have:

```ts
router: () => virtualRouter(router, { initial: '/notes/a' }),
hook: (_props, { setup }) => useNoteEditor(setup.api),
actions: {
  edit: ({ result }) => result!.edit('groceries, milk'),
  open_b: ({ kit }) => kit.router!.navigate('/notes/b'),
},
```

The kit's fake timers hold the save until the model's `autosave` step moves the clock one second. Each
observation reads the editor (which note, saved or not, the draft) and the server's two notes.

## Run it

You need Node 20 or later, testwalk and statewalk ([install](https://dev.standardbeagle.com/testwalk/start/install/)).

```sh
testwalk
```

The sample ships with the bug, so the run fails:

```
unit  4 tests  0.09 s  46/s  wall 5.16 s  ok
models  statewalk check models/note-editor.kdl: 1 passed, 0 failed, 0 not checked
FAIL models run models/note-editor.kdl > autosave h1: OnBPendingA -> OnB (0.08 s): data-mismatch: h1.aText expected
  'groceries, milk', observed 'groceries', h1.bText expected 'standup notes', observed 'groceries, milk';
  path: mount on h1 as writer → edit on h1 as writer → open_b on h1 as writer → autosave on h1 as time
models  statewalk run models/note-editor.kdl: 11 passed, 2 failed, 0 not checked
```

Type into a, open b, let the second pass: note a still says "groceries", and note b now says "groceries, milk".
The other failure is the pair scenario that ends in the same step.

## The fix

Save to the note the text was typed in. `edit` is a closure over the render it came from, so its `id` is that
note's. One line in `src/use-note-editor.ts`:

```diff
-      api.save(idRef.current, text).then(() => setStatus('saved'));
+      api.save(id, text).then(() => setStatus('saved'));
```

Run `testwalk` again:

```
models  statewalk run models/note-editor.kdl: 13 passed, 0 failed, 0 not checked
```
