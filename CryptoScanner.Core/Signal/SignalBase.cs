using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal.Helpers;
using CryptoScanner.Core.Trader;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.Core.Signal;


// Het draait allemaal om de status van het algoritme
// (het algoritme zet die status zelf alsmede delay enz.):
// -None, candle aanbieden voor signaal detectie
// -WarmingUp (voor de indicators)
// -Delaying: Een (optionele) delay
// -TryStepIn: Na een OK van het algoritme om in te stappen

public class MyData
{
    public required CryptoCandle Candle { get; set; }
    public required CryptoData CandleData { get; set; }
}

public class SignalCreateBase
{
    // RegisterAlgorithms.GetAlgorithm
    public required CryptoSymbol Symbol { get; set; }
    public required CryptoInterval Interval { get; set; }
    public required CryptoSymbolInterval SymbolInterval { get; set; }

    // The requested strategy and side
    public required CryptoTradeSide SignalSide { get; set; }
    // The strategy NAME (e.g. "atrrb") — what the settings, the registry and the database all
    // address a strategy by. Used to be the CryptoSignalStrategy enum.
    public required string SignalStrategy { get; set; }

    // The requested candle and its indicator data (grouped)
    public required MyData CandleLast { get; set; }

    // Indicator data for other intervals now lives on the symbol's CryptoSymbolInterval.Data
    // (filled by IndicatorEngine.PrepareIndicators); read it via Symbol.GetSymbolInterval(...).TryGetCandle.

    public string ExtraText = "";

    /// <summary>
    /// Zijn de indicatoren aanwezig
    /// </summary>
    public virtual bool IndicatorsOkay(MyData data)
    {
        return data.Candle.OpenTime != 0 && data.CandleData != null;
    }

    /// <summary>
    /// Is het een signaal?
    /// </summary>
    public virtual bool IsSignal() => false;

    /// <summary>
    /// Cheap entry-condition pre-filters (indicator lookups, no candlePrev needed)
    /// applied BEFORE IsSignal. Only active when the strategy has its own entry
    /// conditions configured; skipped when using the global fallback.
    /// </summary>
    public virtual bool EntryConditionsBeforeSignal()
    {
        if (!HasStrategyEntryConditions(out var settings))
            return true;
        return CheckCheapEntryConditions(settings);
    }

    /// <summary>
    /// Expensive entry-condition post-filters (candlePrev-dependent checks and trend
    /// calculations) applied AFTER IsSignal. Only active when the strategy has its
    /// own entry conditions configured; skipped when using the global fallback.
    /// </summary>
    public virtual bool EntryConditionsAfterSignal()
    {
        if (!HasStrategyEntryConditions(out var settings))
            return true;
        return CheckExpensiveEntryConditions(settings);
    }


    /// <summary>
    /// Optional override for the price stored on the signal. Return null to use
    /// the default (last candle close). Use this when the signal references an
    /// earlier candle than CandleLast — for example BOS/CHoCH breaks, which
    /// happen at a swing pivot, not at the candle the check is running on.
    /// </summary>
    public virtual decimal? OverrideSignalPrice => null;

    /// <summary>
    /// Optional per-signal stop-loss distance, as a positive percentage from the entry. When non-null
    /// the trader uses this instead of the default percentage-based SL from Settings.Trading. Strategies
    /// that size their SL off volatility (e.g. factor * ATR%) populate this. A percentage is
    /// reference-independent, so it works for market orders and maps straight onto Altrady.
    /// </summary>
    public virtual decimal? OverrideSlPercentage => null;

    /// <summary>
    /// Optional per-signal take-profit distance, as a positive percentage from the entry. When non-null
    /// the trader uses a single TP at this distance (closing the whole position) instead of the global
    /// TP grid from Settings.Trading. Strategies that size their TP off the SL (e.g. RiskRewardRatio *
    /// SL%) populate this. A percentage is reference-independent, matching OverrideSlPercentage.
    /// </summary>
    public virtual decimal? OverrideProfitPercentage => null;

    /// <summary>
    /// Optional per-signal DCA ladder, near to far, each level a positive percentage from the entry
    /// with its factor (100 = the entry amount again). When non-null the trader places these levels
    /// instead of Settings.Trading.DcaList. Strategies that put their DCAs on their own price levels
    /// (lines, bands) populate this; the percentages are measured from the entry like the SL.
    /// </summary>
    public virtual List<CryptoDcaEntry>? OverrideDcaList => null;

    /// <summary>
    /// True when this signal's position gets no DCA at all - neither a ladder of its own nor the
    /// global Settings.Trading.DcaList. Stored as DcaLadder.None. Wins over OverrideDcaList.
    /// </summary>
    public virtual bool WithoutDca => false;

    /// <summary>
    /// Optional interval of the zone the signal is about, for a strategy that runs on 1m but trades a
    /// zone of a higher interval and keeps the signal on 1m (fvgladder). Display only: the chart and
    /// TradingView open on it (CryptoSignal.ChartInterval), the trader keeps using the signal interval.
    /// The other zone strategies (fvg, dlz, smc) report the zone interval as the signal interval itself.
    /// By default it is the interval of the zone the candle touched (<see cref="TouchedZoneInterval"/>),
    /// so a strategy that only requires a zone (candle pattern, failed breakout, supertrend breakout)
    /// also opens the chart on the zone that was hit.
    /// </summary>
    public virtual CryptoInterval? ZoneInterval => TouchedZoneInterval;

    /// <summary>
    /// The interval of the zone the evaluated candle touched, set by the zone check that passed
    /// (ZoneRequirementHelper.InsideARequiredZone or a strategy's own zone test). Null when no zone
    /// was involved. An algorithm instance lives for one evaluation, so it never needs a reset.
    /// </summary>
    public CryptoInterval? TouchedZoneInterval { get; set; }

    public virtual int MacdRecoveryBarCount => 1;

    /// <summary>
    /// Whether this strategy also decides when to LEAVE. PositionMonitor.CheckStrategyExit asks
    /// <see cref="IsExitSignal"/> on every close of the position's own interval, but only for
    /// strategies that say yes here - so a strategy without an exit rule costs the monitor nothing.
    /// </summary>
    public virtual bool HasExitSignal => false;

    /// <summary>
    /// The strategy's own exit rule, evaluated on the last closed candle of the position's interval:
    /// SignalSide is the side of the POSITION and CandleLast that candle. Returning true puts the
    /// position on its way out at whatever the market offers - the same exit a position past
    /// Trading.MaxPositionDurationDays gets. Stop loss and take profit keep working next to it; this
    /// is an extra way out, not a replacement.
    /// <para>
    /// Best written as a STATE ("the lines are against us") rather than an EVENT ("they crossed on
    /// this candle"): the flag it sets lives in memory only, and a state is found again after a
    /// restart where an event is gone.
    /// </para>
    /// </summary>
    public virtual bool IsExitSignal() => false;

    /// <summary>
    /// Only for a strategy with a standing entry (StrategyRegistration.StandingEntry): whether the
    /// entry order of this WAITING position has to come off the book, because the conditions it was
    /// placed under no longer hold. Asked on every close of the position's own interval, with
    /// CandleLast that candle. A yes cancels the order and closes the position as a timeout - nothing
    /// was bought. Explain the reason in ExtraText, it goes into the log.
    /// </summary>
    public virtual bool WithdrawEntry(CryptoPosition position) => false;

