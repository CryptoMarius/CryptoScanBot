# Support/Resistance Flip (SrFlip)

## Overview

A **support** is a price where the market turned up a few times, a **resistance** a price where it
turned down. A **flip** is what happens when such a level breaks and is then retested from the other
side and holds: the old resistance has become support, or the old support resistance.

The **SrFlip** strategy signals on the candle that closes a flip:

- **Long**: a resistance broke upwards, price came back down to it and closed above it again.
- **Short**: a support broke downwards, price came back up to it and closed below it again.

It reads nothing but candles. The levels and lines come from the Core building block
`CryptoScanner.Core.Trend.SupportResistance`, the same one the chart draws when "Support/resistance"
is ticked.

## How the levels are found

1. **Horizontal zones** (since 31-12-2026 the zones the chart draws, `SupportResistanceZones`). A zone
   is a price where the market **turned sharply at least twice** in the last 300 candles: a move of at
   least two average candles (ATR 14) towards it, and two away from it within 20 candles. It runs from
   the candle bodies to the tip of the wick and is 0.2 to 0.6 average candles high. The number of turns
   is the zone's *touches*. A zone the price goes through and comes back through without turning in it
   is dropped. At most three zones on each side of the price count, at least one average candle apart.
2. **Pivots**, for the sloped lines only. The tops and bottoms are the points of the scanner's own ZigZag: the secondary
   trend, on the wicks (high/low), swing points after Lance Beggs - the same ZigZag the chart draws.
   The scan feeds it one candle at a time, so a point only counts from the moment the ZigZag shows
   it and nothing looks into the future.
3. **Sloped lines**, the way a trader draws them. On every new top the line runs back to the most
   recent HIGHER top from which no candle closed above the line since (bottoms: the mirror). It
   counts - is drawn, can break - from a third touch, and it ends at the first close beyond it. The
   line is straight in log price, so its slope is a percentage per candle.

Until 31-12-2026 the horizontal levels were pivots that lay close together. The offline measurement
(CryptoScanBot.tools) used those too, on simple fractal pivots to run fast; that source is still in the code (`SupportResistancePivots.Fractal`) only so the tests can hold the port to it.

## Breakout and flip

- **Breakout of a zone**: the first close beyond the zone, coming from the other side.
- **Breakout of a line**: a close more than half an average candle beyond it, straight from the other
  side.
- **Flip**: after the breakout the price first runs at least one average candle away from the level;
  then, within 30 candles of the breakout, a candle whose wick comes back to within a quarter of an
  average candle of the line, or of the edge of the zone it left through, and that closes on the
  breakout side again. A close beyond the other edge of the zone (through a line: more than a quarter
  candle) before that cancels the breakout.
- A zone that flipped twice is done.

## Entry: the confirmation candle

A trader does not buy the moment the price touches the flipped level; he waits for the candle that
actually turns (29-09-2026). With *Wait for a confirmation candle* on (the default) the signal comes on
the first candle after the retest that:

- closes in the trade direction: green (close above open) for a long, red for a short;
- closes beyond the retest candle: above its high for a long, below its low for a short;
- trades at least *Volume* times the average volume of the 20 candles before it (0 switches this off);
- comes within *Within candles* candles of the retest. A close back through the level (more than a
  quarter of an average candle; for a zone: beyond its other edge) before that drops the flip.

The entry is at the close of that candle. The stop stays half an average candle beyond the line or the other edge of the zone, so a
later entry has a wider stop, and the take profit is measured from the actual entry. With the setting
off the retest candle itself is the entry, whatever its colour.

## Settings

| Setting | Default | Meaning |
|---|---|---|
| Flip on horizontal levels | on | Signal on flips of horizontal zones |
| Minimum touches | 3 | How many turns a zone needs before its flip counts (every zone has at least 2) |
| Flip on sloped lines | on | Signal on flips of sloped lines |
| History candles | 500 | How many candles of the signal interval are scanned |
| Wait for a confirmation candle | on | Enter on the first candle after the retest that turns in the trade direction and closes beyond the retest candle |
| Within candles | 3 | How many candles after the retest the confirmation may take |
| Volume (x the average) | 1.5 | The entry candle's volume against the average of the 20 candles before it; 0 is off |
| Stop beyond the level | on | Stop loss half an average candle beyond the zone (its other edge) or line that flipped |
| Take profit (x the stop) | 2 | Take profit as a multiple of that stop distance; 0 keeps the trader's own |

## What was measured before it was built

All of this was measured with the older horizontal levels, not with the zones of 31-12-2026; those have
not been measured in the emulator yet.

Offline, on 40 coins of the emulator's candle database, 15m and 1h: a trade at every flip, with the
stop beyond the level and a target of twice that distance, earned **nothing** on average - the same
as a trade at the breakout itself and the same as a trade at any random candle. Stronger levels
(three or four touches) and a clear rejection wick on the retest did not change that.

Waiting for the confirmation candle was measured the same way (29-09-2026, script
`sr_flip_confirm.py`): it did not change the outcome either. With a target of twice the stop a trade
needs to win one time in three to break even; every variant stayed between 30 and 35 percent - the
retest candle, a green retest candle, the confirmation candle, each with and without extra volume.

So the strategy exists to **see and hear** the flip and to measure it in the emulator, not as a
proven money maker. Switch it on for trading only after an emulator run says otherwise.

What the same measurement did find: a short that opened just above a support did worse than the
other shorts. That became a trader entry condition for every strategy, not part of this one:
SettingsEntryConditions.SkipShortAboveSupport ("No short within ... ATR above a 1h support").

## Performance

The scan runs over the last *History candles* candles of the signal interval on every closed candle.
The result is kept per symbol and interval for that candle, so the long and the short share one scan.
