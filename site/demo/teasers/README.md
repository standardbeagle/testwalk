# Teasers

Short films (under a minute), one idea each, for a developer who has never heard of testwalk. Each leads to a page on
the site. Every teaser is cut twice from the same script and take: `wide` (1920x1080) and `tall` (1080x1350). The stage lays
itself out for the frame it is recorded in.

Nothing here is published by a build. `web.sh` puts a finished film on the site.

| File | What it is |
|---|---|
| `<teaser>/film.json` | narration, headlines, the figures the film says, the sample app |
| `<teaser>/runs.sh` | runs the sample and records what it printed |
| `<teaser>/data.mjs` | reads those runs for the stage, and stops when they give other figures than `film.json` |
| `<teaser>/take.mjs` | what the picture does while each line is spoken |
| `speak.mjs` | a line with its headline, and the pictures timed to its words; every take uses it |
| `data.mjs`, `spec.mjs` | the check and the spec for [agnt's demo engine](https://github.com/standardbeagle/agnt/tree/main/site/screenshots), the same for each teaser |
| `stage/`, `upstream.mjs` | the pictures, and the server that shows them beside the sample app |
| `web.sh` | both cuts, captions, posters and the preview picture into `site/public` |
| `EVIDENCE.md` | where each figure comes from, and the claims that were dropped |

## Make one again

```bash
AGNT_ENGINE_DIR=<agnt>/site/screenshots MINIMAX_API_KEY=... node voice.mjs pay-again
AGNT_ENGINE_DIR=<agnt>/site/screenshots ./record.sh pay-again wide   # out/pay-again-wide/out/*.webm
```

`record.sh` runs the sample first, so a take is never older than the figures in it.