    /// <summary>
    /// Asked by the trader right after <see cref="AllowStepIn"/> let a signal through, with CandleLast
    /// the candle that did so. A strategy that wants its entry worked out on that candle instead of on
    /// the signal candle (stobb.band after waiting for the stochastic to recover) works its levels out
    /// again and writes them onto the signal with <see cref="CopyLevelsTo"/>. True when it did; explain
    /// the new levels in ExtraText, it goes into the log. The default keeps the signal as it is.
    /// </summary>
    //public virtual bool RecalculateEntry(CryptoSignal signal) => false;
    // By default (08-12-2026): the take profit of the trading settings in band terms again on the candle
    // that let the signal in, see RecalculateTradingTakeProfit.
    public virtual bool RecalculateEntry(CryptoSignal signal) => RecalculateTradingTakeProfit(signal);

    /// <summary>
    /// The take profit of Trading.TakeProfitUnit BandLevel worked out again when the step-in waited
    /// for a later candle than the signal candle (an entry condition such as the stochastic curve):
    /// on the band of that candle and from its close, the price the entry is placed on now. Worked out
    /// on the signal candle the percentage would land on the later entry price and no longer on the
    /// band level (MORPHO 2m, 08-12-2026: 1.10% from 1.3169 put the take profit on 1.3380, while the
    /// SMA20 was at 1.3285 when it stepped in at 1.3208). The stop-loss stays the one of the signal.
    /// False, and the signal untouched, for a strategy with a take profit of its own, another unit, or
    /// a step-in on the signal candle itself.
    /// </summary>
    protected bool RecalculateTradingTakeProfit(CryptoSignal signal)
    {
        SettingsTrading trading = GlobalData.Settings.Trading;
        if (trading.TakeProfitUnit != CryptoTakeProfitUnit.BandLevel || ProvidesOwnTakeProfit)
            return false;
        if (CandleLast?.CandleData == null || CandleLast.Candle.OpenTime.ToDateTime() <= signal.OpenDate)
            return false;

        decimal price = CandleLast.Candle.Close;
        decimal? takeProfit = BandLevels.TakeProfitPercentage(trading, signal.Side, price, CandleLast.CandleData,
            trading.TakeProfitBandPercentage);
        if (takeProfit == null)
            return false;

        signal.TpPercentage = takeProfit;
        // Altrady cannot move a take profit: with a moving one it gets the opposite band as a safety net
        // (the band itself, the maximum take profit does not apply to it)
        if (trading.TakeProfitMoving)
            //signal.TpSafetyNetPercentage = BandLevels.TakeProfitPercentage(trading, signal.Side, price, CandleLast.CandleData, 100m);
            signal.TpSafetyNetPercentage = BandLevels.TakeProfitPercentage(trading, signal.Side, price, CandleLast.CandleData, 100m, withMaximum: false);
        ExtraText = $" (take profit {takeProfit:N4}% from {price} on the band of {CandleLast.Candle.OpenTime.ToDateTime():HH:mm})";
        return true;
    }

    /// <summary>
    /// The strategy's own levels onto the signal: the entry price, stop-loss, take profit and DCA
    /// ladder (OverrideSignalPrice and the other overrides). Used when the signal is created
    /// (SignalCreate) and again by <see cref="RecalculateEntry"/>, so both write exactly the same.
    /// </summary>
    public void CopyLevelsTo(CryptoSignal signal)
    {
        // Algorithms that detect events on an earlier candle (e.g. BOS/CHoCH swing break)
        // can report the actual event price here so SignalPrice reflects the break, not
        // the close of the candle on which the check happened to run.
        if (OverrideSignalPrice is decimal overridePrice)
        {
            signal.SignalPrice = overridePrice;
            signal.EntryPriceOverridden = true;
        }

        // Strategies that anchor SL on structural levels (swing high/low, BB band, RRR target)
        // report their proposed price here. PositionTools.AddSignalProperties copies it onto
        // the resulting position, where PositionMonitor.CalculateSlPrices picks it up.
        signal.SlPercentage = OverrideSlPercentage;
        signal.TpPercentage = OverrideProfitPercentage;
        signal.TpSafetyNetPercentage = HasMovingTakeProfit ? OverrideSafetyNetProfitPercentage : null;
        signal.DcaLevels = WithoutDca ? DcaLadder.None : DcaLadder.Format(OverrideDcaList);
        // ZoneIntervalId stays with SignalCreate: display only, and the zone a later candle touched is not the signal's

        CopyTradingBandLevelsTo(signal);
    }


    /// <summary>
    /// The stop-loss and take profit of the trading settings when they are entered in band terms
    /// (Trading.StopLossUnit BandWidths, Trading.TakeProfitUnit BandLevel), worked out on the band of
    /// CandleLast and written onto the signal the way a strategy hands over levels of its own. A
    /// strategy that supplied its own stop-loss or take profit keeps it. The DCA ladder in band widths
    /// is not written here: it stays the global ladder, measured from the break-even price, and is
    /// converted per position (TradeTools.EffectiveDcaList).
    /// </summary>
    private void CopyTradingBandLevelsTo(CryptoSignal signal)
    {
        SettingsTrading trading = GlobalData.Settings.Trading;
        CryptoData? data = CandleLast?.CandleData;
        if (data == null)
            return;

        if (signal.SlPercentage == null && trading.StopLossUnit == CryptoLevelUnit.BandWidths && trading.StopLossPercentage > 0
            && data.BollingerBandsPercentage > 0 && !RegisterAlgorithms.HasNoStopLoss(signal.Strategy))
        {
            // The ladder the stop has to lie beyond: the strategy's own (from the entry), none, or the
            // global one converted on this band width (from the break-even price)
            List<CryptoDcaEntry>? ownLadder = DcaLadder.Parse(signal.DcaLevels);
            List<CryptoDcaEntry> dcaList = ownLadder ?? BandLevels.TradingDcaList(trading, data.BollingerBandsPercentage);
            decimal feeRate = Symbol.Exchange?.TakerFeeRate ?? 0m;
            signal.SlPercentage = BandLevels.StopLossPercentage(signal.Side, (decimal)data.BollingerBandsPercentage.Value,
                trading.StopLossPercentage, dcaList, ownLadder == null, feeRate);
        }

        if (signal.TpPercentage == null && trading.TakeProfitUnit == CryptoTakeProfitUnit.BandLevel && !ProvidesOwnTakeProfit)
        {
            signal.TpPercentage = BandLevels.TakeProfitPercentage(trading, signal.Side, signal.SignalPrice, data,
                trading.TakeProfitBandPercentage);
            // Altrady cannot move a take profit: with a moving one it gets the opposite band as a safety net
            // (the band itself, the maximum take profit does not apply to it)
            if (signal.TpPercentage != null && trading.TakeProfitMoving)
                //signal.TpSafetyNetPercentage = BandLevels.TakeProfitPercentage(trading, signal.Side, signal.SignalPrice, data, 100m);
                signal.TpSafetyNetPercentage = BandLevels.TakeProfitPercentage(trading, signal.Side, signal.SignalPrice, data, 100m, withMaximum: false);
        }
    }


    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> OwnTakeProfitTypes = new();

    /// <summary>
    /// True for a strategy that places a take profit of its own (it overrides
    /// <see cref="OverrideProfitPercentage"/>). The take profit of the trading settings in band terms,
    /// fixed or moving, is only for the other strategies. Decided on the type and not on the value of
    /// one signal, because the moving take profit is asked on a fresh algorithm that has seen no signal.
    /// </summary>
    protected bool ProvidesOwnTakeProfit => OwnTakeProfitTypes.GetOrAdd(GetType(),
        type => type.GetProperty(nameof(OverrideProfitPercentage))?.DeclaringType != typeof(SignalCreateBase));

