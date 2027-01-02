using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.Analyzers.Choch.Signal;

/// <summary>
/// Short signal on a Change of Character: the ZigZag-derived structure has reversed from
/// Bullish to Bearish (a Lower Low was made in a previous uptrend).
/// </summary>
public abstract class SignalChochShortBase : SignalCreateBase
{
    /// <summary>Selects which trend slot (Primary vs Secondary) this signal reads from.</summary>
    protected abstract TrendType TrendType { get; }

    /// <summary>
    /// When true, IsSignal waits for an opposite ZigZag pivot AFTER the CHoCH event and
    /// for the current candle to break back through that pivot in the CHoCH direction.
    /// Effect: the signal fires LATER than the direct variant.
    /// </summary>
    protected virtual bool RequirePullback => false;

    /// <summary>
    /// When true the pullback is one to the broken level, read from the candles (<see cref="ChochPullback"/>),
    /// instead of an opposite ZigZag pivot. choch.primary.pullback, since 30-12-2026.
    /// </summary>
    protected virtual bool PullbackToLevel => false;

    private SettingsZigZag TrendSettings => TrendType == TrendType.Primary
        ? GlobalData.Settings.Trend.Primary
        : GlobalData.Settings.Trend.Secondary;

    private CryptoTrendData GetBosTrend() => TrendType == TrendType.Primary
        ? SymbolInterval.TrendBosPrimary
        : SymbolInterval.TrendBosSecondary;

    private decimal? _overrideSignalPrice;
    public override decimal? OverrideSignalPrice => _overrideSignalPrice;


    private static readonly HashSet<(string, string, string)> _loggedNoChoch = [];

    // Under a lock: four candle workers reach this static set at once (open point 114).
    private static bool MarkLogged((string, string, string) key)
    {
        lock (_loggedNoChoch)
            return _loggedNoChoch.Add(key);
    }

    public static void ResetDiagnosticLog()
    {
        lock (_loggedNoChoch)
            _loggedNoChoch.Clear();
    }

