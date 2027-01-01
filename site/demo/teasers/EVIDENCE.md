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