    /// <summary>
    /// Whether this strategy moves the take profit of its open positions along with the market.
    /// PositionMonitor.CheckStrategyTakeProfit asks <see cref="MovingTakeProfitPercentage"/> on every
    /// close of the position's own interval, but only for strategies that say yes here.
    /// </summary>
    //public virtual bool HasMovingTakeProfit => false;
    // By default: the take profit of the trading settings in the band, when it moves
    // (Trading.TakeProfitUnit BandLevel with TakeProfitMoving) and the strategy has none of its own.
    public virtual bool HasMovingTakeProfit => GlobalData.Settings.Trading.TakeProfitUnit == CryptoTakeProfitUnit.BandLevel
        && GlobalData.Settings.Trading.TakeProfitMoving && !ProvidesOwnTakeProfit;

    /// <summary>
    /// The take profit as a percentage from <paramref name="breakEvenPrice"/> (the price the trader
    /// measures the take profit from), evaluated on the last closed candle of the position's
    /// interval: SignalSide is the side of the POSITION and CandleLast that candle. Null keeps the
    /// take profit where it is.
    /// </summary>
    //public virtual decimal? MovingTakeProfitPercentage(decimal breakEvenPrice) => null;
    // By default the take profit of the trading settings on the band of that candle, never closer
    // than Trading.TakeProfitMinimumPercentage to the break-even price (and never further than
    // Trading.TakeProfitMaximumPercentage when that is set).
    public virtual decimal? MovingTakeProfitPercentage(decimal breakEvenPrice)
    {
        if (!HasMovingTakeProfit || breakEvenPrice <= 0)
            return null;
        SettingsTrading trading = GlobalData.Settings.Trading;
        return BandLevels.TakeProfitPercentage(trading, SignalSide, breakEvenPrice, CandleLast?.CandleData,
            trading.TakeProfitBandPercentage);
    }

    /// <summary>
    /// With a moving take profit: the take profit Altrady gets at the open, as a percentage from the
    /// entry. Altrady cannot move it, so it is a safety net beyond the moving one and the scanner
    /// sends a close when its own take profit fills (ThreadCheckFinishedPosition.ClosedOnTakeProfit).
    /// Null sends the take profit of the signal.
    /// </summary>
    public virtual decimal? OverrideSafetyNetProfitPercentage => null;


    public virtual bool AdditionalChecks(MyData candle, out string response)
    {
        response = "";
        return true;
    }


    /// <summary>
    /// Whether a signal of this strategy expires after Trading.EntryRemoveTime candles. Every
    /// strategy but one says yes; the trend strategy waits for a pullback pivot without a time
    /// limit by design and counts its own expiry from that pivot.
    /// </summary>
    protected virtual bool SignalExpires => true;

    /// <summary>
    /// The strategy's own reasons to drop a waiting signal, asked AFTER the base rules in
    /// <see cref="GiveUp"/> said no. Override this and not GiveUp: of the seventeen overrides of
    /// GiveUp, eight did not call the base and thereby switched off the expiry, the adverse-move
    /// limit and the "position already open" test at once, without a word (open point 78). GiveUp
    /// itself is no longer virtual, so that cannot happen again.
    /// </summary>
    public virtual bool GiveUpStrategy(CryptoSignal signal) => false;

    /// <summary>
    /// Give up when the trader fails to pick up the signal within EntryRemoveTime bars
    /// after it fired (for example when no trading slot is free), when the price ran too far
    /// against it, or when a position is already open - and then whatever the strategy adds in
    /// <see cref="GiveUpStrategy"/>.
    /// </summary>
    public bool GiveUp(CryptoSignal signal)
    {
        // BUGFIX: the previous condition was
        //     signal.CloseDate.Minutes + N * Duration < CandleLast.OpenTime.Minutes
        // which combined two off-by-ones: (a) signal.CloseDate already includes one
        // Duration past signal.OpenDate, and (b) the strict "<" requires another full
        // candle past the threshold. Result: a 15m signal with EntryRemoveTime=5 was
        // only removed 7 candles after signal close.
        //
        // Correct: signal expires once N full candles have elapsed since the signal
        // candle's OPEN time, i.e. CandleLast (the just-closed signal-interval candle)
        // sits at or beyond the N-th candle after signal.OpenDate.
        CandleTime expiryTime = CandleTime.FromDateTime(signal.OpenDate) + GlobalData.Settings.Trading.EntryRemoveTime * signal.Interval.Duration;
        if (SignalExpires && CandleLast.Candle.OpenTime >= expiryTime)
        {
            ExtraText = $"Stop after {GlobalData.Settings.Trading.EntryRemoveTime} candles";

            // A wait that outlives the signal's lifetime means NO signal of this strategy can
            // ever be entered - the expiry above always wins from the watch window. Say so in
            // every reject instead of producing a silent zero-trade run.
            var entryConditions = ResolveEntryConditions();
            if (entryConditions.EntryWaitCandles > 0 && !WatchWindowHasPassed(signal, entryConditions))
                ExtraText += $" (EntryWaitCandles {entryConditions.EntryWaitCandles} never elapsed within the signal's lifetime, no entry is ever made)";
            return true;
        }

        // Track how far price has run against the signal, and drop it once the watch window is over
        // and it ran too far. This sits in GiveUp rather than in AllowStepIn because AllowStepIn
        // returning false means "not yet, keep waiting" - the signal stays in SignalList and is
        // re-examined on every candle for every symbol. A rejected signal has to leave that list.
        if (TrackAndRejectOnAdverseMove(signal))
            return true;

        // The short filter (SkipShortAboveSupport) drops the signal here for the same reason. It
        // started in CheckExpensiveEntryConditions, i.e. in AllowStepIn, where a "no" only postponed
        // the short: the trader kept the signal and opened it later, once the price had fallen through
        // the support and there was no support under it any more - at a worse price. Emulator runs
        // 1741/1742 (29-09-2026): 272 of 396 new shorts opened within two hours after a skipped one on
        // the same coin, and the 1 ATR run fell from +680 to +39.
        var entryConditions2 = ResolveEntryConditions();
        if (entryConditions2.SkipShortAboveSupport && SignalSide == CryptoTradeSide.Short
            && !CheckRoomAboveSupport(entryConditions2.SupportMinimumRoomAtr))
            return true;

        // Avoid duplicate signals — but allow a newer signal to replace a Waiting (unfilled) position
        // Since Trading.MaxPositionsPerCoin only once the coin is full and none of its positions waits
        // (with the default of 1 the old rule exactly). A position its strategy already asked out of
        // does not count: it closes on the next minute (PositionTools.OccupyingPositionsOf).
        var positions = PositionTools.OccupyingPositionsOf(GlobalData.ActiveExchange!, Symbol);
        var position = positions.Count > 0 ? positions[0] : null;
        if (position != null && positions.Count >= PositionTools.MaxPositionsPerCoin
            && !positions.Exists(p => p.Status < CryptoPositionStatus.Trading))
        {
            ExtraText = $"Position open {position.Id} on interval {position.Interval.Name}";
            return true;
        }

        return GiveUpStrategy(signal);
    }


