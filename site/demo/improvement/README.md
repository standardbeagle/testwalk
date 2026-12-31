# The film "Keep your tests. Walk what's between them."

What testwalk and statewalk change about testing, on a real product: BeagleTerm. For a developer who knows neither tool.
The longer tutorial film is in `../film`; this one shows a fault, what the tests there said, and what a model found.

Nothing here is published by a build. The finished film is on the front page: `site/public/videos/testwalk-improvement.*`.

| File | What it is |
|---|---|
| `demo.json` | the spec for [agnt's demo engine](https://github.com/standardbeagle/agnt/tree/main/site/screenshots): takes in order, narration, voice |
| `segments/window.mjs` | takes in BeagleTerm's own window. They fail if BeagleTerm shows other words than the film says it shows |
| `segments/stage.mjs`, `stage/` | the film's own pages: model, paths, failure, fix, race, figures |
| `data/runs.json` | the recorded runs, shortened by `data/distill.py` (a run is recorded with `../film/record.py`) |
| `data/data.mjs` → `data/film.json` | every word and figure on those pages; the build stops if a run no longer gives a figure |
| `window/prepare.sh` | builds BeagleTerm at commit `0cef8d2f3` twice: as it is, and with that commit's fix taken out (`without-the-fix.diff`) |
| `window/claude` | the scripted stand-in for a coding assistant. It says so on screen, and sends the reports Claude Code's hooks send |

## Where the figures come from

- **436 tests, 1,998 paths, 7 that differ, 54 seconds:** BeagleTerm `0cef8d2f3` (pull request 407) with the fix taken out. The unit test written with the fix is left out of the 436.
- **88 tests, 154 paths, 16 that differ:** BeagleTerm `16082f1f1` (pull request 1101) with `refusesAnotherAttempt` answering "no", which is the check that fixed it. Its unit test is left out of the 88.
- **20,379 paths, 7 min 16 s, none failed:** the `models` tier of BeagleTerm's CI at `1f53edbdb`.
- **613 variants, 324 models:** counted in the files under `tests/Statewalk` at the same commit. The bars leave out hand-made copies that variants later replaced.
- **114 and 150 lines, 529 lines of driver:** `lease.kdl`, `overuse.kdl` and their driver at `505d8c546` (pull request 402), without blank and comment lines. The fault they found: pull request 404, the same day.

## Make it again

```bash
window/prepare.sh ~/film-builds                                   # needs docker, .NET, node, Go
AGNT_ENGINE_DIR=<agnt>/site/screenshots MINIMAX_API_KEY=... node voice.mjs
AGNT_ENGINE_DIR=<agnt>/site/screenshots ./record.sh ~/film-builds  # out/testwalk-improvement.webm
```

Engine: agnt `8c3695331c`, Playwright 1.60.0. `--only=<take>` records one take again and cuts the film anew.
