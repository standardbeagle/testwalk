# The film about pause points

A race that comes and goes in a plain test, and the same race at a pause point, where it comes out the same on every run. For a
developer who knows neither testwalk nor statewalk. It is filmed on `samples/cancel-race`.

Nothing here is published by a build. The finished film is on "Finding races with pause points": `site/public/videos/testwalk-pause-points.*`.

| File | What it is |
|---|---|
| `demo.json` | the spec for [agnt's demo engine](https://github.com/standardbeagle/agnt/tree/main/site/screenshots): narration, voice, closing card |
| `screen.json` | the headline over each scene |
| `runs.sh`, `Plain.cs`, `fix.diff` | the runs behind the film, on copies of the sample: as it ships, with the fix, and the plain concurrent test |
| `data.mjs` | reads those runs for the pictures, and stops when one no longer gives what the film says |
| `chapters.json` | the names of the chapters, each with the line it starts at |
| `take.mjs`, `stage/`, `upstream.mjs` | what the picture does while each line is spoken, the pictures, and their server |
| `web.sh` | captions, chapters, an MP4 for Safari and the poster, into `site/public/videos` |

## Where each claim comes from

Recorded with testwalk 0.8.0, statewalk 1.10.0 and .NET SDK 10.0.405 on a Linux machine, on the sample of commit `1f46390`.

| Claim | Source, checked by `data.mjs` before each take |
|---|---|
| Five unit tests pass; four make the calls, one after the other, and the fifth checks the build | `testwalk`: `unit  5 tests … ok`; `Jobs.Tests/JobTests.cs` |
| Both calls started at once: sometimes a pass, sometimes a failure | `Plain.cs` against the normal build, 60 times, each in a new process; the squares on screen are those 60 in their order. The check wants at least 6 of each |
| The order that works: the cancel first, and the worker drops its result | the unit test `A_cancelled_job_drops_the_result_that_comes_in_after` |
| The cancel is saved, then the worker saves over it | the path of the failure `save worker: Stale -> Lost`; the two lanes are drawn from it |
| Each order in the file runs through the real code; 24 scenarios, 6 fail, with their steps | `statewalk run race.kdl: 18 passed, 6 failed, 0 not checked` |
| The same six, five times | five runs; names, messages and steps of the failures are compared |
| One line fixes it, all 24 pass | `fix.diff` on a copy: `24 passed, 0 failed, 0 not checked` |
| The worker read version 1, and after the cancel the job is version 2 | `Jobs/JobStore.cs`: a job starts at 1 and each save adds 1 |
| A normal build has no pause point, and a unit test checks it | `A_normal_build_carries_no_pause_point`, one of the five |

The five rows show the failing scenarios first: testwalk lists the failures, not where each one ran.

The job card, its "Export report" and the worker beside it are a drawing. The code on screen is the sample's, with one comment and
the end of one line left out; the model is `race.kdl` cut down to eleven of its lines. In the output the words before `race.kdl:`
(`models  statewalk run`) are left out, since the film does not introduce statewalk.

Left out of the film: **how rare such a failure is.** In this sample it is not rare. Measured on 1 January 2027, the plain test failed
129 of 300 times in a new process each time, and 14,615 to 23,030 of 100,000 times in one process (six runs). Other code and
other machines give other figures.

## Make it again

```bash
AGNT_ENGINE_DIR=<agnt>/site/screenshots MINIMAX_API_KEY=... node voice.mjs
AGNT_ENGINE_DIR=<agnt>/site/screenshots ./record.sh   # out/testwalk-pause-points.webm
./web.sh <seconds of the poster frame>
```