    /// <summary>
    /// Updates signal.WorstAdversePercentage from the candle being evaluated, and reports whether
    /// the signal has to be abandoned: the watch window has passed and price ran further against it
    /// than EntryMaxAdversePercentage allows.
    /// <para>
    /// The tracking runs on every candle, including the one on which the window expires - the move
    /// that pushes a signal past the limit is often that same candle.
    /// </para>
    /// </summary>
    protected bool TrackAndRejectOnAdverseMove(CryptoSignal signal)
    {
        var settings = ResolveEntryConditions();
        if (settings.EntryWaitCandles <= 0)
            return false;

        // Without a limit the wait only delays the entry - there is nothing the tracking
        // could ever act on, so skip the per-candle bookkeeping altogether.
        if (settings.EntryMaxAdversePercentage <= 0)
            return false;

        // The first evaluation happens on the tick that closed the signal candle itself, and
        // SignalPrice is that candle's CLOSE. Its low/high describe what happened BEFORE the
        // signal fired, so counting them would reject a signal for its own pre-signal wick.
        // Only candles after the signal candle describe movement against the signal.
        decimal reference = signal.SignalPrice;
        if (reference > 0 && CandleLast.Candle.OpenTime.ToDateTime() > signal.OpenDate)
        {
            decimal adverse = signal.Side == CryptoTradeSide.Long
                ? 100m * (reference - CandleLast.Candle.Low) / reference
                : 100m * (CandleLast.Candle.High - reference) / reference;
            if (adverse > signal.WorstAdversePercentage)
                signal.WorstAdversePercentage = adverse;
        }
        if (!WatchWindowHasPassed(signal, settings))
            return false;
        if (signal.WorstAdversePercentage <= settings.EntryMaxAdversePercentage)
            return false;

        ExtraText = $"price ran {signal.WorstAdversePercentage:N2}% against the signal, "
            + $"more than the {settings.EntryMaxAdversePercentage}% allowed";
        return true;
    }


    /// <summary>
    /// Whether the EntryWaitCandles watch window has elapsed, measured from the signal candle's
    /// open time to the open of the candle being evaluated.
    /// <para>
    /// The window is expressed in candles of the SIGNAL'S OWN interval, not in wall-clock time. A
    /// signal is only re-examined when a candle of that interval closes, so a wall-clock window is
    /// rounded up to the next candle anyway - which made one setting mean four different delays
    /// across a run with 5m, 15m, 30m and 1h signals. Multiplying by the interval duration here
    /// makes the delay the same number of candles on every interval.
    /// </para>
    /// </summary>
    protected bool WatchWindowHasPassed(CryptoSignal signal, SettingsEntryConditions settings)
    {
        if (settings.EntryWaitCandles <= 0)
            return true;
        // signal.Interval, not the algorithm's Interval: the signal carries the interval it was
        // created on, and that is the one whose candles drive its re-examination.
        double minutes = (double)settings.EntryWaitCandles * signal.Interval.Duration;
        DateTime enterFrom = signal.OpenDate.AddMinutes(minutes);
        return CandleLast.Candle.OpenTime.ToDateTime() >= enterFrom;
    }


    /// <summary>
    /// Resolves the effective entry conditions for this signal's strategy.
    /// When the strategy has its own EntryConditions they take precedence;
    /// otherwise the global SettingsTrading values are used.
    /// </summary>
    protected SettingsEntryConditions ResolveEntryConditions()
    {
        if (GlobalData.StrategiesSettings.TryGetValue(SignalStrategy, out var entry)
            && entry.strategySettings.EntryConditions != null)
            return entry.strategySettings.EntryConditions;

        return GlobalData.Settings.Trading.EntryConditions;
    }

    /// <summary>
    /// Returns true when the strategy has its own entry conditions (not the global fallback).
    /// </summary>
    protected bool HasStrategyEntryConditions(out SettingsEntryConditions settings)
    {
        if (GlobalData.StrategiesSettings.TryGetValue(SignalStrategy, out var entry)
            && entry.strategySettings.EntryConditions != null)
        {
            settings = entry.strategySettings.EntryConditions;
            return true;
        }
        settings = null!;
        return false;
    }


    /// <summary>
    /// Cheap entry-condition checks: indicator lookups that need no candlePrev.
    /// MA200, RSI/Stoch zone recovery, Stoch extreme strength.
    /// </summary>
    protected bool CheckCheapEntryConditions(SettingsEntryConditions settings)
    {
        if (!CheckMa200Filter(settings.CheckPriceAboveMa200, settings.Ma200MinDistancePercentage, settings.Ma200ConfirmationCandles))
            return false;

        if (settings.WaitForRsiRecovery)
        {
            var rsi = CandleLast!.CandleData?.Rsi;
            if (rsi == null)
                return false;

            switch (SignalSide)
            {
                case CryptoTradeSide.Long:
                    if (rsi < GlobalData.Settings.General.SettingsRsi.Oversold)
                    {
                        ExtraText = "waiting for rsi to exit os zone";
                        return false;
                    }
                    break;
                case CryptoTradeSide.Short:
                    if (rsi > GlobalData.Settings.General.SettingsRsi.Overbought)
                    {
                        ExtraText = "waiting for rsi to exit ob zone";
                        return false;
                    }
                    break;
            }
        }

        if (settings.WaitForStochRecovery)
        {
            var k = CandleLast!.CandleData?.StochOscillator;
            if (k == null)
                return false;

            switch (SignalSide)
            {
                case CryptoTradeSide.Long:
                    if (k < GlobalData.Settings.General.SettingsStoch.Oversold)
                    {
                        ExtraText = "waiting for stoch %K to exit os zone";
                        return false;
                    }
                    break;
                case CryptoTradeSide.Short:
                    if (k > GlobalData.Settings.General.SettingsStoch.Overbought)
                    {
                        ExtraText = "waiting for stoch %K to exit ob zone";
                        return false;
                    }
                    break;
            }
        }

        if (settings.StochMinExtremeBars > 0 ||
            settings.StochMinExtremeArea > 0m ||
            settings.StochMinExtremeZScore > 0m)
        {
            int lookback = settings.StochExtremeLookback > 0 ? settings.StochExtremeLookback : 20;

            // (1) Persistence — count consecutive bars in OS/OB in the most-recent run.
            if (settings.StochMinExtremeBars > 0)
            {
                int bars = this.CountStochExtremeBarsBack(SymbolInterval, CandleLast, lookback, SignalSide);
                if (bars < settings.StochMinExtremeBars)
                {
                    ExtraText = $"Stoch {(SignalSide == CryptoTradeSide.Long ? "OS" : "OB")} run {bars} < min {settings.StochMinExtremeBars}";
                    return false;
                }
            }

            // (2) AUC — cumulative depth over the lookback window.
            if (settings.StochMinExtremeArea > 0m)
            {
                double os = GlobalData.Settings.General.SettingsStoch.Oversold;
                double ob = GlobalData.Settings.General.SettingsStoch.Overbought;
                double area = SignalSide == CryptoTradeSide.Long
                    ? this.StochOversoldSurface(SymbolInterval, CandleLast, lookback, os)
                    : this.StochOverboughtSurface(SymbolInterval, CandleLast, lookback, ob);
                if ((decimal)area < settings.StochMinExtremeArea)
                {
                    ExtraText = $"Stoch area {area:N1} < min {settings.StochMinExtremeArea:N1}";
                    return false;
                }
            }

            // (3) Z-score — statistical extremeness of the most extreme %K in the window.
            if (settings.StochMinExtremeZScore > 0m)
            {
                double? z = this.StochExtremeZScore(SymbolInterval, CandleLast, lookback, SignalSide);
                if (!z.HasValue)
                {
                    ExtraText = "Stoch z-score: insufficient/flat sample";
                    return false;
                }
                double need = (double)settings.StochMinExtremeZScore;
                bool ok = SignalSide == CryptoTradeSide.Long ? z.Value <= -need : z.Value >= need;
                if (!ok)
                {
                    ExtraText = $"Stoch z-score {z.Value:N2} not extreme enough (need {(SignalSide == CryptoTradeSide.Long ? "≤ -" : "≥ ")}{need:N2})";
                    return false;
                }
            }
        }

        return true;
    }


