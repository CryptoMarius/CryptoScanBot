# MAC

Four moving averages, two levels taken from the strength index, and four kinds of signal that come
out of the combination. The strategy trades the signals; the chart overlay draws them.

## The four lines

| line | default | what it is |
| --- | --- | --- |
| fast | EMA(20) | the line a pullback bounces off |
| second | EMA(40) | the one the Open and Close markers turn on |
| third | SMA(50) | the one the trend crossing goes through |
| slow | SMA(150) | the trend itself |

Together they make the "cloud". It points UP when the fast line is above the second one, and it is
fully STACKED for a long when `fast > second > third > slow` - the mirror of that for a short.

The four lengths move together through one setting, `Speed`:

| speed | lengths |
| --- | --- |
| Standard | 20 / 40 / 50 / 150 |
| Fast | 20 / 30 / 40 / 80 |
| Slow | 20 / 50 / 100 / 200 |
| Custom | whatever the four length settings say |

The fast line stays at 20 in all three: it is the line the price is measured against, not part of
what the speed changes.

## The two levels

A **support** is the LOW of the candle on which RSI(14) crosses back up through 35.
A **resistance** is the HIGH of the candle on which it crosses back down through 65.

One of each is carried forward until the next crossing replaces it, and the level is live on the
candle that sets it - a candle can never break a level of its own making, because a close never
exceeds its own high nor falls below its own low.

These are not price pivots. A symmetric pivot puts a level down every few candles and most of them
carry nothing; this puts ten to sixteen down in five hundred candles, which is what a chart shows.

## The four signals

Each has a long and a short form, so there are eight markers in all. Every one of them is a
statement about a candle that has CLOSED; nothing is drawn or fired on a running candle.

### Open Long / Open Short

The fast line crosses the second one: above it for a long, under it for a short. This is the marker the
indicator itself calls the entry, and the signal the strategy is built around.

### Cross Up / Cross Down

The second line crosses the third one. It happens BEFORE the cloud turns, so it runs ahead of the
Open marker and is not confirmed by it - on the chart it reads as "the trend is turning".

### Close Long / Close Short

The close crosses back through the second line against the position, AND the cloud is still fully
stacked the way of that position.

The stack is the whole rule and both halves of it matter. A close falling back through the second
line only means something while the lines behind it are still in order; once the third line has
given way, the trend it was part of has gone and the crossing is noise.

The strategy uses this in two ways. As an EXIT (`ExitOnSecondLineCross`) it closes the position it
belongs to. As a SIGNAL (`EntryOnCloseMarker`) it fires one the other way, which is deliberately
counter-trend: the cloud is by definition still pointing the old way when it fires.

Both read the one rule, `IsCloseMarker`, so the signal lands on exactly the candles the marker
does. Until 30 September 2026 the signal took the bare crossing without the stack, and fired on
candles where the indicator draws nothing - WDCUSDT on six hours, with the cloud already pointing
up, was the one that showed it. `MacMarkerComparisonTests.TheCloseSignalIsTheMirrorOfTheCloseExit`
holds the two against each other over every harvested set.

### Breakout / Breakdown

Four conditions, all on the candle in hand unless said otherwise:

1. The CLOSE stands beyond the level - above the resistance for a Breakout, below the support for a
   Breakdown.
2. The WICK betters the highest high (lowest low) of the **hundred** candles before it. The wick and
   not the close: a candle that takes out a hundred candles of highs on its way up has done the work
   even if it gives some back before it closes.
3. The close **nine** candles back already stood past the second line. This keeps the marker out of
   the first candles of a position, where the price has only just crossed and a break means little -
   and it does the same inside a position, where one candle dipping under the second line nine bars
   earlier is enough to skip one.
4. The second line stands on the break's side of the slow one.

A counter runs per POSITION - it restarts on the candle the fast line crosses the second, the same
candle that draws Open Long or Open Short - and the first `BreakoutEntriesPerRun` candidates are
marked. Three by default.

Each of those numbers is a sharp edge rather than a dial: a window of ninety-nine or a hundred and
one both cost signals, a lag of eight or ten is worse in both directions, two marks per position is
too quiet and four brings in a long tail of late ones.

The fast line against the second is NOT tested - conditions 3 and the counter's anchor imply it
between them. Volume is not a condition either: it correlates with the hundred-candle extreme and
adds nothing once that is in.

### Fast/Slow Cross

Not one of the indicator's own four markers, and not drawn by it: the fast line crosses the SLOW
line directly, above it for a long and under it for a short. A far rarer, bigger crossing than Open
Long/Short - at the far edge of the cloud instead of the second line - found by measuring a
separate idea on its own, not read off the indicator.

