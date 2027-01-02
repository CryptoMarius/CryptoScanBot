using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.Core.Zones;

/// <summary>
/// Brings the zones of one coin up to date when it is analysed again after candles that were not
/// (30-12-2026, emulator only).
/// <para>
/// A coin below the minimum volume is skipped before SignalPrepare runs (PositionMonitor.PrepareCandleAsync),
/// so nothing looked at its zones in that time: a gap that appeared was never found, and a zone price had
/// closed through stayed open. FVG only looks at the candle that just closed, so it never made up for it;
/// DLZ did so only when price left its trigger range. In the emulator the candles of such a coin are not
/// even in memory any more (CoinParticipation).
/// </para>
/// <para>
/// Every kind goes on from its own cursor, over exactly the candles it missed, read back from the candle
/// store when they are not in memory. A kind that never ran scans the last
/// <see cref="CandleTools.CandleCountFetch"/> candles, so a run starts with the zones of its warmup.
/// </para>
/// </summary>
public static class ZoneCatchUp
{
    /// <summary>
    /// Catch up every given interval to the last candle that closed at <paramref name="closeTime"/>. That
    /// candle is included, so the caller must not hand it to the zones again.
    /// </summary>
    internal static async Task ExecuteAsync(CryptoSymbol symbol, CandleTime closeTime,
        IEnumerable<CryptoInterval> dlzIntervals, IEnumerable<CryptoInterval> fvgIntervals, IEnumerable<CryptoInterval> smcIntervals)
    {
        List<CryptoInterval> dlz = [.. dlzIntervals];

        await symbol.Data.ZoneLock.WaitAsync();
        try
        {
            // The first DLZ calculation of a run clears the lists of all three kinds to load them. Before
            // the FVG scan below, or that scan would be wiped by it.
            if (dlz.Count > 0)
                ZoneThreadCalculate.LoadZonesOnce(symbol);

            foreach (CryptoInterval interval in fvgIntervals)
                await ZoneFvg.CatchUpAsync(symbol, interval, LastClosed(closeTime, interval));
        }
        finally
        {
            symbol.Data.ZoneLock.Release();
        }

        // Takes the ZoneLock itself
        foreach (CryptoInterval interval in dlz)
            await CatchUpDlzAsync(symbol, interval, LastClosed(closeTime, interval));

        await symbol.Data.ZoneLock.WaitAsync();
        try
        {
            foreach (CryptoInterval interval in smcIntervals)
            {
                CryptoSymbolIntervalSmc smc = symbol.GetSymbolInterval(interval.IntervalPeriod).Smc;
                // The detection goes on from its cursor by itself, but only over candles in memory
                if (smc.ProcessedCandleMarker is CandleTime cursor)
                {
                    var settings = GlobalData.Settings.Signal.ZonesSmc;
                    int lookback = Math.Max(settings.AverageWindow, settings.BaseMaxCandles) + 2;
                    await LoadCandlesAsync(symbol, interval, cursor - lookback * interval.Duration, LastClosed(closeTime, interval));
                }
                smc.DetectPending = false;
                ZoneSmc.Detect(symbol, interval);
            }
        }
        finally
        {
            symbol.Data.ZoneLock.Release();
        }
    }


    /// <summary>The open time of the last candle of <paramref name="interval"/> that is complete at <paramref name="closeTime"/>.</summary>
    internal static CandleTime LastClosed(CandleTime closeTime, CryptoInterval interval)
        => closeTime.AlignToIntervalMinutes(interval.Duration) - interval.Duration;


    private static async Task CatchUpDlzAsync(CryptoSymbol symbol, CryptoInterval interval, CandleTime lastClosed)
    {
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
        SettingsKey(out var dlzKey, out var trendKeys);

        // The incremental calculation catches up by itself as long as its pivots are still there and its
        // cursor lies inside the candle window. Otherwise the pivots start again from the window, and then
        // a zone from before it is carried along without being looked at: give those the candles they
        // missed first.
        CandleTime windowStart = lastClosed + interval.Duration - CandleTools.CandleCountFetch * interval.Duration;
        bool pivotsKept = symbolInterval.ZigZagIndicators.TryGetValue(dlzKey, out ZigZagIndicator? indicator)
            && indicator.LastFedCandleTime != null && symbolInterval.Dlz.CommittedPivotMarker != null;
        if (symbolInterval.Dlz.ProcessedCandleMarker is CandleTime cursor && (!pivotsKept || cursor < windowStart))
        {
            await symbol.Data.ZoneLock.WaitAsync();
            try
            {
                await LoadCandlesAsync(symbol, interval, cursor + interval.Duration, lastClosed);
                ZoneDlz.ApplyMissedCandles(symbolInterval, interval, cursor + interval.Duration, lastClosed);

                symbolInterval.Dlz.ProcessedCandleMarker = null;
                symbolInterval.Dlz.CommittedPivotMarker = null;
                symbolInterval.Dlz.CommittedZones = [];
                symbolInterval.Dlz.Reset();
                // Not when the trend uses the same indicator
                if (!trendKeys.Contains(dlzKey))
                    symbolInterval.ZigZagIndicators.TryRemove(dlzKey, out _);
            }
            finally
            {
                symbol.Data.ZoneLock.Release();
            }
        }

        await ZoneThreadCalculate.CalculateZones(symbol, interval);
        SettleCursors(symbolInterval, lastClosed);
    }


    private static void SettingsKey(out (TrendType, bool) dlzKey, out List<(TrendType, bool)> trendKeys)
    {
        var dlz = GlobalData.Settings.Signal.ZonesDlz.ZigZag;
        var trend = GlobalData.Settings.Trend;
        dlzKey = (dlz.TrendType, dlz.UseHighLow);
        trendKeys = [(trend.Primary.TrendType, trend.Primary.UseHighLow), (trend.Secondary.TrendType, trend.Secondary.UseHighLow)];
    }


    /// <summary>
    /// A calculation leaves its cursor on the candle that is still forming. Put it on the last closed one,
    /// or a coin that is skipped right after it would never be handed that candle.
    /// </summary>
    internal static void SettleCursors(CryptoSymbolInterval symbolInterval, CandleTime lastClosed)
    {
        if (symbolInterval.Dlz.ProcessedCandleMarker > lastClosed)
            symbolInterval.Dlz.ProcessedCandleMarker = lastClosed;
        if (symbolInterval.Fvg.ProcessedCandleMarker > lastClosed)
            symbolInterval.Fvg.ProcessedCandleMarker = lastClosed;
    }


    /// <summary>
    /// Have the candles from <paramref name="from"/> up to and including <paramref name="to"/> in memory.
    /// Not through ZoneCandleGaps.EnsureHistoryLoadedAsync: that asks for a stretch only once per run, and
    /// a coin can leave and come back more than once.
    /// </summary>
    internal static async Task LoadCandlesAsync(CryptoSymbol symbol, CryptoInterval interval, CandleTime from, CandleTime to)
    {
        if (from > to)
            return;
        int count = (int)((to.Minutes - from.Minutes) / interval.Duration) + 1;
        await ZoneCandleEngine.FetchFrom(symbol.Data.ZoneCandleWindows, symbol, interval, from, count);
    }
}