    /// <summary>
    /// Expensive entry-condition checks: candlePrev-dependent recovery checks
    /// followed by trend calculations (most expensive last).
    /// </summary>
    protected bool CheckExpensiveEntryConditions(SettingsEntryConditions settings)
    {
        if (settings.CheckFurtherPriceMove
            || settings.CheckIncreasingMacd
            || settings.CheckIncreasingRsi
            || settings.CheckIncreasingStoch)
        {
            if (!GetPrevCandle(CandleLast!, out MyData? candlePrev) || candlePrev == null)
                return false;

            if (settings.CheckFurtherPriceMove)
            {
                switch (SignalSide)
                {
                    case CryptoTradeSide.Long:
                        if (CandleLast.Candle.Close < candlePrev!.Candle.Close)
                        {
                            ExtraText = $"Price {candlePrev!.Candle.Close:N8} goes down even more {CandleLast.Candle.Close:N8}";
                            return false;
                        }
                        break;
                    case CryptoTradeSide.Short:
                        if (CandleLast.Candle.Close > candlePrev!.Candle.Close)
                        {
                            ExtraText = $"Price {candlePrev!.Candle.Close:N8} goes up even more {CandleLast.Candle.Close:N8}";
                            return false;
                        }
                        break;
                }
            }

            if (settings.CheckIncreasingMacd)
            {
                int barCount = settings.IncreasingMacdCandles > 0 ? settings.IncreasingMacdCandles : MacdRecoveryBarCount;

                switch (SignalSide)
                {
                    case CryptoTradeSide.Long:
                        if (!this.IsMacdRecoveryOversold(barCount))
                            return false;
                        break;
                    case CryptoTradeSide.Short:
                        if (!this.IsMacdRecoveryOverbought(barCount))
                            return false;
                        break;
                }
            }

            if (settings.CheckIncreasingRsi)
            {
                switch (SignalSide)
                {
                    case CryptoTradeSide.Long:
                        if (CandleLast?.CandleData?.Rsi <= candlePrev?.CandleData?.Rsi)
                        {
                            ExtraText = $"Rsi {candlePrev.CandleData.Rsi:N8} not recovering <= {CandleLast.CandleData.Rsi:N8}";
                            return false;
                        }
                        break;
                    case CryptoTradeSide.Short:
                        if (CandleLast?.CandleData?.Rsi >= candlePrev?.CandleData?.Rsi)
                        {
                            ExtraText = $"Rsi {candlePrev.CandleData.Rsi:N8} not recovering >= {CandleLast.CandleData.Rsi:N8}";
                            return false;
                        }
                        break;
                }
            }

            // Red %D = signal, average from the last 3 %K values
            // Blue %K = Oscilator calculated from the last 14 candles
            if (settings.CheckIncreasingStoch)
            {
                switch (SignalSide)
                {
                    case CryptoTradeSide.Long:
                        // %K should recover
                        if (!settings.IncreasingStochAboveOnly
                            && CandleLast?.CandleData?.StochOscillator <= candlePrev?.CandleData?.StochOscillator)
                        {
                            ExtraText = $"Stoch.K {candlePrev.CandleData.StochOscillator:N8} not recovering < {CandleLast.CandleData.StochOscillator:N8}";
                            return false;
                        }

                        // %D and %K should have crossed, %K(quick/blue) > %D(slow/red)
                        if (CandleLast?.CandleData?.StochOscillator <= CandleLast?.CandleData?.StochSignal)
                        {
                            ExtraText = $"Stoch.%D {candlePrev?.CandleData?.StochSignal:N8} not above %K {candlePrev?.CandleData?.StochOscillator:N8}";
                            return false;
                        }

                        if (!settings.IncreasingStochAboveOnly
                            && !IsStochCurve(settings.IncreasingStochCandles, settings.IncreasingStochAccelerating))
                            return false;

                        if (!IsStochAboveMinimum(settings.IncreasingStochMinimumK))
                            return false;
                        break;
                    case CryptoTradeSide.Short:
                        // %K should recover (= fall) for a short — refuse while it is still rising.
                        if (!settings.IncreasingStochAboveOnly
                            && CandleLast?.CandleData!.StochOscillator >= candlePrev?.CandleData?.StochOscillator)
                        {
                            ExtraText = $"Stoch.K {candlePrev.CandleData.StochOscillator:N8} not recovering > {CandleLast.CandleData?.StochOscillator:N8}";
                            return false;
                        }

                        // BUGFIX: the previous condition was StochSignal > StochOscillator (= %D > %K
                        // = %K < %D), which is the DESIRED short state — so the check refused exactly
                        // when it should have allowed and vice versa, letting bullish %K-above-%D
                        // setups through on shorts. Correct test: refuse while %K is still above %D
                        // (cross has not yet happened in the short direction).
                        if (CandleLast?.CandleData?.StochOscillator >= CandleLast?.CandleData?.StochSignal)
                        {
                            ExtraText = $"Stoch.%K {CandleLast?.CandleData?.StochOscillator:N8} not below %D {CandleLast?.CandleData?.StochSignal:N8}";
                            return false;
                        }

                        if (!settings.IncreasingStochAboveOnly
                            && !IsStochCurve(settings.IncreasingStochCandles, settings.IncreasingStochAccelerating))
                            return false;

                        if (!IsStochAboveMinimum(settings.IncreasingStochMinimumK))
                            return false;
                        break;
                }
            }
        }

        if (settings.CheckTrendPrimaryDirection && !CheckTrendPrimary(settings.TrendPrimaryDirectionCount))
            return false;

        if (settings.CheckTrendSecondaryDirection && !CheckTrendSecondary(settings.TrendSecondaryDirectionCount))
            return false;

        // Last: it scans a few hundred 1h candles, the most expensive check of all
        // Moved to GiveUp on 29-09-2026: here a "no" postponed the short instead of skipping it.
        //if (settings.SkipShortAboveSupport && SignalSide == CryptoTradeSide.Short
        //    && !CheckRoomAboveSupport(settings.SupportMinimumRoomAtr))
        //    return false;

        return true;
    }


    /// <summary>
    /// The longer form of CheckIncreasingStoch: %K rose (fell, for a short) on each of the last
    /// <paramref name="candles"/> candles and, with <paramref name="accelerating"/>, every step was
    /// bigger than the step before it. One candle without acceleration is the original rule, which
    /// the caller has checked already. Sets ExtraText on a no.
    /// </summary>
    public bool IsStochCurve(int candles, bool accelerating)
    {
        if (candles <= 1 && !accelerating)
            return true;
        int count = Math.Max(1, candles);

        // +1 for a long (%K has to rise), -1 for a short
        double direction = SignalSide == CryptoTradeSide.Long ? 1 : -1;
        double? previousStep = null;
        MyData? walk = CandleLast;
        for (int i = 0; i < count; i++)
        {
            if (!GetPrevCandle(walk, out MyData? prev) || prev == null)
            {
                ExtraText = $"Stoch curve: not enough candles ({i} of {count})";
                return false;
            }

            double? k = walk!.CandleData?.StochOscillator;
            double? kPrev = prev.CandleData?.StochOscillator;
            if (k == null || kPrev == null)
            {
                ExtraText = "Stoch curve: no stochastic values";
                return false;
            }

            // Walking back in time: this step has to be positive and smaller than the one after it
            double step = direction * (k.Value - kPrev.Value);
            if (step <= 0)
            {
                ExtraText = $"Stoch curve: %K did not move our way {i + 1} candle(s) back (step {direction * step:N2})";
                return false;
            }
            if (accelerating && previousStep.HasValue && step >= previousStep.Value)
            {
                ExtraText = $"Stoch curve: step {direction * step:N2} not smaller than the later step {direction * previousStep.Value:N2}";
                return false;
            }

            previousStep = step;
            walk = prev;
        }
        return true;
    }


