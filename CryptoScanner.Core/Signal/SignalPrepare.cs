using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings.Strategy;
using CryptoScanner.Core.Zones;

using System.Diagnostics;

namespace CryptoScanner.Core.Signal;

public class SignalPrepare
{
    private enum SignalPrepareKind
    {
        Dlz,
        Fvg,
        Smc,
        Indicator,
    }

    // prepare - strategy + intervallist
    // advantage 1: It makes it easier to seperate from the remaining code
    // advantage 2: this saves a call to the prepare indicators (otherwise long + short call)
    // advantage 3: prepare the fvg and dlz for other intervals than the signal interval (1h vs 1m)
    private static Dictionary<SignalPrepareKind, SortedList<string, CryptoInterval>> Preparing { get; set; } = [];

    //public static bool ZoneDlzActive() 
    //    => Preparing.ContainsKey(SignalPrepareKind.Dlz);

    public static bool ZoneFvgActive()
        => Preparing.ContainsKey(SignalPrepareKind.Fvg);

    /// <summary>True when the given interval is in the effective DLZ prep bucket
    /// (settings + strategy-driven defaults).</summary>
    public static bool IsDlzInterval(string intervalName)
        => Preparing.TryGetValue(SignalPrepareKind.Dlz, out var list) && list.ContainsKey(intervalName);

    /// <summary>All interval names in the effective DLZ prep bucket.</summary>
    public static IEnumerable<string> EffectiveDlzIntervals
        => Preparing.TryGetValue(SignalPrepareKind.Dlz, out var list) ? list.Keys : [];

