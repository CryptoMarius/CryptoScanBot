using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.Core.Zones;

/// <summary>
/// What a symbol carries in memory from one candle to the next that a warmup cannot rebuild from the
/// candles it loads: the zones (DLZ, FVG, SMC) with the state of their calculation, and which CHoCH
/// event every choch strategy already fired on. Part of the stored state of an emulator run
/// (RunStateSnapshot, 12-12-2026), so an extension goes on with them instead of starting from nothing.
/// <para>
/// Zones run over a much longer period than the candles in memory: an open zone is carried for as long
/// as nothing breaks it, while a warmup only loads a few hundred candles. A rescan after an extension
/// therefore never finds the older zones again.
/// </para>
/// <para>
/// The DLZ calculation goes on the way the live scanner does after a restart: the zones are back, its
/// own cursor is not, so the first recalculation is a full one over the candle window that carries
/// every zone older than that window (ZoneTools.DeleteRemainingZones). Its pivots are a ZigZag that
/// is fed again from the warmup, the same as the trend. FVG and SMC get their cursor back and go on
/// incrementally, exactly where they were.
/// </para>
/// <para>
/// Since 12-12-2026 evening the ZigZag indicators of every interval (trend and DLZ) and the four trend
/// slots go along as well, so the trend does NOT start from the warmup any more: the indicator only
/// accepts a swing beyond its last swing low or high, so a rebuild from 270 candles holds other points
/// than the run had (10m and 15m on KITEUSDT at 2026-02-02, see ZigZagIndicatorState).
/// </para>
/// </summary>
public sealed class SymbolRunState
{
    public string Symbol { get; set; } = "";
    public List<IntervalState> Intervals { get; set; } = [];

    /// <summary>
    /// The coin was not being analysed when the state was taken, so its zones have to catch up on the
    /// first candle that is (<see cref="ZoneCatchUp"/>). False in a state stored before 30-12-2026.
    /// </summary>
    public bool LastCandleSkipped { get; set; }


    /// <summary>The state of one interval of the symbol.</summary>
    public sealed class IntervalState
    {
        public string Interval { get; set; } = "";

        /// <summary>Every zone of the interval, open and closed, of all three kinds.</summary>
        public List<ZoneState> Zones { get; set; } = [];

        public uint? DlzCommittedPivotMarker { get; set; }

        /// <summary>
        /// Up to where the DLZ zones were brought, only stored for a coin that was not being analysed
        /// (<see cref="SymbolRunState.LastCandleSkipped"/>): it says which candles they still have to be given.
        /// </summary>
        public uint? DlzProcessedCandleMarker { get; set; }

        public decimal? DlzTriggerRangeLow { get; set; }
        public decimal? DlzTriggerRangeHigh { get; set; }
        public decimal? DlzLastSwingLow { get; set; }
        public decimal? DlzLastSwingHigh { get; set; }
        public uint? DlzTimeLastSwingPoint { get; set; }

        public uint? FvgProcessedCandleMarker { get; set; }

        public uint? SmcProcessedCandleMarker { get; set; }
        public int SmcCachedAverageWindow { get; set; } = -1;
        public int SmcCachedBaseMaxCandles { get; set; } = -1;
        public bool SmcDetectPending { get; set; }

        /// <summary>Per trend slot (Primary, Secondary, BosPrimary, BosSecondary) the strategy and the event time it fired on.</summary>
        public Dictionary<string, Dictionary<string, uint>> FiredStructureEvents { get; set; } = [];

        /// <summary>The cached ZigZag indicators of the interval (CryptoSymbolInterval.ZigZagIndicators), each as ZigZagIndicator.SaveState.</summary>
        public List<ZigZagState> ZigZags { get; set; } = [];

        /// <summary>Per trend slot (Primary, Secondary, BosPrimary, BosSecondary) the last calculated trend.</summary>
        public Dictionary<string, TrendState> Trends { get; set; } = [];

        internal bool IsEmpty => Zones.Count == 0 && DlzCommittedPivotMarker == null && DlzProcessedCandleMarker == null && DlzTriggerRangeLow == null
            && DlzTriggerRangeHigh == null && DlzLastSwingLow == null && DlzLastSwingHigh == null && DlzTimeLastSwingPoint == null
            && FvgProcessedCandleMarker == null && SmcProcessedCandleMarker == null && !SmcDetectPending
            && FiredStructureEvents.Count == 0 && ZigZags.Count == 0 && Trends.Count == 0;
    }


