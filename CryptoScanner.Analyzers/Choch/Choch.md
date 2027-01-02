# Change of Character (Choch)

## Overview

The **Choch** (Change of Character) strategy detects market structure shifts using ZigZag-derived trend analysis. A CHoCH event marks the moment a prevailing trend reverses — a ZigZag high above the protected high in a downtrend (bullish CHoCH) or a ZigZag low below the protected low in an uptrend (bearish CHoCH). Four signal variants exist, combining two ZigZag trend depths with optional pullback confirmation.

This is an experimental strategy (DEBUG-only).

## How it works

### Trend detection

Market structure is determined via ZigZag analysis. Two trend depths are available:
- **Primary** — major market swings (fewer, larger pivots).
- **Secondary** — intermediate swings (more frequent pivots).

A CHoCH event is detected when the ZigZag-derived trend changes direction (e.g., from Bearish to Bullish).

The protected level follows the trend: every new high in an uptrend (a Break of Structure) puts the protected low on the lowest low since the previous high, the low that rise started from. A downtrend is the mirror image. A higher low without a new high moves nothing. Until 30-12-2026 the protected level stayed at the start of the whole trend.

### Only a fresh turn

A signal has to belong to a change of character that just happened:
- **Direct variants**: the swing that broke the protected level is at most 5 candles old.
- **choch.primary.pullback**: the entry comes within `PullbackMaxCandles` candles after the close beyond the level.
- **choch.secondary.pullback**: it is the first pullback after the CHoCH (after the confirming BOS with `RequireBosConfirmation`), and that pullback pivot is at most 5 candles old.
- One signal per CHoCH. When the swing extends to a later candle it is still the same CHoCH, and an older CHoCH that becomes the last one because old candles left the 500 candles window is ignored.
- With `MinimumBreakPercentage` above 0 the swing has to go at least that far beyond the level it broke, in percent of that level. A swing that only just gets past an old high is often a test of a resistance, not a break of it. The trend does not look at this setting: a CHoCH that is too small still turns the trend, it only gives no signal, and the next high in the new trend is then a BOS, not a new CHoCH. When the swing extends on a later candle and gets far enough, the signal comes then.

### Direct variant (choch.primary / choch.secondary)

Fires immediately on the CHoCH event. The signal price is set to the CHoCH pivot price. Includes a warm-start guard: on first evaluation the current event is silently adopted without firing, to avoid false signals at startup.

### Pullback to the level (choch.primary.pullback)

Since 30-12-2026 the entry is the pullback to the level that was broken, read from the candles. For a long:

1. **CHoCH**: a candle closes above the protected high, the high the last fall started from. A wick is not enough. With `MinimumBreakPercentage` above 0 that close has to be that far above the level.
2. **Pullback**: a later candle comes back to the level (its low is at or below it).
3. **Entry**: the first bullish candle that closes above the level again. It may be the candle of step 2 itself. The signal comes on that candle, at the market price.

No entry when:
- a candle closes below the low the rise started from;
- there is no entry within `PullbackMaxCandles` candles (20) after the close of step 1.

There is one entry per CHoCH, and none when the low the rise started from is no longer among the candles the scanner keeps (500). The other entry conditions (such as the MA200) are looked at on that candle; when they say no, a later candle of the same pullback does not get a second chance. A short is the mirror image.

The CHoCH does not wait for the ZigZag to confirm the new high, so the entry can come before the trend itself has turned. Until 30-12-2026 this variant waited for a ZigZag low after the CHoCH, the way choch.secondary.pullback still does. The primary ZigZag only takes a higher low in after the next higher high, so that gave next to no signals.

### Pullback variant (choch.secondary.pullback)

Waits for a confirmed pullback after the CHoCH:

1. A ZigZag pivot must form in the expected direction (Low pivot for long, High pivot for short).
2. The current candle must close beyond the pivot value (above for long, below for short).
3. The candle must be directionally correct (bullish candle for long, bearish for short).
4. Optionally (`RequireBosConfirmation = true`): a Break of Structure (BOS) event must confirm the CHoCH before the pullback signal fires.

### Give-up condition