    /// <summary>
    /// SettingsEntryConditions.IncreasingStochMinimumK: %K on CandleLast is at least
    /// <paramref name="minimumK"/> for a long, at most 100 minus it for a short. Zero or less is off.
    /// Sets ExtraText on a no.
    /// </summary>
    public bool IsStochAboveMinimum(decimal minimumK)
    {
        if (minimumK <= 0)
            return true;

        double? k = CandleLast?.CandleData?.StochOscillator;
        if (k == null)
        {
            ExtraText = "Stoch minimum: no stochastic value";
            return false;
        }

        double level = SignalSide == CryptoTradeSide.Long ? (double)minimumK : 100 - (double)minimumK;
        bool ok = SignalSide == CryptoTradeSide.Long ? k.Value >= level : k.Value <= level;
        if (!ok)
            ExtraText = $"Stoch minimum: %K {k.Value:N2} not yet {(SignalSide == CryptoTradeSide.Long ? "above" : "below")} {level:N2}";
        return ok;
    }


    /// <summary>
    /// The short filter of SettingsEntryConditions.SkipShortAboveSupport: false when the nearest 1h
    /// support under the price is closer than <paramref name="minimumRoomAtr"/> average 1h candles.
    /// Since 31-12-2026 the supports are the zones the chart draws, and the room is counted from the top of
    /// the zone; inside the zone there is none.
    /// Too little 1h history (fewer than 60 candles) or no support at all lets the short through.
    /// </summary>
    // Per symbol: the 1h candle the zones were made for, the zones and the ATR of that candle
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (CandleTime Hour, List<SupportResistanceZone>? Zones, double Atr)> SupportLevelCache = new();

    protected bool CheckRoomAboveSupport(decimal minimumRoomAtr)
    {
        CryptoInterval? hour = GlobalData.IntervalListPeriod.GetValueOrDefault(CryptoIntervalPeriod.interval1h);
        if (hour == null)
            return true;

        // The 1h candles that are closed at the close of the candle being evaluated
        CandleTime closeTime = CandleLast.Candle.OpenTime + Interval.Duration;
        CandleTime lastHour = new CandleTime(closeTime.Minutes - hour.Duration).AlignToIntervalMinutes(hour.Duration);
        // The levels only change with a new 1h candle, and GiveUp asks on every candle a signal waits
        var key = Symbol.Name;
        if (!SupportLevelCache.TryGetValue(key, out var cached) || cached.Hour != lastHour)
        {
            List<CryptoCandle> candles = SupportResistanceCandles.Collect(Symbol, hour, lastHour, CandleTools.CandleCountFetch);
            //var levels = candles.Count < 60 ? null : SupportResistance.CurrentLevels(candles, out double levelAtr);
            List<SupportResistanceZone>? zones = candles.Count < 60 ? null : [.. SupportResistanceZones.Find(candles).Select(z => z.Zone)];
            cached = (lastHour, zones, zones == null ? double.NaN : SupportResistance.LastAtr(candles));
            SupportLevelCache[key] = cached;
        }
        if (cached.Zones == null)
            return true;

        double price = (double)CandleLast.Candle.Close;
        double? room = SupportResistanceZones.RoomAboveSupport(cached.Zones, cached.Atr, price, out SupportResistanceZone support);
        if (room == null || room.Value >= (double)minimumRoomAtr)
            return true;

        ExtraText = $"short just above the 1h support {support.Low.ToString(Symbol.PriceDisplayFormat)}-{support.High.ToString(Symbol.PriceDisplayFormat)} ({room.Value:N2} ATR, minimum {minimumRoomAtr:N2})";
        return false;
    }


    /// <summary>
    /// Extra controles nadat we het accepteren
    /// </summary>
    public virtual bool AllowStepIn(CryptoSignal signal)
    {
        var settings = ResolveEntryConditions();

        // Watch first, act later. Returning false keeps the signal in SignalList so the next candle
        // examines it again; GiveUp above is what removes it, either because it ran too far against
        // us or because EntryRemoveTime expired.
        if (!WatchWindowHasPassed(signal, settings))
        {
            ExtraText = $"watching for {settings.EntryWaitCandles} candle(s) after the signal";
            return false;
        }

        if (!CheckCheapEntryConditions(settings))
            return false;

        return CheckExpensiveEntryConditions(settings);
    }


    // Get the candle and indicator data from the signal interval
    public bool GetPrevCandle(MyData? oldCandle, out MyData? newCandle)
    {
        if (oldCandle == null)
        {
            ExtraText = $"Candle = null";
            newCandle = null;
            return false;
        }

        CandleTime targetTime = oldCandle.Candle.OpenTime - Interval.Duration;
        if (!SymbolInterval.TryGetCandle(targetTime, out newCandle))
        {
            ExtraText = $"No prev candle or data! {targetTime.ToDateTime().ToLocalTime()}";
            newCandle = null;
            return false;
        }


        if (!IndicatorsOkay(newCandle!))
        {
            ExtraText = $"Prev problem indicators! {targetTime.ToDateTime().ToLocalTime()}";
            return false;
        }

        return true;
    }

    // Get the previous candle and indicator data from a DIFFERENT interval
    public bool GetPrevCandle(CryptoInterval interval, MyData? oldData, out MyData? newData)
    {
        if (oldData == null)
        {
            ExtraText = $"Candle = null";
            newData = null;
            return false;
        }

        CandleTime targetTime = oldData.Candle.OpenTime - interval.Duration;
        if (!Symbol.GetSymbolInterval(interval.IntervalPeriod).TryGetCandle(targetTime, out newData))
        {
            ExtraText = $"No prev candle or data! {targetTime.ToDateTime().ToLocalTime()}";
            newData = null;
            return false;
        }

        if (!IndicatorsOkay(newData!))
        {
            ExtraText = $"Prev problem indicators! {targetTime.ToDateTime().ToLocalTime()}";
            return false;
        }

        return true;
    }


    // Get the candle and indicator data from a DIFFERENT interval
    public bool GetNextCandle(CryptoInterval interval, MyData? oldData, out MyData? newData)
    {
        if (oldData == null)
        {
            newData = null;
            return false;
        }

        CandleTime targetTime = oldData.Candle.OpenTime + interval.Duration;
        if (!Symbol.GetSymbolInterval(interval.IntervalPeriod).TryGetCandle(targetTime, out newData))
        {
            ExtraText = $"No next candle or data! {targetTime.ToDateTime().ToLocalTime()}";
            newData = null;
            return false;
        }

        if (!IndicatorsOkay(newData!))
        {
            ExtraText = $"Next problem indicators! {targetTime.ToDateTime().ToLocalTime()}";
            return false;
        }

        return true;
    }