    /// <summary>One cached ZigZag indicator: its key in the cache and its state.</summary>
    public sealed class ZigZagState
    {
        public int TrendType { get; set; }
        public bool UseHighLow { get; set; }
        public string State { get; set; } = "";
    }


    /// <summary>A trend slot (CryptoTrendData) of an interval. Times in minutes (CandleTime).</summary>
    public sealed class TrendState
    {
        public uint? Time { get; set; }
        public float? Percentage { get; set; }
        public int Trend { get; set; }
        public uint? PrevTime { get; set; }
        public int LastTrend { get; set; }
        public int PrevTrend { get; set; }
        public char? LastPivotType { get; set; }
        public decimal? LastPivotValue { get; set; }
        public uint? LastPivotTime { get; set; }
        public char? PrevPivotType { get; set; }
        public decimal? PrevPivotValue { get; set; }
        public uint? PrevPivotTime { get; set; }
        public List<StructureEventState> StructureEvents { get; set; } = [];
        // Null in a state stored before 30-12-2026; the next trend calculation fills them
        public StructureTurnState? TurnUp { get; set; }
        public StructureTurnState? TurnDown { get; set; }
    }


    /// <summary>The level of a turn of a trend slot and the swing the move started from.</summary>
    public sealed class StructureTurnState
    {
        public decimal Level { get; set; }
        public decimal Origin { get; set; }
        public uint OriginTime { get; set; }
    }


    /// <summary>One BOS/CHoCH event of a trend slot.</summary>
    public sealed class StructureEventState
    {
        public uint Time { get; set; }
        public int Type { get; set; }
        public decimal Price { get; set; }
        public int TrendAfter { get; set; }
        // The broken level; 0 in a state stored before 30-12-2026
        public decimal Level { get; set; }
    }


    /// <summary>One zone, every column and the in-memory bookkeeping of the touches. Times in minutes (CandleTime).</summary>
    public sealed class ZoneState
    {
        public int Id { get; set; }
        public int Kind { get; set; }
        public int Side { get; set; }
        public int Strength { get; set; }
        public int? EmulatorRunId { get; set; }
        public uint OpenTime { get; set; }
        public decimal Top { get; set; }
        public decimal Bottom { get; set; }
        public uint? CloseTime { get; set; }
        public uint? AlarmDate { get; set; }
        public string Description { get; set; } = "";
        public bool IsValid { get; set; }
        public int TouchCount { get; set; }
        public bool ReachedMidpoint { get; set; }
        public uint? LastInsideCandle { get; set; }
        public bool VisitCounted { get; set; }
        public uint? TouchCountingFrom { get; set; }
    }


    /// <summary>The state of <paramref name="symbol"/>, or null when it carries nothing.</summary>
    public static SymbolRunState? Capture(CryptoSymbol symbol)
    {
        SymbolRunState state = new() { Symbol = symbol.Name, LastCandleSkipped = symbol.Data.LastCandleSkipped };
        foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
        {
            if (symbolInterval.Interval == null)
                continue;

            IntervalState item = new()
            {
                Interval = symbolInterval.Interval.Name,
                DlzCommittedPivotMarker = symbolInterval.Dlz.CommittedPivotMarker?.Minutes,
                DlzProcessedCandleMarker = state.LastCandleSkipped ? symbolInterval.Dlz.ProcessedCandleMarker?.Minutes : null,
                DlzTriggerRangeLow = symbolInterval.Dlz.TriggerRangeLow,
                DlzTriggerRangeHigh = symbolInterval.Dlz.TriggerRangeHigh,
                DlzLastSwingLow = symbolInterval.Dlz.LastSwingLow,
                DlzLastSwingHigh = symbolInterval.Dlz.LastSwingHigh,
                DlzTimeLastSwingPoint = symbolInterval.Dlz.TimeLastSwingPoint?.Minutes,
                FvgProcessedCandleMarker = symbolInterval.Fvg.ProcessedCandleMarker?.Minutes,
                SmcProcessedCandleMarker = symbolInterval.Smc.ProcessedCandleMarker?.Minutes,
                SmcCachedAverageWindow = symbolInterval.Smc.CachedAverageWindow,
                SmcCachedBaseMaxCandles = symbolInterval.Smc.CachedBaseMaxCandles,
                SmcDetectPending = symbolInterval.Smc.DetectPending,
            };

            CryptoSymbolIntervalZones dlz = symbolInterval.Dlz.Zones;
            CryptoSymbolIntervalZones fvg = symbolInterval.Fvg.Zones;
            foreach (IEnumerable<CryptoZone> list in new IEnumerable<CryptoZone>[] {
                dlz.LongOpen, dlz.ShortOpen, dlz.LongClosed, dlz.ShortClosed,
                fvg.LongOpen, fvg.ShortOpen, fvg.LongClosed, fvg.ShortClosed,
                symbolInterval.Smc.Zones })
            {
                foreach (CryptoZone zone in list)
                    item.Zones.Add(ToState(zone));
            }

            foreach ((string slot, CryptoTrendData trend) in TrendSlots(symbolInterval))
            {
                if (trend.LastFiredStructureEventTimes.Count > 0)
                    item.FiredStructureEvents[slot] = trend.LastFiredStructureEventTimes.ToDictionary(kv => kv.Key, kv => kv.Value.Minutes);
                if (trend.Time != null)
                    item.Trends[slot] = ToState(trend);
            }

            foreach (var (key, indicator) in symbolInterval.ZigZagIndicators)
            {
                // Not fed yet: the first calculation builds it, the same as in the run that is stored
                if (indicator.LastFedCandleTime == null)
                    continue;
                if (indicator.SaveState() is string zigZag)
                    item.ZigZags.Add(new ZigZagState { TrendType = (int)key.trendType, UseHighLow = key.useHighLow, State = zigZag });
            }

            if (!item.IsEmpty)
                state.Intervals.Add(item);
        }
        return state.Intervals.Count == 0 ? null : state;
    }


