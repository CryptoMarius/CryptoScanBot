using CryptoScanner.Core.Enums;

namespace CryptoScanner.Core.Model;

/// <summary>
/// The signal a chart was opened from. Both charts draw one vertical line on its candle, the way
/// the open of a position is marked. A value, so selecting the same signal again is no change.
/// </summary>
public sealed record ChartSignalMarker(string SymbolBase, string SymbolQuote, DateTime CloseDate,
    decimal SignalPrice, CryptoTradeSide Side)
{
    public static ChartSignalMarker From(CryptoSignal signal) =>
        new(signal.Symbol.Base, signal.Symbol.Quote, signal.CloseDate, signal.SignalPrice, signal.Side);

    /// <summary>
    /// The open time of the candle the signal belongs to. The close time of a signal is the open time
    /// of the NEXT candle, so aligning that puts the line one candle too late. On another interval
    /// than the signal's own this is the candle in which the signal candle closed.
    /// </summary>
    /// <param name="intervalDuration">Duration in minutes of the interval the chart shows.</param>
    public CandleTime GetCandleOpenTime(uint intervalDuration) =>
        CandleTime.AlignFromDateTime(CloseDate.AddMinutes(-1), intervalDuration);

    /// <summary>
    /// The two pieces of the line: from 10% above and below the signal price up to 1% off the wicks
    /// of the candle the line stands on, so that candle stays readable.
    /// </summary>
    /// <param name="candles">The candles the chart draws, the running one included.</param>
    public (decimal Top, decimal Above, decimal Below, decimal Bottom) GetLineBounds(
        IEnumerable<CryptoCandle> candles, CandleTime openTime)
    {
        decimal above = SignalPrice;
        decimal below = SignalPrice;
        foreach (CryptoCandle candle in candles)
        {
            if (candle.OpenTime == openTime)
            {
                above = 1.01m * candle.High;
                below = 0.99m * candle.Low;
                break;
            }
        }
        return (Math.Max(1.1m * SignalPrice, above), above, below, Math.Min(0.9m * SignalPrice, below));
    }
}