    protected MyData? HadStobbInThelastXCandles(CryptoTradeSide side, int skipCandleCount, int candleCount, bool useHighLow)
    {
        // Is de prijs onlangs dicht bij de onderste bb geweest?
        MyData? candle = CandleLast;
        while (candleCount > 0)
        {
            skipCandleCount--;
            bool isOverSold = candle is not null && candle.IsBelowBollingerBands(useHighLow) && candle.StochOversold();
            bool isOverBought = candle is not null && candle.IsAboveBollingerBands(useHighLow) && candle.StochOverbought();

            // The swing is also over once the Stoch reached the other extreme, or the price reached the
            // opposite band (either one is enough). Stoch and price rarely reach the opposite band on the same
            // candle, so the full counter signal alone let a complete swing through (a dip of the
            // previous move was taken as the previous signal).
            // (StochOverbought/StochOversold answer true when the values are missing, hence the null checks.)
            CryptoData? data = candle?.CandleData;

            if (side == CryptoTradeSide.Long)
            {
                if (isOverBought) // Een short melding! Nee ongeldig!
                    return null;
                if (data?.StochOscillator is not null && data.StochSignal is not null && candle!.StochOverbought())
                    return null;
                if (candle is not null && candle.IsAboveBollingerBands(useHighLow))
                    return null;
                if (skipCandleCount < 0 && isOverSold)
                    return candle;
            }
            else
            {
                if (isOverSold) // Een long melding! Nee ongeldig!
                    return null;
                if (data?.StochOscillator is not null && data.StochSignal is not null && candle!.StochOversold())
                    return null;
                if (candle is not null && candle.IsBelowBollingerBands(useHighLow))
                    return null;
                if (skipCandleCount < 0 && isOverBought)
                    return candle;
            }

            if (!GetPrevCandle(candle, out candle))
                return null;
            candleCount--;
        }

        return null;
    }



    protected MyData? HadStorsiInThelastXCandles(CryptoTradeSide side, int skipCandleCount, int candleCount, int correction = 0)
    {
        // Is de prijs onlangs dicht bij de onderste bb geweest?
        MyData? candle = CandleLast;
        while (candleCount > 0)
        {
            skipCandleCount--; // GlobalData.Settings.Signal.StoRsi.AddRsiAmount
            bool isOverSold = candle is not null && candle.RsiOversold(correction) && candle.StochOversold();
            bool isOverBought = candle is not null && candle.RsiOverbought(correction) && candle.StochOverbought();

            if (side == CryptoTradeSide.Long)
            {
                if (isOverBought) // Een short melding! Nee ongeldig!
                    return null;
                if (skipCandleCount < 0 && isOverSold)
                    return candle;
            }
            else
            {
                if (isOverSold) // Een long melding! Nee ongeldig!
                    return null;
                if (skipCandleCount < 0 && isOverBought)
                    return candle;
            }

            if (!GetPrevCandle(candle, out candle))
                return null;
            candleCount--;
        }

        return null;
    }

    protected bool InLowerPartOfBollingerBands(int candleCount, decimal percentage, bool useLowHigh)
    {
        // Was the price near the lower bb? The LOWER of open and close, the mirror of the upper
        // helper - this took the higher one until 26-09-2026 (open point 115).

        MyData? last = CandleLast;
        while (candleCount-- > 0)
        {
            decimal band = (decimal)last!.CandleData?.BollingerBandsLowerBand!;
            band += (decimal)last!.CandleData?.BollingerBandsDeviation! * percentage / 100m;

            decimal value;
            if (useLowHigh)
                value = last.Candle.Low;
            else
                value = Math.Min(last.Candle.Open, last.Candle.Close);

            if (value <= band)
                return true;

            if (!GetPrevCandle(last, out last))
                return false;
        }

        return false;
    }


    protected bool InUpperPartOfBollingerBands(int candleCount, decimal percentage, bool useLowHigh)
    {
        // Was the price near the upper bb?

        MyData? last = CandleLast;
        while (candleCount > 0)
        {
            decimal band = (decimal)last!.CandleData?.BollingerBandsUpperBand!;
            band -= (decimal)last!.CandleData?.BollingerBandsDeviation! * percentage / 100m;

            decimal value;
            if (useLowHigh)
                value = last.Candle.High;
            else
                value = Math.Max(last.Candle.Open, last.Candle.Close);

            if (value >= band)
                return true;

            if (!GetPrevCandle(last, out last))
                return false;
            candleCount--;
        }

        return false;
    }


    protected bool CheckMa200Filter(bool enabled, decimal minDistancePercentage, int confirmationCandles)
    {
        if (!enabled)
            return true;

        var ma200 = CandleLast?.CandleData?.Sma200;
        if (ma200 == null)
        {
            ExtraText = "MA200 not available";
            return false;
        }

        decimal ma200Value = (decimal)ma200.Value;
        decimal buffer = ma200Value * minDistancePercentage / 100m;

        switch (SignalSide)
        {
            case CryptoTradeSide.Long:
                if (CandleLast?.Candle.Close <= ma200Value + buffer)
                {
                    ExtraText = $"Price {CandleLast.Candle.Close:N8} not above MA200+buffer {ma200Value + buffer:N8} (MA200={ma200Value:N8}, buffer={minDistancePercentage}%)";
                    return false;
                }
                break;
            case CryptoTradeSide.Short:
                if (CandleLast?.Candle.Close >= ma200Value - buffer)
                {
                    ExtraText = $"Price {CandleLast.Candle.Close:N8} not below MA200-buffer {ma200Value - buffer:N8} (MA200={ma200Value:N8}, buffer={minDistancePercentage}%)";
                    return false;
                }
                break;
        }

        if (confirmationCandles > 0)
        {
            MyData? candle = CandleLast;
            for (int i = 0; i < confirmationCandles; i++)
            {
                if (!GetPrevCandle(candle!, out candle) || candle == null)
                {
                    ExtraText = $"Not enough candles for MA200 confirmation ({i}/{confirmationCandles})";
                    return false;
                }

                var prevMa200 = candle.CandleData?.Sma200;
                if (prevMa200 == null)
                {
                    ExtraText = $"MA200 not available for confirmation candle {i + 1}";
                    return false;
                }

                decimal prevMa200Value = (decimal)prevMa200.Value;

                switch (SignalSide)
                {
                    case CryptoTradeSide.Long:
                        if (candle.Candle.Close <= prevMa200Value)
                        {
                            ExtraText = $"MA200 confirmation failed: candle {i + 1} close {candle.Candle.Close:N8} not above MA200 {prevMa200Value:N8}";
                            return false;
                        }
                        break;
                    case CryptoTradeSide.Short:
                        if (candle.Candle.Close >= prevMa200Value)
                        {
                            ExtraText = $"MA200 confirmation failed: candle {i + 1} close {candle.Candle.Close:N8} not below MA200 {prevMa200Value:N8}";
                            return false;
                        }
                        break;
                }
            }
        }

        return true;
    }


    /// <summary>
    /// Als de ma200 en ma50 elkaar gekruist of geraakt hebben dan is het een nogo
    /// Er geen crosover is geweest van de 200 en 50 in de laatste x candles.
    /// </summary>
    public bool HasCrossed200and50(int candleCount, out int candlesAgo)
    {
        // We gaan van rechts naar links (dus prev en last zijn ietwat raar)
        candlesAgo = 0;
        CandleTime time = CandleLast.Candle.OpenTime;
        MyData? prevCandle = null;
        while (candleCount >= 0)
        {
            if (SymbolInterval.TryGetCandle(time, out MyData? lastCandle))
            {
                //TimeDebug = CandleTools.GetUnixDate(lCandle.OpenTime);
                if (prevCandle != null)
                {
                    if (IndicatorsOkay(lastCandle!) && IndicatorsOkay(prevCandle))
                    {
                        // de 50 kruist de 200 naar boven
                        if (prevCandle.CandleData!.Sma50 < prevCandle.CandleData.Sma200 &&
                                lastCandle!.CandleData!.Sma50 >= lastCandle.CandleData.Sma200)
                            return true;
                        // de 50 kruist de 200 naar beneden
                        if (prevCandle.CandleData!.Sma50 > prevCandle.CandleData.Sma200 &&
                                lastCandle!.CandleData!.Sma50 <= lastCandle.CandleData.Sma200)
                            return true;
                    }
                }
            }

            candlesAgo++;
            candleCount--;
            prevCandle = lastCandle;
            time -= Interval.Duration;
        }
        return false;
    }