    /// <summary>
    /// Put the state back on <paramref name="symbol"/>: after the warmup of a run that goes on, before its
    /// first minute. The zones go in the way ZoneDlz.LoadZonesForSymbol puts the zones of the database
    /// in place, and the symbol is marked as loaded for <paramref name="emulatorRunId"/>, so the first
    /// zone calculation does not wipe them to read the (empty) database. Returns the number of zones.
    /// </summary>
    /// <para>
    /// <paramref name="candleSource"/> hands the ZigZag indicators the candles they are worked out from
    /// (the state only holds their times): per interval the candles between two open times, both
    /// included, ascending. Without it only the candles in memory are used, and an indicator that needs
    /// an older one stays as the warmup built it.
    /// </para>
    public int Restore(CryptoSymbol symbol, int? emulatorRunId, Func<CryptoInterval, CandleTime, CandleTime, IReadOnlyList<CryptoCandle>?>? candleSource = null)
    {
        RestoredZigZagCount = 0;
        RefusedZigZagCount = 0;
        RefusedZigZagReasons.Clear();
        CryptoSymbolData symbolData = symbol.Data;
        symbolData.ResetFvgData();
        symbolData.ResetDlzData();
        symbolData.ResetSmcData();
        // What the load at the start of a run clears as well: the windows are claimed again by the
        // calculations of this run
        symbolData.ZoneCandleWindows.Clear();

        int count = 0;
        foreach (IntervalState item in Intervals)
        {
            if (!GlobalData.IntervalListPeriodName.TryGetValue(item.Interval, out CryptoInterval? interval))
                continue;
            CryptoSymbolInterval symbolInterval = symbolData.Get(interval.IntervalPeriod);

            foreach (ZoneState zoneState in item.Zones)
            {
                CryptoZone zone = FromState(zoneState, symbol, interval);
                if (zone.Kind == CryptoZoneKind.FairValueGap)
                    symbolInterval.Fvg.Zones.Add(zone);
                else if (zone.Kind == CryptoZoneKind.OrderBlock)
                    symbolInterval.Smc.Zones.Add(zone);
                else
                    symbolInterval.Dlz.Zones.Add(zone);
                count++;
            }

            // The swing values and the trigger range as they were, not seeded from the zone boundaries
            // as a restart of the live scanner does: they decide when the next DLZ recalculation is due
            symbolInterval.Dlz.TriggerRangeLow = item.DlzTriggerRangeLow;
            symbolInterval.Dlz.TriggerRangeHigh = item.DlzTriggerRangeHigh;
            symbolInterval.Dlz.LastSwingLow = item.DlzLastSwingLow;
            symbolInterval.Dlz.LastSwingHigh = item.DlzLastSwingHigh;
            symbolInterval.Dlz.TimeLastSwingPoint = Time(item.DlzTimeLastSwingPoint);
            symbolInterval.Dlz.CommittedPivotMarker = Time(item.DlzCommittedPivotMarker);
            // Not the DLZ cursor: see the remarks on the class
            //symbolInterval.Dlz.ProcessedCandleMarker = null;
            // Except for a coin that was not being analysed, which catches up from there (ZoneCatchUp)
            symbolInterval.Dlz.ProcessedCandleMarker = LastCandleSkipped ? Time(item.DlzProcessedCandleMarker) : null;

            symbolInterval.Fvg.ProcessedCandleMarker = Time(item.FvgProcessedCandleMarker);
            symbolInterval.Smc.ProcessedCandleMarker = Time(item.SmcProcessedCandleMarker);
            symbolInterval.Smc.CachedAverageWindow = item.SmcCachedAverageWindow;
            symbolInterval.Smc.CachedBaseMaxCandles = item.SmcCachedBaseMaxCandles;
            symbolInterval.Smc.DetectPending = item.SmcDetectPending;

            foreach ((string slot, CryptoTrendData trend) in TrendSlots(symbolInterval))
            {
                // The trend as it was, before the fired events below (FromState does not clear those)
                if (item.Trends.TryGetValue(slot, out TrendState? trendState))
                    FromState(trendState, trend);
                if (!item.FiredStructureEvents.TryGetValue(slot, out Dictionary<string, uint>? fired))
                    continue;
                foreach ((string strategy, uint minutes) in fired)
                    trend.LastFiredStructureEventTimes[strategy] = new CandleTime(minutes);
            }

            // The ZigZag indicators in place of the ones the warmup built. A state taken before they
            // were stored has none, and then the warmup ones stay.
            if (item.ZigZags.Count > 0)
            {
                symbolInterval.ZigZagIndicators.Clear();
                foreach (ZigZagState zigZag in item.ZigZags)
                {
                    //if (ZigZagIndicator.LoadState(zigZag.State, interval.Duration, (from, to) => candleSource != null
                    //    ? candleSource(interval, from, to) : CandlesInMemory(symbolInterval, from, to)) is ZigZagIndicator indicator)
                    string reason = "";
                    if (ZigZagIndicator.LoadState(zigZag.State, interval.Duration, (from, to) => candleSource != null
                        ? candleSource(interval, from, to) : CandlesInMemory(symbolInterval, from, to), why => reason = why) is ZigZagIndicator indicator)
                    {
                        symbolInterval.ZigZagIndicators[((TrendType)zigZag.TrendType, zigZag.UseHighLow)] = indicator;
                        RestoredZigZagCount++;
                    }
                    else
                    {
                        RefusedZigZagCount++;
                        RefusedZigZagReasons.Add($"{Symbol} {interval.Name}: {reason}");
                    }
                }
            }
        }

        // The committed DLZ store, rebuilt from the zones up to its marker (what a restart does)
        ZoneDlz.RebuildCommittedStoreFromLoadedZones(symbol);

        symbolData.ZonesLoaded = true;
        symbolData.ZonesLoadedRunId = emulatorRunId;
        symbolData.LastCandleSkipped = LastCandleSkipped;
        return count;
    }


