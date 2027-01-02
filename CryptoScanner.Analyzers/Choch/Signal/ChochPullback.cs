using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

namespace CryptoScanner.Analyzers.Choch.Signal;

/// <summary>
/// The entry of choch.primary.pullback (since 30-12-2026), read from the candles. For a long:
/// <para>
/// 1. a candle closes above the level the last fall started from: the change of character;
/// 2. a later candle comes back to that level;
/// 3. the first green candle that closes above the level again is the entry.
/// </para>
/// <para>
/// It is over when a candle closes below the low the rise started from, or when there is no entry within
/// the maximum number of candles after step 1. One entry per change of character. A short is the mirror image.
/// </para>
/// <para>
/// Not on the ZigZag pivots, as it was before: the primary ZigZag only takes a higher low in after the next
/// higher high, so the pullback was over by the time it showed up.
/// </para>
/// <para>
/// Nothing is remembered here between two candles: an entry that was missed is not made up for later. The
/// caller remembers the swing it fired on, because the ZigZag can drop a small swing afterwards, which puts
/// the level of the same move further away and would give that move a second entry.
/// </para>
/// </summary>
public static class ChochPullback
{
    public static bool IsEntry(CryptoCandleList candles, CryptoCandle last, uint duration, StructureTurn? turn,
        bool isLong, decimal minimumBreakPercentage, int maxCandles, out string text)
    {
        if (turn == null)
        {
            text = "no level to break";
            return false;
        }

        // Asked first, it settles nearly every candle without walking back
        if (!IsBack(last, turn.Level, isLong))
        {
            text = $"no {(isLong ? "bullish close above" : "bearish close below")} the level {turn.Level:N8}";
            return false;
        }

        // Without the start of the move the first close beyond the level may be gone from the window as well,
        // and a later one would pass for a new change of character
        if (!candles.ContainsKey(turn.OriginTime))
        {
            text = "the swing the move started from is outside the candle window";
            return false;
        }

        decimal breakPrice = turn.Level * (1 + (isLong ? minimumBreakPercentage : -minimumBreakPercentage) / 100);
        CandleTime? breakTime = null;
        bool pullback = false;
        for (CandleTime time = turn.OriginTime + duration; time <= last.OpenTime; time += duration)
        {
            if (!candles.TryGetValue(time, out CryptoCandle candle))
                continue;

            if (isLong ? candle.Close < turn.Origin : candle.Close > turn.Origin)
            {
                text = $"closed beyond the swing {turn.Origin:N8} the move started from";
                return false;
            }

            if (breakTime == null)
            {
                bool beyond = isLong
                    ? candle.Close > turn.Level && candle.Close >= breakPrice
                    : candle.Close < turn.Level && candle.Close <= breakPrice;
                if (beyond)
                    breakTime = time;
                continue;
            }

            if (time.Minutes - breakTime.Value.Minutes > maxCandles * duration)
            {
                text = $"no pullback entry within {maxCandles} candles after the CHoCH";
                return false;
            }

            // The candle that comes back may be the one that closes beyond the level again
            if (isLong ? candle.Low <= turn.Level : candle.High >= turn.Level)
                pullback = true;
            if (pullback && IsBack(candle, turn.Level, isLong))
            {
                text = time == last.OpenTime ? "" : "the pullback entry of this CHoCH is behind us";
                return time == last.OpenTime;
            }
        }

        text = breakTime == null ? "no close beyond the level yet" : "waiting for a pullback to the level";
        return false;
    }

    /// <summary>Closed on the right side of the level, in the direction of the trade.</summary>
    private static bool IsBack(CryptoCandle candle, decimal level, bool isLong)
        => isLong
            ? candle.Close > level && candle.Close > candle.Open
            : candle.Close < level && candle.Close < candle.Open;
}
