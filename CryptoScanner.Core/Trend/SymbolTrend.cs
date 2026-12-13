using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;

using System.Diagnostics;
using System.Text;

namespace CryptoScanner.Core.Trend;

public class SymbolTrend
{
    /// <summary>
    /// The symbol's finest interval that holds candles, or null when it has none at all.
    /// SymbolIntervalList is ordered by IntervalPeriod, so the first hit is the finest one.
    /// </summary>
    private static CryptoSymbolInterval? FindFinestIntervalWithCandles(CryptoSymbol symbol)
    {
        foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
        {
            if (symbolInterval.CandleList.LastCandle.OpenTime != 0)
                return symbolInterval;
        }
        return null;
    }


    /// <summary>
    /// Feed every ZigZag of this symbol the candles it has not seen yet, without interpreting a trend:
    /// the two of the trend settings on every interval the symbol trend uses, plus any other one already
    /// cached on an interval (a strategy with its own trend settings).
    /// <para>
    /// For the emulator, on a chunk boundary just before it prunes and before every stored state
    /// (13-12-2026). The emulator only asks a coin for its trend when that coin gives a signal, while the
    /// live scanner feeds every coin every thirty seconds through the market trend. A coin that stayed
    /// quiet longer than the candles the emulator keeps lost the candles in between: its ZigZag jumped
    /// over them, which live never does, and which a run that goes on from a stored state could not
    /// rebuild. The trend data itself (Time, PrevTime, the pivots written on it) is left alone, so the
    /// strategies that compare two consecutive trend calculations see no extra calculation.
    /// </para>
    /// </summary>
    /// <returns>How many indicators were fed or built.</returns>
    public static async Task<int> FeedAllZigZagsAsync(CryptoSymbol symbol)
    {
        int fed = 0;
        await symbol.Data.TrendLock.WaitAsync();
        try
        {
            SettingsZigZag primary = GlobalData.Settings.Trend.Primary;
            SettingsZigZag secondary = GlobalData.Settings.Trend.Secondary;
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
                if (symbolInterval.CandleList.Count == 0)
                    continue;

                // The keys in a fixed order, so the work is the same on every run
                List<(TrendType trendType, bool useHighLow)> keys = [];
                // The symbol trend skips the weekly interval, so nothing builds one there
                if (interval.IntervalPeriod != CryptoIntervalPeriod.interval1w)
                {
                    keys.Add((primary.TrendType, primary.UseHighLow));
                    if (!keys.Contains((secondary.TrendType, secondary.UseHighLow)))
                        keys.Add((secondary.TrendType, secondary.UseHighLow));
                }
                foreach (var key in symbolInterval.ZigZagIndicators.Keys.OrderBy(k => k.trendType).ThenBy(k => k.useHighLow))
                {
                    if (!keys.Contains(key))
                        keys.Add(key);
                }

                foreach (var (trendType, useHighLow) in keys)
                {
                    if (await TrendCalculator.FeedZigZagAsync(symbol, interval, symbolInterval.CandleList, trendType, useHighLow) != null)
                        fed++;
                }
            }
        }
        finally
        {
            symbol.Data.TrendLock.Release();
        }
        return fed;
    }


    public static async Task<CryptoTrendData> CalculateSymbolTrendAsync(CryptoSymbol symbol, SettingsZigZag trend, StringBuilder? log = null)
    {
        // SymbolTrend is summarized in the Symbol.Data.TrendPrimary/Secondary and is calculated from the Interval.TrendPrimary/Secondary
        CryptoTrendData symbolTrend = trend.TrendType == TrendType.Primary ? symbol.Data.TrendPrimary : symbol.Data.TrendSecondary;

        // Profiling: time the whole trend calculation (any exit path) — see PipelineProfiler.
        long profTrendStart = Stopwatch.GetTimestamp();
        try
        {
            long profLockStart = Stopwatch.GetTimestamp();
            await symbol.Data.TrendLock.WaitAsync();
            PipelineProfiler.RecordTrendLockWait(Stopwatch.GetTimestamp() - profLockStart);
            try
            {
                // Timing marker: how far the data has advanced, used to decide whether the summary
                // needs recalculating. Taken from the FINEST interval that actually has candles,
                // not from 1m specifically — the trend itself covers 15m up to 1d and has no reason
                // to depend on minute data being present. It used to read interval1m directly, and
                // in an emulator run on a coarser base interval that list stays empty: the method
                // then bailed out on the line marked "should never happen" and the trend silently
                // froze at its warmup value for the entire run.
                CryptoSymbolInterval? symbolInterval = FindFinestIntervalWithCandles(symbol);
                if (symbolInterval == null)
                    return symbolTrend; // no candles at all for this symbol
                CandleTime candleIntervalEnd = symbolInterval.CandleList.LastCandle.OpenTime;

                // the log parameter is only present when called from the CommandShowTrendInfo()
                if (symbolTrend.Time == null || candleIntervalEnd > symbolTrend.Time || log != null)
                {
                    string text;
                    int weightSum = 0;
                    int weightMax = 0;
                    symbolTrend.Time = candleIntervalEnd;

                    foreach (var interval in GlobalData.IntervalList)
                    {
                        // Exclude the 1 week interval (its a new interval which adds a lot of weight)
                        if (interval.IntervalPeriod == CryptoIntervalPeriod.interval1w)
                            continue;

                        bool isCached = false;
                        symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
                        if (symbolInterval.CandleList.LastCandle.OpenTime == 0)
                            return symbolTrend; // should never happen
                        CryptoTrendData intervalTrend = trend.TrendType == TrendType.Primary ? symbolInterval.TrendPrimary : symbolInterval.TrendSecondary;
                        CryptoTrendData intervalTrendBos = trend.TrendType == TrendType.Primary ? symbolInterval.TrendBosPrimary : symbolInterval.TrendBosSecondary;
                        candleIntervalEnd = symbolInterval.CandleList.LastCandle.OpenTime;
                        if (intervalTrend.Time == null || candleIntervalEnd > intervalTrend.Time || log != null)
                        {
                            // Do NOT pre-set intervalTrend.Time here. TrendCalculator saves intervalTrend.Time
                            // into PrevTime before overwriting it with maxDate. Pre-setting it here would cause
                            // PrevTime == Time, making the consecutive-candle check in SignalTrendShort/Long
                            // (PrevTime + Interval.Duration == Time) always fail.
                            //
                            // CalculateBothAsync builds the ZigZag once and feeds it to both the Dow and the
                            // BOS interpretation, writing each to its own trend-data slot.
                            await TrendCalculator.CalculateBothAsync(symbol, interval, symbolInterval.CandleList,
                                intervalTrend, intervalTrendBos, trend, log);
                        }
                        else isCached = true;

                        int intervalWeight = (int)interval.Duration;
                        if (intervalTrend.Trend == CryptoTrendIndicator.Bullish)
                            weightSum += intervalWeight;
                        else if (intervalTrend.Trend == CryptoTrendIndicator.Bearish)
                            weightSum -= intervalWeight;
                        weightMax += intervalWeight;

                        // Only with a log: on the emulator path this ran on every recompute for every
                        // interval, a dozen interpolations nobody read
                        if (log != null)
                        {
                            text = $"{symbol.Name} {interval.Name} {intervalTrend.Trend} weight={intervalWeight} sum={weightSum}";
                            if (isCached)
                                text += " (cached)";
                            log.AppendLine(text);
                        }
                        //ScannerLog.Logger.Debug("SymbolTrend.Calculate " + text);
                    }
                    symbolTrend.Percentage = 100 * (float)weightSum / weightMax;

                    //// BOS/CHoCH calculation runs on the Primary ZigZag only
                    //if (trend.TrendType == TrendType.Primary)
                    //{
                    //    int weightSumBos = 0;
                    //    int weightMaxBos = 0;
                    //    foreach (var bosInterval in GlobalData.IntervalList)
                    //    {
                    //        if (bosInterval.IntervalPeriod == CryptoIntervalPeriod.interval1w)
                    //            continue;
                    //        CryptoSymbolInterval bosSymbolInterval = symbol.GetSymbolInterval(bosInterval.IntervalPeriod);
                    //        CandleTime bosIntervalEnd = bosSymbolInterval.LastCandle.OpenTime;
                    //        if (bosSymbolInterval.TrendBos.Time == null || bosIntervalEnd > bosSymbolInterval.TrendBos.Time || log != null)
                    //        {
                    //            await TrendIntervalBos.CalculateAsync(symbol, bosInterval, bosSymbolInterval.CandleList,
                    //                bosSymbolInterval.TrendBos, trend, log);
                    //        }

                    //        int weightBos = (int)bosInterval.Duration;
                    //        if (bosSymbolInterval.TrendBos.Trend == CryptoTrendIndicator.Bullish)
                    //            weightSumBos += weightBos;
                    //        else if (bosSymbolInterval.TrendBos.Trend == CryptoTrendIndicator.Bearish)
                    //            weightSumBos -= weightBos;
                    //        weightMaxBos += weightBos;
                    //    }
                    //    symbol.Data.TrendBos.Time = symbolTrend.Time;
                    //    symbol.Data.TrendBos.Percentage = 100 * (float)weightSumBos / weightMaxBos;
                    //}

                    if (log != null)
                    {
                        log.AppendLine("");
                        text = $"{symbol.Name} sum ={weightSum} / {weightMax} = {symbolTrend.Percentage:N2}";
                        log.AppendLine(text);
                    }
                    //ScannerLog.Logger.Debug("SymbolTrend.Calculate " + text);
                }
            }
            finally
            {
                symbol.Data.TrendLock.Release();
            }
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "");
            GlobalData.AddTextToLogTab("");
            GlobalData.AddTextToLogTab(error.ToString());
        }
        finally
        {
            PipelineProfiler.RecordTrend(Stopwatch.GetTimestamp() - profTrendStart);
        }
        return symbolTrend;
    }
}