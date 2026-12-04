# Trend Breakout (TrendBreak)

## Overview

A trend-following breakout. A candle that closes beyond the highest high (or lowest low) of the previous candles, on the side of a long EMA, opens a position with a stop a multiple of the ATR away and one take profit at a multiple of that risk. A step filter only lets a new entry through when it lies beyond the previous entry on the same side. Experimental and registered in Debug only.

## How it works

All rules live in `TrendBreakCalculator`, which the indicator extension feeds one closed candle at a time. The chart overlay replays the same class over the candles it shows.

### Phase 1: Indicators

- **Trend EMA** of the close, length `TrendEmaLength` (default 200), seeded with the simple average of the first closes.
- **ATR(14)**, Wilder's average of the true range, seeded with the simple average of the first 14 values.
- **ADX(14)**, Wilder (only used by the ADX filter).
- **Upper** = highest high of the previous `BreakoutCandles` candles (default 20), **Lower** = their lowest low. The candle itself is not part of it.
- **Average volume** of the previous 20 candles (only used by the volume filter).

### Phase 2: The trade the strategy follows

The strategy keeps one trade of its own per symbol and interval, on the candles: after a signal it watches the stop and the take profit, and a later candle whose low (long) or high (short) touches one of them closes it. While that trade runs there is no new signal. On the candle that closes it a new signal may already come.

This trade is followed whether or not the trader actually opened a position (slots, other strategies, a full account). It decides when the next signal may come and what the previous entry of the step filter is, so the signals do not depend on the trader.

### Phase 3: Entry

Evaluated on every closed candle, in this order:

1. **Step filter memory**: a close below the EMA forgets the previous long entry, a close above it forgets the previous short entry.
2. **Running trade**: closed by a stop or take profit touched on this candle, or else no signal.
3. **Breakout**: long when close > Upper and close > EMA; short when close < Lower and close < EMA.
4. **Volume filter** (`VolumeMultiple` > 0): volume > multiple × average volume.
5. **ADX filter** (`MinimumAdx` > 0): ADX > minimum.
6. **EMA distance filter** (`MinimumEmaDistanceAtr` > 0): |close − EMA| ≥ distance × ATR.
7. **Step filter** (`StepFilter`): a long has to close above the previous long entry, a short below the previous short entry. With no previous entry (forgotten or never there) it passes.

The entry is at market after the close of the signal candle.

### Phase 4: Exit

- **Stop loss** = close − side × `StopLossAtr` × ATR (default 2 ATR), handed to the trader as a percentage of the close (`OverrideSlPercentage`).
- **Take profit** = close + side × `TakeProfitR` × risk (default 2R), one order for the whole position (`OverrideProfitPercentage`).
- **No DCA's** (`WithoutDca`).

## Signal conditions summary

### Long entry

| # | Condition | Description |
|---|-----------|-------------|
| 1 | Indicators ready | EMA, ATR and the breakout window are filled |
| 2 | No trade of the strategy running | The previous trade hit its stop or take profit |
| 3 | Breakout | Close > highest high of the previous candles |
| 4 | Trend | Close > trend EMA |
| 5 | Filters (optional) | Volume, ADX, distance from the EMA |
| 6 | Step filter (optional) | Close > previous long entry, unless forgotten |

### Short entry

| # | Condition | Description |
|---|-----------|-------------|
| 1 | Indicators ready | EMA, ATR and the breakout window are filled |
| 2 | No trade of the strategy running | The previous trade hit its stop or take profit |
| 3 | Breakout | Close < lowest low of the previous candles |
| 4 | Trend | Close < trend EMA |
| 5 | Filters (optional) | Volume, ADX, distance from the EMA |
| 6 | Step filter (optional) | Close < previous short entry, unless forgotten |

## Settings

| Parameter | Default | Description |
|-----------|---------|-------------|
| `BreakoutCandles` | 20 | Number of previous candles for the highest high / lowest low |
| `TrendEmaLength` | 200 | Length of the trend EMA |
| `StepFilter` | true | New entry beyond the previous entry on that side |
| `MinimumAdx` | 0 | Minimum ADX(14), 0 = off |
| `MinimumEmaDistanceAtr` | 0 | Minimum distance close–EMA in ATR, 0 = off |
| `VolumeMultiple` | 0 | Volume above this multiple of the 20-candle average, 0 = off |
| `StopLossAtr` | 2.0 | Stop loss distance in ATR(14) |
| `TakeProfitR` | 2.0 | Take profit as a multiple of the stop distance |

## Intervals

The default interval is 4h. The same rules were measured on 15m, 1h and 4h (see below); only 4h was clearly positive.

## Warm-up

The EMA 200 needs 200 candles before it has a value. The indicator warm-up of the scanner feeds a limited number of candles, so right after a start the EMA, the step filter memory and the trade the strategy follows start from scratch and can differ from a calculation that has seen a longer history. The chart overlay replays from the first candle of the chart and has the same limit near its left edge.

## Measured results

### Offline measurement (not the emulator)

Binance Perpetual, top 100 coins, 12-12-2025 to 28-11-2026, 1R = 100 USDT (stake = 100 / stop% × 100), costs 0.07% per side, exits checked on 1m candles. Amounts in USDT.

| Interval | Trades | Profit | Without the best 10 |
|---|---|---|---|
| 15m | – | loses on every variant | – |
| 1h | 20,783 | −652 | – |
| 4h | 5,028 | +35,420 | +33,423 |

On 4h, 8 of the 12 months were positive, and almost all 54 neighbouring variants (breakout candles, stop ATR, take profit R, EMA length) were positive, from +6,619 to +54,786. The best was breakout 40, stop 2 ATR, take profit 3R, EMA 200.

The risk-based stake (a fixed 1R per trade) of this measurement does not exist in the trader: the emulator stakes a fixed amount per position, so its figures will differ.

### Emulator

Not measured yet.
