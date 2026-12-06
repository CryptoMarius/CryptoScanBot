# stobb.band

The stobb signal with an entry, DCAs, stop-loss and take profit of its own, all derived from the
Bollinger band and the ATR of the signal candle. Debug only until it is measured.

## Signal

The rules of stobb, read from the stobb.band settings (so the two can be tuned apart):

- the open or the close (or the low/high with "low/high") at or beyond the lower band (long) or the
  upper band (short), Bollinger (20, 2);
- Stochastic %K and %D at or under the oversold level (long) or at or above the overbought level (short);
- band width above `BBMinPercentage` (1.5%). `BBMaxPercentage` is 0 here: no upper limit;
- at least `VolumeCandlesMinimum` (10) of the last `VolumeCandlesLookback` (14) candles with volume, and
  the signal candle itself with volume.

The side settings (trend, market state, BTC move, market exit, 24 hour volume) apply as for every strategy.

## Entry

A limit order `EntryAtrFactor` (0.5) x ATR(14) behind the close of the signal candle: under it for a
long, above it for a short (`OverrideSignalPrice`). The ATR is the plain average of the last 14 true
ranges. Only with the entry order type Limit; with a market order the entry is at the market and the ATR
price is ignored (the signal text says so). How long the order stays is the trader's `EntryRemoveTime`.

## DCAs and stop-loss

With `b` the band width of the signal candle (as a fraction) and `E` the entry price:

- DCA 1 (`Dca1Factor`, 100 = the entry amount) at `E x (1 - DcaBandWidths x b)`;
- DCA 2 (`Dca2Factor`, 200) at `average after DCA 1 x (1 - DcaBandWidths x b)`;
- stop-loss at `average after DCA 2 x (1 - StopLossBandWidths x b)` (4 band widths).

Short mirrored. The DCAs are limit orders, so each average is known in advance; all three levels are
handed to the trader as percentages from the entry (`OverrideDcaList`, `OverrideSlPercentage`), which
is how the trader measures a strategy's own levels.

## Take profit

At `TakeProfitBandPercentage` (75) of the band of the signal candle, measured from the band on the side
of the trade: `lower + 0.75 x (upper - lower)` for a long, `upper - 0.75 x (upper - lower)` for a short.
Never closer than `TakeProfitMinimumPercentage` (0.5%). Handed over as a percentage
(`OverrideProfitPercentage`); the trader measures it from the break-even price, so after a DCA the take
profit moves along with the new average rather than staying on the price of the signal candle.

With `TakeProfitMoving` on, the take profit moves with the band: on every close of a candle of the
position's interval it goes to the same level in the band of that candle, as a percentage from the
break-even price and never closer to it than the minimum. A level that lands on the other side of the
price fills at the open of the next candle as a taker. Altrady cannot move a take profit, so at the
open it gets the opposite band of the signal candle as a safety net, and the scanner sends a close
when its own take profit fills.

## Settings

| setting | default | meaning |
|---|---|---|
| `EntryAtrFactor` | 0.5 | limit entry this many ATR(14) behind the close, 0 = at the close |
| `VolumeCandlesMinimum` | 10 | candles with volume, at least |
| `VolumeCandlesLookback` | 14 | out of this many candles |
| `DcaBandWidths` | 1 | distance of each DCA in band widths, 0 = no DCAs |
| `Dca1Factor` | 100 | size of DCA 1, 100 = the entry amount |
| `Dca2Factor` | 200 | size of DCA 2 |
| `StopLossBandWidths` | 4 | stop-loss beyond the average after the last DCA, 0 = the trader's stop-loss |
| `TakeProfitBandPercentage` | 75 | take profit level in the band, 0 = the trader's take profit |
| `TakeProfitMinimumPercentage` | 0.5 | take profit at least this far from the entry |
| `TakeProfitMoving` | off | the take profit follows the band on every candle close of the position's interval |

## Measured

Not yet measured in the emulator.