The signal is abandoned when the BOS trend reverts to the original direction (Bearish for long, Bullish for short).

## Signal conditions summary

### Long entry (direct)

| # | Condition | Description |
|---|-----------|-------------|
| 1 | CHoCH event detected | ZigZag trend changes to Bullish |
| 2 | Not already fired | One signal per CHoCH event |
| 3 | Warm-start passed | First evaluation after startup is skipped |
| 4 | Fresh | The swing of the CHoCH is at most 5 candles old |

### Long entry (choch.primary.pullback)

| # | Condition | Description |
|---|-----------|-------------|
| 1 | Close above the level | The change of character, on the close |
| 2 | Low back at the level | On a later candle |
| 3 | Bullish close above the level | The first one, within `PullbackMaxCandles` candles after 1 |
| 4 | No close below the origin | The low the rise started from has to hold |

### Long entry (choch.secondary.pullback)

| # | Condition | Description |
|---|-----------|-------------|
| 1 | CHoCH event detected | ZigZag trend changes to Bullish |
| 2 | ZigZag Low pivot formed | The first pullback after the CHoCH, at most 5 candles old |
| 3 | Close > pivot value | Candle closes above the pullback pivot |
| 4 | Bullish candle | Close > Open |
| 5 | BOS confirmation (optional) | Break of Structure after CHoCH (when RequireBosConfirmation is enabled) |

### Short entry (mirror of long)

Same logic with reversed conditions — bearish CHoCH, ZigZag High pivot, close below pivot, bearish candle.

## Settings

| Parameter | Default | Description |
|-----------|---------|-------------|
| `RequireBosConfirmation` | false | choch.secondary.pullback: require a BOS event between CHoCH and signal |
| `MinimumBreakPercentage` | 0 | How far the swing has to go beyond the broken level, in percent of that level; 0 = every break |
| `PullbackMaxCandles` | 20 | choch.primary.pullback: the entry has to come within this number of candles after the close beyond the level |

## Indicators used

| Indicator | Purpose |
|-----------|---------|
| ZigZag (Primary or Secondary) | Trend structure and pivot detection |
| BOS (Break of Structure) | Trend confirmation and give-up condition |
| SymbolTrend | Trend state calculation |

## Strategy type

- **Trend-reversal / structural**
- Four variants: 2 trend depths × 2 entry modes (direct / pullback)
- Experimental (DEBUG-only)

## File structure

```
CryptoScanner.Analyzers/Choch/
├── ChochPlugin.cs                                # Plugin registration (4 variants)
├── ChochSettings.cs                              # Settings (RequireBosConfirmation, MinimumBreakPercentage, PullbackMaxCandles)
├── Choch.md                                      # This document
└── Signal/
    ├── SignalChochLongBase.cs                     # Shared long logic (CHoCH + trend + pullback)
    ├── SignalChochShortBase.cs                    # Shared short logic
    ├── ChochPullback.cs                           # The pullback to the level (choch.primary.pullback)
    ├── SignalChochPrimaryLong.cs                  # Primary trend, direct entry
    ├── SignalChochPrimaryShort.cs                 # Primary trend, direct entry
    ├── SignalChochPrimaryPullbackLong.cs          # Primary trend, pullback entry
    ├── SignalChochPrimaryPullbackShort.cs         # Primary trend, pullback entry
    ├── SignalChochSecondaryLong.cs                # Secondary trend, direct entry
    ├── SignalChochSecondaryShort.cs               # Secondary trend, direct entry
    ├── SignalChochSecondaryPullbackLong.cs        # Secondary trend, pullback entry
    └── SignalChochSecondaryPullbackShort.cs       # Secondary trend, pullback entry
```

Enum values: `CryptoSignalStrategy.ChochPrimary = 60`, `ChochPrimaryPullback = 61`, `ChochSecondary = 62`, `ChochSecondaryPullback = 63`

## Registration

Registered as a DEBUG-only strategy in `AnalyzerRegistration.cs`. Strategy names in the UI: **choch.primary**, **choch.primary.pullback**, **choch.secondary**, **choch.secondary.pullback**.