    /// <summary>
    /// Whether any ENABLED strategy reads zones of this kind: the zone strategy of the kind itself,
    /// a plugin that declares RequiresDlzZones, or a strategy whose settings demand the kind
    /// (RequireZone on candlepattern and failedbreakout). A filled ZonesXxx.IntervalList used to
    /// mean "calculate", full stop - a storsi queue line copied from a dlz line dragged the whole
    /// dominant-level calculation along for a strategy that never looks at it (open point 32).
    /// </summary>
    private static bool AnyEnabledStrategyUsesZones(string kind)
    {
        bool Enabled(string name) => GlobalData.Settings.Signal.Long.Strategy.Contains(name)
            || GlobalData.Settings.Signal.Short.Strategy.Contains(name);

        foreach (AlgorithmDefinition strategyDef in RegisterAlgorithms.AlgorithmDefinitionList.Values)
        {
            if (!Enabled(strategyDef.Name))
                continue;
            // The zone strategy of this kind: dlz, fvg, smc (and their variants, dlz.xxx).
            if (strategyDef.IsZoneStrategy && strategyDef.Name.StartsWith(kind, StringComparison.OrdinalIgnoreCase))
                return true;
            SettingsSignalStrategyBase? settings = PluginManager.LiveSettings(strategyDef.Name);
            if (settings != null && settings.RequiredZoneKinds.Any(k => k.Equals(kind, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        if (kind.Equals("dlz", StringComparison.OrdinalIgnoreCase) && AnyEnabledStrategyRequiresDlzZones())
            return true;
        return false;
    }

    /// <summary>Whether an enabled strategy reads the dominant level zones, see <see cref="AnyEnabledStrategyUsesZones"/>.</summary>
    public static bool EnabledStrategyReadsDlzZones() => AnyEnabledStrategyUsesZones("dlz");

    private static bool AnyEnabledStrategyRequiresDlzZones()
    {
        foreach (var plugin in PluginManager.LoadedPlugins.Values.Distinct())
        {
            if (!plugin.RequiresDlzZones)
                continue;
            foreach (var strategy in plugin.Strategies)
            {
                if (GlobalData.Settings.Signal.Long.Strategy.Contains(strategy.Name) ||
                    GlobalData.Settings.Signal.Short.Strategy.Contains(strategy.Name))
                    return true;
            }
        }
        return false;
    }


    /// <summary>
    /// Union of every interval registered by <see cref="Prepare"/> across all four
    /// <c>SignalPrepareKind</c> buckets (Indicator + DLZ + FVG + SMC). This is the full set
    /// of intervals the engine maintains CandleLists for — the emulator's TickRunner uses it
    /// to decide which intervals to keep warm, and avoids duplicating Prepare's strategy /
    /// zone / forced-1m logic in a second place.
    /// </summary>
    /// <summary>
    /// The intervals the normal strategies get their indicators prepared on, shortest first.
    /// </summary>
    internal static IEnumerable<string> IndicatorIntervals
        => Preparing.TryGetValue(SignalPrepareKind.Indicator, out var bucket) ? bucket.Keys : [];

    public static List<CryptoInterval> GetActiveIntervals()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CryptoInterval>();
        foreach (var bucket in Preparing.Values)
        {
            foreach (var (name, interval) in bucket)
            {
                if (seen.Add(name))
                    result.Add(interval);
            }
        }
        result.Sort((a, b) => a.Duration.CompareTo(b.Duration));
        return result;
    }

    // The buckets are keyed on the interval NAME (that is what the lookups ask for), but ordered
    // by DURATION, shortest first. Ordered by name the walk went 15m, 1d, 1h, 1m, 2h, 30m, 4h, 5m,
    // and IndicatorData.ApplyLux, which wants the Lux value of the 5m candle that closed on the
    // same tick, found the 5m Data not filled yet for 15m/30m/1h and fell back to the full
    // recalculation every time - in 413 runs "from 5m data" never got above zero (open point 89).
    private static readonly IComparer<string> IntervalNameByDuration = Comparer<string>.Create(
        (a, b) => GlobalData.IntervalListPeriodName[a].Duration.CompareTo(GlobalData.IntervalListPeriodName[b].Duration));

    private static void Add(SignalPrepareKind kind, string intervalName)
    {
        CryptoInterval interval = GlobalData.IntervalListPeriodName[intervalName];
        Preparing.TryAdd(kind, new SortedList<string, CryptoInterval>(IntervalNameByDuration));
        Preparing[kind].TryAdd(intervalName, interval);
    }

    public static void Prepare()
    {
        // Default setup
        Preparing.Clear();

        // The strategies and intervals start over here (settings applied, emulator run started), so
        // the "indicators not ready" bookkeeping of SignalCreate starts over with them.
        SignalCreate.ResetIndicatorsNotReadyLog();


        foreach (AlgorithmDefinition strategyDef in RegisterAlgorithms.AlgorithmDefinitionList.Values)
        {
            // long or short does not matter for the prepare
            if (GlobalData.Settings.Signal.Long.Strategy.Contains(strategyDef.Name) ||
                GlobalData.Settings.Signal.Short.Strategy.Contains(strategyDef.Name))
            {
                if (!strategyDef.IsZoneStrategy)
                {
                    // The same list SignalExecute runs on, or this strategy would ask for candles
                    // whose indicators were never prepared. A strategy with a list of its own gets
                    // exactly that list, whether or not the side happens to tick those intervals.
                    //
                    // Per side, as SignalExecute.Prepare does (04-12-2026): a long-only stobb.band run
                    // also prepared the intervals of the short side (1m, 2m, 3m) that no strategy read,
                    // 2.1 preparations per 1m candle instead of 0.77 (emulator run 2528).
                    if (GlobalData.Settings.Signal.Long.Strategy.Contains(strategyDef.Name))
                    {
                        foreach (string intervalName in SignalExecute.IntervalsFor(strategyDef, GlobalData.Settings.Signal.Long.Interval))
                        {
                            Add(SignalPrepareKind.Indicator, intervalName);
                        }
                    }
                    if (GlobalData.Settings.Signal.Short.Strategy.Contains(strategyDef.Name))
                    {
                        foreach (string intervalName in SignalExecute.IntervalsFor(strategyDef, GlobalData.Settings.Signal.Short.Interval))
                        {
                            Add(SignalPrepareKind.Indicator, intervalName);
                        }
                    }
                }
                else
                {
                    // Every zone strategy is prepared on 1m — that is what makes it a zone strategy.
                    // Used to be three separate branches naming FVG, DLZ and SMC by enum value, all
                    // three doing exactly this.
                    Add(SignalPrepareKind.Indicator, "1m");
                }
            }
        }

        // These are seperate intervals on which the FVG is calculated
        foreach (string intervalName in GlobalData.Settings.Signal.ZonesFvg.IntervalList)
        {
            Add(SignalPrepareKind.Fvg, intervalName);
        }
        // These are seperate intervals on which the DLZ is calculated
        foreach (string intervalName in GlobalData.Settings.Signal.ZonesDlz.IntervalList)
        {
            Add(SignalPrepareKind.Dlz, intervalName);
        }
        // When a strategy that depends on DLZ zones is enabled but ZonesDlz.IntervalList
        // is empty, fall back to "1h" so zones are always calculated.
        if (!Preparing.ContainsKey(SignalPrepareKind.Dlz) || Preparing[SignalPrepareKind.Dlz].Count == 0)
        {
            if (AnyEnabledStrategyRequiresDlzZones())
                Add(SignalPrepareKind.Dlz, "1h");
        }
        // Separate intervals on which the SMC order blocks are calculated.
        foreach (string intervalName in GlobalData.Settings.Signal.ZonesSmc.IntervalList)
        {
            Add(SignalPrepareKind.Smc, intervalName);
        }

        // A configured kind that no enabled strategy reads is not calculated (open point 32). Said
        // once, here, so a queue line or a settings file with a forgotten interval list is not a
        // silent hour of dominant-level work.
        //
        // Emulator only. The live scanner calculates a configured interval list whether or not an
        // enabled strategy reads it: the zones are then already there, and kept up to date, by the
        // time somebody opens the chart, instead of the chart starting a full DLZ calculation of
        // its own. In a replay nobody opens a chart, so there it is only wasted work.
        if (GlobalData.IsEmulatorMode)
        {
            foreach (var (kindEnum, kindName) in new[] { (SignalPrepareKind.Dlz, "dlz"), (SignalPrepareKind.Fvg, "fvg"), (SignalPrepareKind.Smc, "smc") })
            {
                if (Preparing.TryGetValue(kindEnum, out var bucket) && bucket.Count > 0 && !AnyEnabledStrategyUsesZones(kindName))
                {
                    GlobalData.AddTextToLogTab($"Zones {kindName}: interval list {string.Join(",", bucket.Keys)} is set but no enabled strategy reads these zones, not calculated");
                    Preparing.Remove(kindEnum);
                }
            }
        }


        // Remove the unused items
        foreach (var item in Preparing.ToList())
        {
            if (item.Value.Count == 0)
            {
                Preparing.Remove(item.Key);
            }
        }
    }



    /// <summary>
    /// How often the SMC detection on an interval boundary found the zone lock taken and had to
    /// wait for a later 1m candle. Makes the collision with the DLZ recalculation measurable,
    /// which it never was (open point 85).
    /// </summary>
    public static int SmcDetectDeferred;

    private static IEnumerable<CryptoInterval> IntervalsOf(SignalPrepareKind kind)
        => Preparing.TryGetValue(kind, out SortedList<string, CryptoInterval>? bucket) ? bucket.Values : [];


    public static async Task ExecuteAsync(CryptoSymbol symbol, CryptoCandle lastCandle1m, CandleTime lastCandle1mCloseTime)
    {
        // Prepare all the indicators on the requested intervals
        // The indexList contains only the checked intervals for the normal strategies
        if (Preparing.TryGetValue(SignalPrepareKind.Indicator, out SortedList<string, CryptoInterval>? indexList))
        {
            foreach (var interval in indexList.Values)
            {
                if (lastCandle1mCloseTime % interval.Duration == 0)
                {
                    // Remark: The candle in the requested interval could be missing in action.
                    // Its something I did not expect in the beginning of this application.

                    // To the start of the candle for that interval
                    CandleTime candleOpenTime = lastCandle1mCloseTime - interval.Duration;
                    IndicatorEngine.PrepareIndicators(symbol, interval, candleOpenTime);
                }
            }
        }

        // A coin that comes back after skipped candles (or the first candle of a run): its zones missed
        // everything in between. Emulator only (30-12-2026); the live scanner resets the cursors when a
        // coin gets its candles fetched again (CandleBase.GetCandlesForAllIntervalsAsync).
        if (GlobalData.IsEmulatorMode && symbol.Data.LastCandleSkipped
            && (Preparing.ContainsKey(SignalPrepareKind.Dlz) || Preparing.ContainsKey(SignalPrepareKind.Fvg) || Preparing.ContainsKey(SignalPrepareKind.Smc)))
        {
            await ZoneCatchUp.ExecuteAsync(symbol, lastCandle1mCloseTime,
                IntervalsOf(SignalPrepareKind.Dlz), IntervalsOf(SignalPrepareKind.Fvg), IntervalsOf(SignalPrepareKind.Smc));
            // This candle is included in it
            return;
        }

        // Scan dlz zones
        // The indexList contains only the checked intervals for the dlz strategy
        if (Preparing.TryGetValue(SignalPrepareKind.Dlz, out indexList))
        {
            foreach (var interval in indexList.Values)
            {
                if (lastCandle1mCloseTime % interval.Duration == 0)
                {
                    CryptoSymbolInterval symbolInterval = symbol.Data.Get(interval.IntervalPeriod);

                    // Apply this candle to the open zones on EVERY interval boundary, before the
                    // trigger range below decides whether a recalculation is due at all. The touch
                    // and weakening rules only ever ran inside such a recalculation, so a price that
                    // sat quietly inside a zone invalidated nothing - see ZoneDlz.InvalidateRealtime.
                    // This is what ZoneFvg.Detect already does for the FVG zones.
                    ZoneDlz.InvalidateRealtime(symbol, interval, lastCandle1mCloseTime);

                    // Scan for new zones if candle is outside of the previous primary trend
                    decimal valueLow = lastCandle1m.GetLowValue(false);
                    decimal valueHigh = lastCandle1m.GetHighValue(false);
                    if (symbolInterval.Dlz.TriggerRangeLow == null || valueLow < symbolInterval.Dlz.TriggerRangeLow ||
                       symbolInterval.Dlz.TriggerRangeHigh == null || valueHigh > symbolInterval.Dlz.TriggerRangeHigh)
                    {
                        // Diagnostics, deliberately switched off on 18-08-2026 - it was 40% of the log file. Left in place to switch back on.
                        // Switched back ON on 22-08-2026 for one night, to measure whether the split
                        // between the swing values and the trigger range actually cuts the number of
                        // recalculations that end on nothing. Both pairs are printed: the swings say
                        // where the trend is, the trigger range says how far we had already asked. If
                        // the split works, a symbol no longer starts from identical bounds hour after
                        // hour. SWITCH THIS BACK OFF after the measurement - it was 40% of the log.
                        //
                        // Switched off again on 23-08-2026, the measurement is done. Run 230 wrote
                        // 35,169 of these lines, and they answered the question: 48 of those
                        // recalculations produced no zone at all (0.14%), against the 148-out-of-161
                        // the split was meant to fix. The trigger is no longer where the waste is.
                        //var dlzZones = symbolInterval.Dlz.Zones;
                        //GlobalData.AddTextToLogTab($"DLZ diag {symbol.Name} {interval.Name} recalc triggered " +
                        //    $"(swingLow {symbolInterval.Dlz.LastSwingLow}, " +
                        //    $"swingHigh {symbolInterval.Dlz.LastSwingHigh}, " +
                        //    $"triggerLow {symbolInterval.Dlz.TriggerRangeLow}→{valueLow}, " +
                        //    $"triggerHigh {symbolInterval.Dlz.TriggerRangeHigh}→{valueHigh}) " +
                        //    $"open zones before: long={dlzZones.LongOpen.Count} short={dlzZones.ShortOpen.Count}");
                        // Avoid duplicate calculation: remember the widest range seen so far, so only a
                        // candle that breaks OUT of it triggers the next recalculation.
                        // Assigning both values unconditionally (what happened here before) also moved
                        // the opposite bound INWARDS - a new low pulled LastSwingHigh down to the high of
                        // that same candle - after which almost any next candle triggered again. In the
                        // log that showed up as "swingHigh 0.3503→0.1827", a swing high walking downwards,
                        // and as a recalculation for nearly every symbol on every hour boundary.
                        //
                        // This widening lives in TriggerRange and no longer in the swing values: those
                        // are written back by CalculatePivots at the end of every recalculation, which
                        // undid the widening and brought the hourly retrigger back through the other
                        // door. See the remarks on CryptoSymbolIntervalZoneCalc.
                        symbolInterval.Dlz.TriggerRangeLow = symbolInterval.Dlz.TriggerRangeLow.HasValue
                            ? Math.Min(symbolInterval.Dlz.TriggerRangeLow.Value, valueLow) : valueLow;
                        symbolInterval.Dlz.TriggerRangeHigh = symbolInterval.Dlz.TriggerRangeHigh.HasValue
                            ? Math.Max(symbolInterval.Dlz.TriggerRangeHigh.Value, valueHigh) : valueHigh;
                        // TODO: This is not 100% correct...

                        // Hand the recalculation to ZoneThreadCalculate instead of running it here.
                        // A DLZ recalculation zooms in on every dominant pivot and fetches the candles
                        // it misses from the exchange, so it can take minutes. This method runs inside
                        // ThreadMonitorCandle, which processes at most four symbols at a time, so doing
                        // the work here stalls the analysis of every other symbol as well: on the first
                        // hour boundary after a restart, when all symbols need a full scan, the 5m
                        // signals arrived up to four and a half minutes late (15-08-2026).
                        //
                        // The emulator keeps the direct call: there is no exchange traffic during a
                        // replay (ZoneCandleEngine.FetchFrom returns early) and the replay thread has to
                        // stay deterministic.
                        if (GlobalData.IsEmulatorMode)
                        {
                            await ZoneThreadCalculate.CalculateZones(symbol, interval);
                            ZoneCatchUp.SettleCursors(symbolInterval, lastCandle1mCloseTime - interval.Duration);
                        }
                        else
                            GlobalData.ThreadZoneCalculate?.AddToQueue(symbol, interval);
                    }
                }
            }
        }


        // Scan fvg zones
        // The indexList contains only the checked intervals for the fvg strategy
        if (Preparing.TryGetValue(SignalPrepareKind.Fvg, out indexList))
        {
            foreach (var interval in indexList.Values)
            {
                if (lastCandle1mCloseTime % interval.Duration == 0)
                {
                    long profFvgStart = Stopwatch.GetTimestamp();
                    ZoneFvg.Detect(symbol, interval, lastCandle1mCloseTime);
                    PipelineProfiler.RecordFvgInline(Stopwatch.GetTimestamp() - profFvgStart);
                }
            }
        }


        // Recompute SMC order blocks on the zone-interval boundary. ZoneSmc.Detect is a cheap
        // full rebuild from the in-memory candles and now also writes the diff to the DB
        // through ThreadSaveObjects. The ZoneLock guards the SmcZones swap and the DB queueing
        // against the DLZ worker and any concurrent chart-driven Detect. Non-blocking try
        // (Wait(0)): if the lock is currently held (e.g. DLZ recalculation on this symbol),
        // skip this tick — the next 1m candle on the same interval boundary will retry.
        if (Preparing.TryGetValue(SignalPrepareKind.Smc, out indexList))
        {
            foreach (var interval in indexList.Values)
            {
                // Or a retry: the comment above promised "the next 1m candle", but without the flag
                // the next attempt was the next interval boundary (open point 85).
                CryptoSymbolIntervalSmc smc = symbol.GetSymbolInterval(interval.IntervalPeriod).Smc;
                if (lastCandle1mCloseTime % interval.Duration == 0 || smc.DetectPending)
                {
                    if (symbol.Data.ZoneLock.Wait(0))
                    {
                        try
                        {
                            smc.DetectPending = false;
                            long profSmcStart = Stopwatch.GetTimestamp();
                            ZoneSmc.Detect(symbol, interval);
                            PipelineProfiler.RecordSmcInline(Stopwatch.GetTimestamp() - profSmcStart);
                        }
                        finally
                        {
                            symbol.Data.ZoneLock.Release();
                        }
                    }
                    else
                    {
                        if (!smc.DetectPending)
                            Interlocked.Increment(ref SmcDetectDeferred);
                        smc.DetectPending = true;
                    }
                }
            }
        }
    }
}