Fires while the Open marker's own cloud (fast against the second line) may still point either way,
which is why it is exempt from the cloud gate, the same way Cross Up/Down and Close Long/Short are.

A momentum band on the FAST line's own slope goes with it (`MinimumFastLineSlopePercentage` /
`MaximumFastLineSlopePercentage`, see "What has been measured" below): too flat is noise, too steep
is a move that has likely already run its course.

### Projected Fast/Slow Cross

One candle before the Fast/Slow Cross above: the gap between the fast and the slow line has not
reached zero yet, but it is closing fast enough that extrapolating the last candle's own closing
speed - times `ProjectedCrossFactor` - already reaches zero. Exempt from the cloud gate for the
same reason the confirmed cross is: it fires while that gap has not even closed, let alone the Open
marker's own cloud.

Measured twice (see "What has been measured" below): trusting the last candle's speed in full
(factor 1.0) calls the real crossing right 78.4% of the time but trades worse than simply waiting;
the gentler factor of 0.5 (the default) is right 94.8% of the time, on the same quality of trade as
waiting - it thins out the trade count, it does not pick a better half of it. Built to be measured
together with the other filters and stops, not as a replacement for the confirmed cross.

## Settings

### Which markers fire a signal

| setting | marker | default |
| --- | --- | --- |
| `EntryOnOpenMarker` | Open Long / Open Short | **on** |
| `EntryOnCrossMarker` | Cross Up / Cross Down | off |
| `EntryOnCloseMarker` | Close Long / Close Short | off |
| `EntryOnBreakMarker` | Breakout / Breakdown | off |
| `EntryOnFastSlowCross` | Fast/Slow Cross | off |
| `EntryOnProjectedCross` | Projected Fast/Slow Cross | off |

These switches are the analyzer's, not the trader's: they say which of the markers becomes
a signal. They have nothing to do with an entry - at most they decide which signal a trader can
later use for one. Only the first is on, because it is the only one of the four the indicator
itself calls an entry. The other three are real markers and the scanner fires them on the right
candle, but what they EARN is not known - so they are to be switched on one at a time, so that a
run can be attributed. The Fast/Slow Cross is not one of the indicator's own markers at all - see
above.

### The rest

| setting | default | what it does |
| --- | --- | --- |
| `Speed` | Standard | the four line lengths, see above |
| `BreakoutEntriesPerRun` | 3 | break signals per position |
| `RequirePriceOutsideCloud` | on | the close has to be clear of the cloud for a break |
| `MinimumCloudWidthPercentage` | 0 | a minimum width for the cloud; costs money at every setting tried |
| `RequireCloudWidening` | off | the cloud has to be wider than on the candle before |
| `MinimumSlowLineSlopePercentage` / `SlowLineLookbackCandles` | 0 / 10 | how much the slow line has to be moving, and over how many candles |
| `MinimumFastLineSlopePercentage` / `MaximumFastLineSlopePercentage` | 0 / 0 | a band on the fast line's own slope at the Fast/Slow Cross, 0 = no bound |
| `FastLineLookbackCandles` | 10 | over how many candles the fast line's slope is measured |
| `ProjectedCrossFactor` | 0.5 | how much of the last candle's gap-closing speed the Projected Fast/Slow Cross trusts for one more candle |
| `UseRsiFilter` / `UseVolumeFilter` | off | extra conditions on the signal candle |
| `ExitOnSecondLineCross` | off | the close marker closes the position |
| `ExitOnCloudFlip` | off | out when the cloud turns against the position |
| `RsiLevelLength` / `RsiLevelSupportCross` / `RsiLevelResistanceCross` | 14 / 35 / 65 | the levels |
| `PivotLeftCandles` / `PivotRightCandles` | 5 / 5 | the price pivot, which only the chart draws |
| `StopAtrMultiplier` / `StopAtrLength` | 0 / 14 | the stop as a multiple of the average true range, 0 = the trader's stop |
| `StopBehindLevel` / `StopLevelMarginAtr` | off / 0.5 | the stop behind the nearest level behind the entry (after a break: the level just broken), that many ATR beyond it; first choice, the ATR stop when there is no level |
| `StopAtrMinimumPercentage` / `StopAtrMaximumPercentage` | 0 / 0 | bounds on either stop, 0 = no bound |
| `TakeProfitStopMultiple` | 0 | one take profit at this multiple of the signal's own stop, replacing the trader's grid; needs one of the two stops |
| `LimitEntryPrice` | Close | where a limit entry waits: the close, the level (the retest) or the second line; only with entry order type Limit, and the stop is then measured from that price |

## Chart overlay