    private static IEnumerable<(string Slot, CryptoTrendData Trend)> TrendSlots(CryptoSymbolInterval symbolInterval)
    {
        yield return ("Primary", symbolInterval.TrendPrimary);
        yield return ("Secondary", symbolInterval.TrendSecondary);
        yield return ("BosPrimary", symbolInterval.TrendBosPrimary);
        yield return ("BosSecondary", symbolInterval.TrendBosSecondary);
    }


    /// <summary>The number of ZigZag indicators the last <see cref="Restore"/> put back.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int RestoredZigZagCount { get; private set; }

    /// <summary>The number of ZigZag indicators the last <see cref="Restore"/> could not put back (candles missing or different).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int RefusedZigZagCount { get; private set; }

    /// <summary>Per indicator the last <see cref="Restore"/> could not put back: symbol, interval and why.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> RefusedZigZagReasons { get; } = [];


    /// <summary>The candles of the candle list in memory from <paramref name="from"/> up to and including <paramref name="to"/>.</summary>
    public static List<CryptoCandle> CandlesInMemory(CryptoSymbolInterval symbolInterval, CandleTime from, CandleTime to)
    {
        List<CryptoCandle> candles = [];
        foreach (CryptoCandle candle in symbolInterval.CandleList.Values)
        {
            if (candle.OpenTime > to)
                break;
            if (candle.OpenTime >= from)
                candles.Add(candle);
        }
        return candles;
    }


    private static CandleTime? Time(uint? minutes) => minutes.HasValue ? new CandleTime(minutes.Value) : null;


