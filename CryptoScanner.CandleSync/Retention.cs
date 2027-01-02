using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;

namespace CryptoScanner.CandleSync;

/// <summary>
/// How far back an exchange still serves its 1m candles. Before that point nothing is asked and nothing
/// is filled flat: an answer there says nothing about trades. Kraken Spot returns its newest window
/// instead, the others an empty list without an error, and an empty list is what made 1m look like a
/// period without trades (Kraken Spot BTCUSD frozen for 56 days until 29-11-2026, Mexc BTC and ETH in
/// September 2026). Such a hole stays open and visible in the report, for a source that still has it.
/// <para>
/// The exchange's own <see cref="ICandle.OldestAvailable"/> comes first (Kraken Spot, Mexc Perpetual).
/// The table below holds the exchanges that keep a limited window but do not say so, measured: the
/// exchange code itself is left alone, it serves the scanner, which only asks for recent candles.
/// </para>
/// </summary>
internal static class Retention
{
    /// <summary>Minutes of 1m history the exchange still serves, with a margin for the clock</summary>
    private static readonly Dictionary<string, long> Minutes1m = new(StringComparer.OrdinalIgnoreCase)
    {
        // candleSnapshot returns the newest 5000 candles per interval (measured 18-10-2026)
        ["HyperLiquid Spot"] = 5000 - 100,
        ["HyperLiquid Perpetual"] = 5000 - 100,
        // About 30 days of 1m, like Mexc Perpetual (measured 02-12-2026: windows older than that empty)
        // Since 31-12-2026 Mexc Spot says so itself (OldestAvailable), so the fetch skips that part as well
        //["Mexc Spot"] = 29L * 24 * 60,
    };


    /// <summary>The oldest 1m candle the exchange of <paramref name="symbol"/> still serves; null when its history reaches back far enough</summary>
    public static CandleTime? Oldest1m(CryptoSymbol symbol)
    {
        CryptoInterval interval1m = GlobalData.IntervalList[0];
        CandleTime? oldest = symbol.Exchange.GetApiInstance().Candle.OldestAvailable(interval1m);
        if (oldest.HasValue)
            return oldest;
        if (Minutes1m.TryGetValue(symbol.Exchange.Name, out long minutes))
        {
            CandleTime now = CandleTime.AlignFromDateTime(DateTime.UtcNow, 1);
            return new CandleTime((uint)(now.Minutes - minutes));
        }
        return null;
    }
}