The overlay draws all eight markers with the same rules the strategy fires on - one series of
candles through both paths has to mark exactly the same ones, and a test says so. Two
implementations of one rule is a known way to drift apart.

Shapes and placement: a triangle for the Open marker, a cross for the trend crossing, a diamond for the
close marker, a circle for the break, a star for the Fast/Slow Cross (drawn further off the wick, so
it does not sit on top of the others at the same candle). Long markers sit under the candle, short
ones above it.

## What has been measured on money

Settled over the emulator, each in both halves of a period:

- **The daily candle carries the result.** Four hours loses in the second half whatever is done to
  it, one hour worse. Eight and twelve hours lose in the first half as well.
- **A wide target with a small stop**: stop 5 with target 24 beats stop 4, which beats stop 3.
  Targets of 18 and below lose ground.
- **The position duration limit does nothing.** Seven, fourteen and twenty-eight days give the same
  result to the cent, because positions close well before that.
- **Moving the stop to break-even** turns most trades into winners and nearly all the profit into
  nothing.
- **Minimum cloud width costs money** and it gets worse the tighter it is set.
- **The MA200 entry condition** costs money here three times over.
- **The volume filter empties the strategy**: at three times the average it leaves four trades in a
  half, which is no measurement at all.
- **Buying in costs money**: one level costs a third of the result, two lose outright.
- **The pivot lengths barely matter** - three, seven and ten candles either side all land within
  noise of the default.

Not yet measured in the emulator: which of the four signals earns anything, or the Fast/Slow
Cross against them. That is what the queue is for, one signal per run so the answer can be
attributed.

### The Fast/Slow Cross, measured in Python

A separate study, outside the emulator (1D, Binance Perpetual, 487 coins with at least 300 candles,
entry at the open of the candle after the signal, 0.08% cost per round trip, 3463 raw crossings over
the whole available history):

- **The momentum is a band, not a minimum.** A plain "fast line slope at least X%" filter scored
  *worse* per trade than no filter at all. Splitting all crossings into four quartiles by the size
  of the slope showed why: the flattest quarter is noise and the steepest quarter is already about
  as poor - the move has usually run its course by the time the slope gets that steep. The two
  middle quarters hold the edge. The band that came out of it, **4% to 12.5%** over 10 candles,
  beat the unfiltered baseline at every stop and every target tried, and held up when the ten best
  trades were taken out (1785 trades, average 6.60% to 5.97% without them).
- **The stop: 2x to 3x ATR(14) is the sweet spot**, not "wider is always better". 1.5x is too tight
  (confirmed), winrate keeps climbing out to 5x ATR, but the average result per trade peaks around
  2x-3x and comes down again beyond it.
- **Entering one candle early, on a projection of the crossing, was measured twice.** Trusting the
  last candle's own closing speed in full (factor 1.0) called the real crossing correctly 78.4% of
  the time, but trading on it scored slightly worse than waiting for the confirmed crossing (6.31%
  against 7.07% average per trade on the same band and stop). A gentler factor of 0.5 (8h, 510
  coins, re-measured together with the fast-line stop below) is right 94.8% of the time and on the
  same quality of trade as waiting (36.7% win rate against 36.9%, +0.66%/trade against +0.65%) - it
  halves the trade count, it does not pick a better half of it. Built anyway as
  `EntryOnProjectedCross` / `ProjectedCrossFactor`, to be measured together with the other filters
  rather than on its own.
- **The stop measured against the fast line instead of the ATR is a large improvement** (8h, 510
  coins, same band and 2x target as the emulator run it was compared with): the ATR stop (0.5x,
  matching that run) lost -0.28%/trade overall, the same setup with the stop placed at the distance
  to the fast line at entry made +0.65%/trade - on both the confirmed and the projected entry alike.
  This already exists in the strategy as the combination of `StopOnLineBeyondDca` (on, `DcaOnLines`
  off) - with no DCA the stop lands on the FIRST cloud line beyond the entry, which in practice is
  the fast line. Putting one DCA on that same setting (`DcaOnLines` on, trader DCA list with one
  level) moves the stop one line further out, onto the SECOND line, with the DCA on the fast line -
  nothing new to build for that combination either.

### The Fast/Slow Cross, a first run in the emulator

Five runs on the live session (121 coins, nine months, far smaller than the Python study above): a
bare reference plus the band at four stop widths. The bare reference was net positive but the result
leaned on half of its winners (removing the ten best trades of the 51 closed turned +23 into -78).
The band left only 6 to 12 closed positions per stop width - too few to judge - and the stop width
measured best in Python (2.5x ATR) was the worst of the four here. Not enough to call the idea
confirmed or rejected; a longer or wider run is needed before either.
