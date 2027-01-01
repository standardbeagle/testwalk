# Evidence for the teasers

Every figure in the teasers and on their pages, with where it comes from. `record.sh` makes the runs again before each take
and stops when one gives another figure.

## pay-again

`samples/checkout-retry` at `19579f7`, run on 31 December 2026 on a Linux machine with testwalk 0.8.0, statewalk 1.10.0 and docker.

| Claim | Source |
|---|---|
| A shop's checkout times out and sends the payment again | `Checkout.tla`, first comment, and its step `Retry` |
| The endpoint looks the key up, and records it only after charging | `Checkout.tla`: `Check` leaves `seen` unchanged, `Charge` adds the key |
| Both tries carry the same key | `fixed.cfg`: `KeyPerAttempt = FALSE`; the sample's README, "What goes wrong" |
| The card is charged twice | `testwalk`: `FAIL models tlc Checkout.tla (fixed.cfg): invariant ChargedAtMostOnce is violated, shortest trace of 6 states`, whose last state has `charges=2` |
| Both look-ups find the key new before either charges | the same trace; `data.mjs` reads the steps and which try made each, and the film's two lanes are drawn from it |
| Every sequence the file allows is tried | testwalk starts TLC, a separate checker, which visits every reachable state of the spec, here with two tries. The film and page say it of this spec only |
| One line fixes it, and none of the 37 states has a double charge | the same run on a copy with `fix.diff`: `1 passed, 0 failed, 0 not checked (37 distinct states, no error)` |
| After the fix the second try finds the key taken | not in the output, since a pass prints no trace. By the spec: `Check` adds the key to `seen`, and a key in `seen` makes the next look-up `"replayed"`; `data.mjs` checks both lines are there |
| Page: the spec is 66 lines | `Checkout.tla` without blank and comment lines |

The run quoted on the page is the recorded output, shortened: one line broken in seven, three of the five values of each state
and the command that repeats it left out.

The shop in the opening, its lamp and its 49.00 are a drawing to imagine the sample by ("say you run a small online shop"). The "37
situations" are the distinct states TLC visits.

Dropped:

- **"A customer was charged twice."** The sample is a spec; no app runs and no card is charged. The words are about the order and the card in the spec.
- **How long the run takes.** Most of it is starting the container, so the film gives no time.

## fails-first

Seven commits that broke the CI of [agnt](https://github.com/standardbeagle/agnt), our open source Go project, replayed on 31
December 2026 on a Linux machine, four cores each, up to five side by side, with testwalk from main at `0f1340139` (after 0.8.0 and before 0.9.0, which also runs Go packages side by side;
it runs the quick tests of a Go package ahead of its slow ones, which 0.8.0 does not). The seconds of every run are in
`fails-first/replays.json`; `fails-first/replay.sh` makes one case again. `data.mjs` computes the figures from the seconds.

Each case ran three times with testwalk (`--base <last green commit>`, with the history of one whole run of that commit, as a CI
cache would hold) and twice with `go test -p 1 -count=1 ./...`, as agnt's CI runs it. A run was stopped at the first failure that CI
had reported too. Seconds until then, the middle run of each:

| Commit | testwalk | go test | go test / testwalk |
|---|---:|---:|---:|
| `05dcbeabb` | 16 | 611 | 38 |
| `cdb77fa04` | 46 | 610 | 13 |
| `919ce3683` | 33 | 220 | 6.7 |
| `d723ce9e7` | 320 | 880 | 2.8 |
| `594d268e3` | 54 | 120 | 2.2 |
| `cee47807c` | 37 | 42 | 1.1 |
| `308ad3776` | 159 | 39 | 0.25 |

| Claim | Source |
|---|---|
| 7 commits, 6 sooner, 1 later | the table; the later one is `308ad3776` |
| "The typical one was 2.8 times sooner" | the middle of the seven ratios, `d723ce9e7`. It is no average and no promise: they go from 0.25 to 38 |
| The failure in `d723ce9e7` is a real one to testwalk | two more runs to the end: reported at about 5 to 6 minutes, failed again on its retry, run red. 0.8.0 had called it a flake (see the README) |
| testwalk splits a suite into batches | its own output, `11 batches of about 206.6 s`. A batch is a group of tests, not always one |
| History: what failed or changed before | `concepts/failure-first.md` on the site |
| CI still runs to the end and gives every failure | without `--fail-fast` a run goes on after a failure. The six failures listed in the film are those of a whole run on `cdb77fa04` |
| `--fail-fast` is for the desk | `reference/cli.md`: stops a driver tier after the batch with its first failure that is not a flake. Run with 0.9.1 from nuget.org on 2 and on 4 cores: 8 of 9 tests not run. 0.9.0 ran on, on 2 cores |

The long row in the film is one whole `go test` run on `cdb77fa04`: each block a package, as long as it took, in the order they
ran, and the failure where it came, after 583 s. The clock runs through those same seconds, sped up, and the marker says 9:43. The chart has 610 s for this commit: the middle of two other runs, each stopped at the failure. After the cut the row is a drawing: the failing block stands where testwalk told it, at 46 s
of 766; the other
pieces are the same blocks cut to about equal size, drawn shortest first, which is not the order of a recorded run. The film calls it a sketch.

Limits, also on the page:

- `-p 1` runs one package at a time. `go test` alone runs several at once, which was not measured.
- Unrelated flaky tests failed earlier in some runs of both. They are not counted, only the break CI had reported.
- Hosted CI needs the history kept between runs and the whole git history (`recipes/ci.md`). GitHub marks a job red at its end; the
  failure is early in the log.

Dropped:

- **"46 against 220 seconds"**, the two middles taken apart. Beside 2.8 it would be a second, different figure for the same thing.
- **"The run is shorter."** The order does not shorten a run, and nothing promises that every failure comes early.
- **`7ba9a3b0e`**, mostly the same fault as `cdb77fa04`. It was replayed and is not an eighth case.