    /// <summary>
    /// Als de ma200 en ma20 elkaar gekruist of geraakt hebben dan is het een nogo
    /// Er geen crosover is geweest van de 200 en 50 in de laatste x candles.
    /// </summary>
    public bool HasCrossed200and20(int candleCount, out int candlesAgo)
    {
        // We gaan van rechts naar links (dus prev en last zijn ietwat raar)
        candlesAgo = 0;
        CandleTime time = CandleLast.Candle.OpenTime;
        MyData? prevCandle = null;
        while (candleCount >= 0)
        {
            if (SymbolInterval.TryGetCandle(time, out MyData? lastCandle))
            {
                //TimeDebug = CandleTools.GetUnixDate(lCandle.OpenTime);
                if (prevCandle != null)
                {
                    if (IndicatorsOkay(lastCandle!) && IndicatorsOkay(prevCandle))
                    {
                        // de 50 kruist de 200 naar boven
                        if (prevCandle.CandleData!.Sma20 < prevCandle.CandleData.Sma200 &&
                                lastCandle!.CandleData!.Sma20 >= lastCandle.CandleData.Sma200)
                            return true;
                        // de 50 kruist de 200 naar beneden
                        if (prevCandle.CandleData!.Sma20 > prevCandle.CandleData.Sma200 &&
                                lastCandle!.CandleData!.Sma20 <= lastCandle.CandleData.Sma200)
                            return true;
                    }
                }
            }
            candlesAgo++;
            candleCount--;
            prevCandle = lastCandle;
            time -= Interval.Duration;
        }
        return false;
    }


    /// <summary>
    /// Als de ma200 en ma50 elkaar gekruist of geraakt hebben dan is het een nogo
    /// Er geen crosover is geweest van de 200 en 50 in de laatste x candles.
    /// </summary>
    public bool HasCrossed50and20(int candleCount, out int candlesAgo)
    {
        // We gaan van rechts naar links (dus prev en last zijn ietwat raar)
        candlesAgo = 0;
        CandleTime time = CandleLast.Candle.OpenTime;
        MyData? prevCandle = null;
        while (candleCount >= 0)
        {
            if (SymbolInterval.TryGetCandle(time, out MyData? lastCandle))
            {
                //TimeDebug = CandleTools.GetUnixDate(lCandle.OpenTime);
                if (prevCandle != null)
                {
                    if (IndicatorsOkay(lastCandle!) && IndicatorsOkay(prevCandle))
                    {
                        // de 50 kruist de 20 naar boven
                        if (prevCandle.CandleData!.Sma50 < prevCandle.CandleData.Sma20 &&
                                lastCandle!.CandleData!.Sma50 >= lastCandle.CandleData.Sma20)
                            return true;

                        // de 50 kruist de 20 naar beneden
                        if (prevCandle.CandleData!.Sma50 > prevCandle.CandleData.Sma20 &&
                                lastCandle!.CandleData!.Sma50 <= lastCandle.CandleData.Sma20)
                            return true;
                    }
                }
            }

            candlesAgo++;
            candleCount--;
            prevCandle = lastCandle;
            time -= Interval.Duration;
        }
        return false;
    }


    public bool CheckMaCrossings(
        bool ma200AndMa20Crossing, int ma200AndMa20Lookback,
        bool ma200AndMa50Crossing, int ma200AndMa50Lookback,
        bool ma50AndMa20Crossing, int ma50AndMa20Lookback,
        out string response)
    {
        if (ma200AndMa20Crossing && HasCrossed200and20(ma200AndMa20Lookback, out int candlesAgo))
        {
            response = string.Format("ma200 and ma20 crossed ({0} candles)", candlesAgo);
            return false;
        }
        if (ma200AndMa50Crossing && HasCrossed200and50(ma200AndMa50Lookback, out candlesAgo))
        {
            response = string.Format("ma200 and ma50 crossed ({0} candles)", candlesAgo);
            return false;
        }
        if (ma50AndMa20Crossing && HasCrossed50and20(ma50AndMa20Lookback, out candlesAgo))
        {
            response = string.Format("ma50 and ma20 crossed ({0} candles)", candlesAgo);
            return false;
        }

        response = "";
        return true;
    }


    private bool CheckTrend(bool primaryTrend, string captionTrend, int intervalCount)
    {
        var trendType = primaryTrend ? GlobalData.Settings.Trend.Primary : GlobalData.Settings.Trend.Secondary;
        _ = SymbolTrend.CalculateSymbolTrendAsync(Symbol, trendType).Result;

        // Guard against the noise on the lower timeframes
        var period = Interval.IntervalPeriod;
        //if (period < CryptoIntervalPeriod.interval5m)
        //    period = CryptoIntervalPeriod.interval5m;

        while (intervalCount-- > 0)
        {
            // Stop at the weekly interval. CalculateSymbolTrendAsync deliberately skips interval1w,
            // so its trend slot stays Unknown and every signal reaching it would be refused for the
            // wrong reason. There is nothing above 1w either: GetSymbolInterval indexes straight
            // into SymbolIntervalList, so one step further would read past the end of that list.
            if (period >= CryptoIntervalPeriod.interval1w)
                break;

            var symbolPeriod = Symbol.GetSymbolInterval(period);
            var trendData = primaryTrend ? symbolPeriod.TrendPrimary : symbolPeriod.TrendSecondary;
            var trend = trendData.Trend;

            switch (SignalSide)
            {
                case CryptoTradeSide.Long:
                    if (trend != CryptoTrendIndicator.Bullish)
                    {
                        ExtraText = $"Trend{captionTrend} {trend}, need Bullish";
                        return false;
                    }
                    // Structure check: if current price has broken below the most recent swing-low,
                    // the bullish structure is invalidated even though Trend still reports Bullish.
                    // The most recent Low is either LastPivot (when type='L') or PrevPivot (when
                    // LastPivot is the High that followed the Low). When there are <2 pivots yet,
                    // both lookups return null and we skip the check.
                    decimal? lastLow = trendData.LastPivotType == 'L' ? trendData.LastPivotValue
                                     : trendData.PrevPivotType == 'L' ? trendData.PrevPivotValue
                                     : null;
                    if (lastLow.HasValue && CandleLast.Candle.Close < lastLow.Value)
                    {
                        ExtraText = $"Trend{captionTrend} {period} price {CandleLast.Candle.Close:N8} below last low {lastLow.Value:N8}";
                        return false;
                    }
                    break;
                case CryptoTradeSide.Short:
                    if (trend != CryptoTrendIndicator.Bearish)
                    {
                        ExtraText = $"Trend{captionTrend} {trend}, need Bearish";
                        return false;
                    }

                    // Mirror: if current price has broken above the most recent swing-high, the
                    // bearish structure is invalidated.
                    decimal? lastHigh = trendData.LastPivotType == 'H' ? trendData.LastPivotValue
                                      : trendData.PrevPivotType == 'H' ? trendData.PrevPivotValue
                                      : null;
                    if (lastHigh.HasValue && CandleLast.Candle.Close > lastHigh.Value)
                    {
                        ExtraText = $"Trend{captionTrend} {period} price {CandleLast.Candle.Close:N8} above last high {lastHigh.Value:N8}";
                        return false;
                    }
                    break;
            }
            period++;
        }

        return true;
    }

    public bool CheckTrendPrimary(int intervalCount = 2)
    {
        return CheckTrend(true, "primary", intervalCount);
    }


    public bool CheckTrendSecondary(int intervalCount = 2)
    {
        return CheckTrend(false, "secondary", intervalCount);
    }

}