    private static TrendState ToState(CryptoTrendData trend) => new()
    {
        Time = trend.Time?.Minutes,
        Percentage = trend.Percentage,
        Trend = (int)trend.Trend,
        PrevTime = trend.PrevTime?.Minutes,
        LastTrend = (int)trend.LastTrend,
        PrevTrend = (int)trend.PrevTrend,
        LastPivotType = trend.LastPivotType,
        LastPivotValue = trend.LastPivotValue,
        LastPivotTime = trend.LastPivotTime?.Minutes,
        PrevPivotType = trend.PrevPivotType,
        PrevPivotValue = trend.PrevPivotValue,
        PrevPivotTime = trend.PrevPivotTime?.Minutes,
        StructureEvents = trend.StructureEvents.Select(e => new StructureEventState
        {
            Time = e.Time.Minutes,
            Type = (int)e.Type,
            Price = e.Price,
            TrendAfter = (int)e.TrendAfter,
            Level = e.Level,
        }).ToList(),
        TurnUp = ToState(trend.TurnUp),
        TurnDown = ToState(trend.TurnDown),
    };


    private static StructureTurnState? ToState(StructureTurn? turn)
        => turn == null ? null : new() { Level = turn.Level, Origin = turn.Origin, OriginTime = turn.OriginTime.Minutes };

    private static StructureTurn? FromState(StructureTurnState? turn)
        => turn == null ? null : new(turn.Level, turn.Origin, new CandleTime(turn.OriginTime));


    private static void FromState(TrendState state, CryptoTrendData trend)
    {
        trend.Time = Time(state.Time);
        trend.Percentage = state.Percentage;
        trend.Trend = (CryptoTrendIndicator)state.Trend;
        trend.PrevTime = Time(state.PrevTime);
        trend.LastTrend = (CryptoTrendIndicator)state.LastTrend;
        trend.PrevTrend = (CryptoTrendIndicator)state.PrevTrend;
        trend.LastPivotType = state.LastPivotType;
        trend.LastPivotValue = state.LastPivotValue;
        trend.LastPivotTime = Time(state.LastPivotTime);
        trend.PrevPivotType = state.PrevPivotType;
        trend.PrevPivotValue = state.PrevPivotValue;
        trend.PrevPivotTime = Time(state.PrevPivotTime);
        trend.StructureEvents.Clear();
        foreach (StructureEventState e in state.StructureEvents)
            trend.StructureEvents.Add(new StructureEvent(new CandleTime(e.Time), (CryptoStructureEvent)e.Type, e.Price, (CryptoTrendIndicator)e.TrendAfter, e.Level));
        trend.TurnUp = FromState(state.TurnUp);
        trend.TurnDown = FromState(state.TurnDown);
    }


    private static ZoneState ToState(CryptoZone zone) => new()
    {
        Id = zone.Id,
        Kind = (int)zone.Kind,
        Side = (int)zone.Side,
        Strength = (int)zone.Strength,
        EmulatorRunId = zone.EmulatorRunId,
        OpenTime = zone.OpenTime.Minutes,
        Top = zone.Top,
        Bottom = zone.Bottom,
        CloseTime = zone.CloseTime?.Minutes,
        AlarmDate = zone.AlarmDate?.Minutes,
        Description = zone.Description,
        IsValid = zone.IsValid,
        TouchCount = zone.TouchCount,
        ReachedMidpoint = zone.ReachedMidpoint,
        LastInsideCandle = zone.LastInsideCandle?.Minutes,
        VisitCounted = zone.VisitCounted,
        TouchCountingFrom = zone.TouchCountingFrom?.Minutes,
    };


    private static CryptoZone FromState(ZoneState state, CryptoSymbol symbol, CryptoInterval interval) => new()
    {
        Id = state.Id,
        ExchangeId = symbol.Exchange.Id,
        Exchange = symbol.Exchange,
        SymbolId = symbol.Id,
        Symbol = symbol,
        IntervalId = interval.Id,
        Interval = interval,
        Kind = (CryptoZoneKind)state.Kind,
        Side = (CryptoTradeSide)state.Side,
        Strength = (CryptoZoneStrength)state.Strength,
        EmulatorRunId = state.EmulatorRunId,
        OpenTime = new CandleTime(state.OpenTime),
        Top = state.Top,
        Bottom = state.Bottom,
        CloseTime = Time(state.CloseTime),
        AlarmDate = Time(state.AlarmDate),
        Description = state.Description,
        IsValid = state.IsValid,
        TouchCount = state.TouchCount,
        ReachedMidpoint = state.ReachedMidpoint,
        LastInsideCandle = Time(state.LastInsideCandle),
        VisitCounted = state.VisitCounted,
        TouchCountingFrom = Time(state.TouchCountingFrom),
    };
}