    public override bool IsSignal()
    {
        if (Interval.IntervalPeriod < CryptoIntervalPeriod.interval5m)
        {
            // See SignalChochLongBase (open point 110).
            ExtraText = "interval below 5m";
            return false;
        }

        _ = SymbolTrend.CalculateSymbolTrendAsync(Symbol, TrendSettings).Result;

        CryptoTrendData trendData = GetBosTrend();
        bool debugLog = GlobalData.Settings.General.DebugSignalCreate;

        // Before the checks on the CHoCH event: that event only comes when the swing beyond the level is
        // confirmed, and the pullback can be there earlier. No warm start guard either: an entry is only
        // given on its own candle.
        if (PullbackToLevel)
        {
            _overrideSignalPrice = null;
            if (!ChochPullback.IsEntry(SymbolInterval.CandleList, CandleLast.Candle, Interval.Duration, trendData.TurnDown,
                isLong: false, ChochPlugin.Settings.MinimumBreakPercentage, ChochPlugin.Settings.PullbackMaxCandles, out string reason))
            {
                ExtraText = reason;
                return false;
            }

            // One entry per move, see ChochPullback
            CandleTime origin = trendData.TurnDown!.OriginTime;
            if (trendData.LastFiredStructureEventTimes.TryGetValue(SignalStrategy, out CandleTime firedOrigin) && firedOrigin == origin)
            {
                ExtraText = "already fired on this move";
                return false;
            }
            trendData.LastFiredStructureEventTimes[SignalStrategy] = origin;
            ExtraText = $"CHoCH, pullback to {trendData.TurnDown!.Level:N8}";
            return true;
        }

        bool requireBos = RequirePullback && ChochPlugin.Settings.RequireBosConfirmation;
        var lastChoCh = trendData.LastChoCh();
        if (lastChoCh == null)
        {
            ExtraText = "no CHoCH";
            if (debugLog && MarkLogged((Symbol.Name, Interval.Name, SignalStrategy)))
                ScannerLog.Logger.Info($"CHoCH diag {Symbol.Name} {Interval.Name} {SignalStrategy} short: {ExtraText} (events={trendData.StructureEvents.Count}, trend={trendData.Trend})");
            return false;
        }

        if (trendData.Trend != CryptoTrendIndicator.Bearish)
        {
            ExtraText = $"CHoCH but trend={trendData.Trend}";
            if (debugLog)
                ScannerLog.Logger.Info($"CHoCH diag {Symbol.Name} {Interval.Name} {SignalStrategy} short: {ExtraText} (eventTime={lastChoCh.Time.ToDateTime()})");
            return false;
        }

        if (!trendData.LastFiredStructureEventTimes.ContainsKey(SignalStrategy))
        {
            if (!GlobalData.IsEmulatorMode)
            {
                trendData.LastFiredStructureEventTimes[SignalStrategy] = lastChoCh.Time;
                ExtraText = "warm start: existing CHoCH adopted silently";
                if (debugLog)
                    ScannerLog.Logger.Info($"CHoCH diag {Symbol.Name} {Interval.Name} {SignalStrategy} short: {ExtraText} (eventTime={lastChoCh.Time.ToDateTime()}, trend={trendData.Trend})");
                return false;
            }
        }

        // Not just "another time than the one fired": see LastChoChAlreadyFired
        trendData.LastFiredStructureEventTimes.TryGetValue(SignalStrategy, out var firedAt);
        if (trendData.LastChoChAlreadyFired(SignalStrategy))
        {
            ExtraText = "CHoCH already fired";
            return false;
        }

        // Only a change of character that just happened; for the pullback variants it is the pullback
        // that has to be recent, the change of character itself is earlier by definition.
        CandleTime oldestAllowed = CandleLast.Candle.OpenTime - ChochPlugin.MaxPivotAgeCandles * Interval.Duration;
        if (!RequirePullback && lastChoCh.Time < oldestAllowed)
        {
            ExtraText = $"CHoCH more than {ChochPlugin.MaxPivotAgeCandles} candles ago";
            return false;
        }

        // Not marked as fired: the swing can still extend on a later candle and then be far enough
        if (lastChoCh.BreakPercentage < ChochPlugin.Settings.MinimumBreakPercentage)
        {
            ExtraText = $"CHoCH only {lastChoCh.BreakPercentage:N2}% beyond the level {lastChoCh.Level:N8}";
            return false;
        }

        if (debugLog)
            ScannerLog.Logger.Info($"CHoCH diag {Symbol.Name} {Interval.Name} {SignalStrategy} short: NEW event! firedAt={firedAt.ToDateTime()} new={lastChoCh.Time.ToDateTime()} trend={trendData.Trend}");

        if (RequirePullback)
        {
            if (trendData.LastPivotType != 'H' ||
                trendData.LastPivotTime == null ||
                trendData.LastPivotTime <= lastChoCh.Time)
            {
                ExtraText = "waiting for pullback pivot (ZigZag High after CHoCH)";
                return false;
            }

            if (trendData.LastPivotTime < oldestAllowed)
            {
                ExtraText = $"pullback pivot more than {ChochPlugin.MaxPivotAgeCandles} candles ago";
                return false;
            }

            if (requireBos && !trendData.HasBosAfterLastChoCh())
            {
                ExtraText = "waiting for BOS confirmation after CHoCH";
                return false;
            }

            // Only the first pullback after the turn (after the confirming BOS when that is required). The
            // pivot before the pullback is then the swing of that event itself; any pivot in between means
            // the new trend is already further on, and a later pullback is no change of character any more.
            StructureEvent? turn = requireBos ? trendData.FirstBosAfterLastChoCh() : lastChoCh;
            if (turn == null || trendData.PrevPivotTime > turn.Time)
            {
                ExtraText = "not the first pullback after the CHoCH";
                return false;
            }

            if (CandleLast.Candle.Close >= trendData.LastPivotValue)
            {
                ExtraText = $"price {CandleLast.Candle.Close:N8} not below pullback high {trendData.LastPivotValue:N8}";
                return false;
            }

            if (CandleLast.Candle.Close >= CandleLast.Candle.Open)
            {
                ExtraText = "no bearish candle";
                return false;
            }

            trendData.LastFiredStructureEventTimes[SignalStrategy] = lastChoCh.Time;
            _overrideSignalPrice = null;
            ExtraText = $"CHoCH pullback → Bearish ({TrendType})";
            return true;
        }

        trendData.LastFiredStructureEventTimes[SignalStrategy] = lastChoCh.Time;
        _overrideSignalPrice = lastChoCh.Price;
        ExtraText = $"CHoCH → Bearish ({TrendType})";
        return true;
    }


    public override bool GiveUpStrategy(CryptoSignal signal)
    {
        // The entry can come before the trend itself has turned, so the trend says nothing here
        if (PullbackToLevel)
        {
            StructureTurn? turn = GetBosTrend().TurnDown;
            if (turn == null || CandleLast.Candle.Close <= turn.Origin)
                return false;
            ExtraText = $"closed above the swing {turn.Origin:N8} the move started from";
            return true;
        }

        // Setup invalidated when the BOS trend has flipped back to Bullish.
        if (GetBosTrend().Trend == CryptoTrendIndicator.Bullish)
        {
            ExtraText = $"BOS trend ({TrendType}) reverted to bullish";
            return true;
        }

        return false;
    }
}
