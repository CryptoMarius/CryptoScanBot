using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Exchange.Altrady;
using CryptoScanner.Core.Messages;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;

using Dapper.Contrib.Extensions;

using Skender.Stock.Indicators;

using System.Diagnostics;

namespace CryptoScanner.Core.Trader;

public class PositionMonitor : IDisposable
{
    public CryptoSymbol Symbol { get; set; }
    private static readonly SemaphoreSlim Semaphore = new(1);

    // De laatste gesloten 1m candle
    public CryptoCandle LastCandle1m { get; set; }
    // De sluittijd van deze candle (als unixtime) - De CurrentTime bij backtesting
    public CandleTime LastCandle1mCloseTime { get; set; }
    // De sluittijd van deze candle (als DateTime) - De CurrentTime bij backtesting
    public DateTime LastCandle1mCloseTimeDate { get; set; }
    //public CryptoDatabase Database { get; set; } = new();

    // Opened on first use instead of in the constructor. A monitor is made for every symbol on every
    // 1m candle, and most of them never touch the database (no position, or nothing changed); each
    // still leased a connection from the pool and ran two PRAGMAs on it. In run 2550 that was the
    // largest unmeasured part of the pipeline (29,4 million monitors). Same connection, same order of
    // the writes, only later or not at all.
    private CryptoDatabase? database;
    public CryptoDatabase Database
    {
        get
        {
            if (database == null)
            {
                database = new CryptoDatabase();
                database.Open();
            }
            return database;
        }
    }
    // Per side since 04-12-2026 (a rule with a direction pauses only one side)
    public bool PauseBecauseOfTradingRulesLong { get; set; } = false;
    public bool PauseBecauseOfTradingRulesShort { get; set; } = false;

    private void CheckPauseBecauseOfTradingRules()
    {
        var data = GlobalData.ActiveExchange!.Data;
        PauseBecauseOfTradingRulesLong = !TradingRules.CheckTradingRules(data, CryptoTradeSide.Long, LastCandle1m.OpenTime, BaseIntervalDuration);
        PauseBecauseOfTradingRulesShort = !TradingRules.CheckTradingRules(data, CryptoTradeSide.Short, LastCandle1m.OpenTime, BaseIntervalDuration);
    }
    public uint BaseIntervalDuration { get; }


    public PositionMonitor(CryptoSymbol symbol, CryptoCandle lastCandle1m, uint baseIntervalDuration = 1)
    {
        Symbol = symbol;
        LastCandle1m = lastCandle1m;
        BaseIntervalDuration = baseIntervalDuration;

        // The last final 1m candle
        LastCandle1mCloseTime = lastCandle1m.OpenTime + baseIntervalDuration;
        LastCandle1mCloseTimeDate = LastCandle1mCloseTime.ToDateTime();

        //Database.Open();
    }

    /// <summary>
    /// A PositionMonitor is created per 1m candle (live) or per tick (emulator) and owns its own
    /// database connection, so it must be disposed deterministically instead of leaving the SQLite
    /// connection to the finalizer (a constant stream of leaked handles with hundreds of symbols).
    /// </summary>
    /// <summary>
    /// An update of a position, part or step. In the emulator it is queued for the end of the minute
    /// (TradeWrites) without opening the connection of this monitor at all.
    /// </summary>
    private void UpdateRow<T>(T entity) where T : class
    {
        // A row the emulator keeps in memory needs no write (RunStore)
        if (RunStore.Holds(entity))
            return;
        if (TradeWrites.Deferred)
            GlobalData.ThreadSaveObjects!.Defer(entity);
        else
            Database.Connection.Update(entity);
    }


    /// <summary>
    /// A new position, part or step. In the emulator it only gets its Id here (RunStore), again
    /// without opening the connection of this monitor.
    /// </summary>
    private void InsertRow<T>(T entity) where T : class
    {
        if (RunStore.Holds(entity))
            RunStore.Insert(entity);
        else
            Database.Connection.Insert(entity);
    }


    public void Dispose()
    {
        // Not through the property: that would open a connection only to close it again.
        database?.Dispose();
        GC.SuppressFinalize(this);
    }


    private bool CanOpenAdditionalDca(CryptoPosition position, out CryptoPositionStep? step,
        out decimal percentage, out decimal dcaPrice, out string reaction)
    {
        dcaPrice = 0;
        percentage = 0;

        if (position.SlMovedToBreakEven)
        {
            step = null;
            percentage = 0;
            reaction = "";
            return false;
        }

        if (position.PartCount >= TradeTools.EffectiveDcaList(position).Count)
        {
            step = null;
            percentage = 0;
            //reaction = $"Geen bijkopen nodig vanwege MAX DCA count (partcount={position.PartCount} dcaCount=GlobalData.Settings.Trading.DcaList.Count)";
            reaction = ""; // ignore
            return false;
        }

        // Een DCA zonder een voorgaande entry is onmogelijk
        if (!position.EntryPrice.HasValue || position.EntryPrice.Value == 0 || position.Invested == 0)
        {
            step = null;
            percentage = 0;
            //reaction = "Geen 1e entry gevonden (1)";
            reaction = ""; // ignore
            return false;
        }

        // long-positie: Retourneer de laagste buy order van een niet afgesloten part.
        // short-positie: Retourneer de hoogste sell order van een niet afgesloten part.
        step = null;
        CryptoOrderSide entryOrderSide = position.GetEntryOrderSide();
        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            // Afgesloten DCA parts sluiten we uit (omdat we zogenaamde jojo's uitvoeren)
            if (part.Purpose != CryptoPartPurpose.TakeProfit && !part.CloseTime.HasValue)
            {
                foreach (CryptoPositionStep stepX in part.StepList.Values.ToList())
                {
                    // Voor de zekerheid de Status=Filled erbij (het kan geen kwaad)
                    if (stepX.Side == entryOrderSide && stepX.CloseTime.HasValue && stepX.Status.IsFilled())
                    {
                        if (position.Side == CryptoTradeSide.Long)
                        {
                            if (step == null || stepX.Price < step.Price)
                                step = stepX;
                        }
                        else
                        {
                            if (step == null || stepX.Price > step.Price)
                                step = stepX;
                        }
                    }
                }
            }
        }
        // Een DCA zonder een voorgaande entry is onmogelijk
        if (step == null)
        {
            percentage = 0;
            reaction = "Geen 1e entry gevonden (2)";
            return false;
        }

        // Puspose: Event driven DCA, but we already have enough tiny problems..
        //// At least one cooldown period must have elapsed since the last filled entry.
        //// step.CloseTime is always set here because the search loop above filters on CloseTime.HasValue.
        //if (step.CloseTime!.Value.AddMinutes(GlobalData.Settings.Trading.GlobalBuyCooldownTime) > LastCandle1mCloseTimeDate)
        //{
        //    reaction = "het is te vroeg voor een bijkoop vanwege de cooldown";
        //    Symbol.ClearSignals();
        //    return false;
        //}



        // The next DCA target is calculated as a fixed % from the original entry price.
        // If that target is above (long) or below (short) the lowest already-filled entry,
        // a new DCA would be placed at a worse price than what we already have — skip it.
        // This guards against triggering an unnecessary DCA after a pause or restart.
        decimal entryPrice = position.EntryPrice.Value;
        // A ladder of the strategy's own is measured from the signal price: those levels lie on the
        // strategy's price levels (mac: the cloud lines) and go to Altrady as fixed prices.
        if (position.DcaList != null && position.SignalPrice > 0)
            entryPrice = position.SignalPrice;
        var dcaEntry = TradeTools.EffectiveDcaList(position)[position.PartCount];
        //decimal diffPrice = entryPrice * Math.Abs(dcaEntry.Percentage) / 100m;
        // Through PricePlacement, the one place every DCA, take profit and stop price is computed
        decimal levelPrice = PricePlacement.Adverse(position.Side, entryPrice, Math.Abs(dcaEntry.Percentage));
        if (position.Side == CryptoTradeSide.Long)
        {
            //dcaPrice = entryPrice - diffPrice;
            dcaPrice = levelPrice;
            if (dcaPrice >= step.Price)
            {
                reaction = $"dca {percentage} is niet nodig (long)";
                return false;
            }
        }
        else
        {
            //dcaPrice = entryPrice + diffPrice;
            dcaPrice = levelPrice;
            if (dcaPrice <= step.Price)
            {
                reaction = $"dca {percentage} is niet nodig (short)";
                return false;
            }
        }


        // Is er een openstaande DCA zonder enige entries of openstaande entry?
        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            if (part.Purpose == CryptoPartPurpose.Dca && !part.CloseTime.HasValue)
            {
                //int openOrders = 0;
                foreach (CryptoPositionStep stepX in part.StepList.Values.ToList())
                {
                    if (stepX.Side == entryOrderSide && stepX.Status == CryptoOrderStatus.New)
                    {
                        //openOrders += 1;

                        // Er staan een buy order klaar, dus openen we geen nieuwe DCA
                        if (stepX.Trailing == CryptoTrailing.None && stepX.OrderType == CryptoOrderType.Limit)
                        {
                            //reaction = "de positie heeft al een openstaande DCA";
                            reaction = "";
                            return false;
                        }

                        // We zijn aan het trailen, dus openen we geen nieuwe DCA
                        // (trailing DCA is niet meer ondersteund, zie CryptoTrailing)
                        //if (stepX.Trailing == CryptoTrailing.Trailing && stepX.OrderType == CryptoOrderType.StopLimit)
                        //{
                        //    reaction = "de positie heeft al een openstaande trailing DCA";
                        //    return false;
                        //}
                    }
                }

                // Er is al een DCA gemaakt maar het heeft nog geen orders of is gepauseerd vanwege barometer of andere oorzaken..
                if (part.StepList.Count == 0) // || openOrders == 0
                {
                    //reaction = "de positie heeft al een openstaande DCA";
                    reaction = "";
                    return false;
                }

            }
        }

        GlobalData.AddTextToLogTab($"{position.Symbol.Name} DCA partcount={position.PartCount} count={TradeTools.EffectiveDcaList(position).Count} dca.perc={dcaEntry.Percentage}");
        reaction = "";
        return true;
    }



    /// <summary>
    /// The intervals in the order their signals are judged this minute, following
    /// <see cref="SettingsTrading.SignalPriority"/>. Only ONE position can be open per coin, so the
    /// first signal that gets through opens it and the rest of the minute is never looked at - which
    /// makes this order the decision about which signal wins. See <see cref="CryptoSignalPriority"/>
    /// for why it used to be an accident.
    /// <para>
    /// The list is handed back untouched for the default, so nothing about an existing run changes.
    /// Intervals whose candle has not closed are left in: the caller skips them anyway, and leaving
    /// them out here would only mean doing that test twice.
    /// </para>
    /// </summary>
    /// <summary>
    /// A cooldown setting in minutes. With CooldownInCandles it is a number of candles of the given
    /// interval instead (open point 69); a null interval means "minutes" regardless.
    /// </summary>
    internal static int CooldownMinutes(int value, CryptoInterval? interval)
    {
        if (interval == null || !GlobalData.Settings.Trading.CooldownInCandles)
            return value;
        return value * (int)interval.Duration; // Duration is in minutes
    }


    /// <summary>
    /// Whether the symbol is still in its buy cooldown or its loss cooldown. Interval null counts
    /// the settings as minutes, otherwise as candles of that interval (see CooldownMinutes).
    /// </summary>
    private bool InTradeCooldown(CryptoInterval? interval, out string reaction)
    {
        int lossMinutes = CooldownMinutes(GlobalData.Settings.Trading.LossCooldownTime, interval);
        int buyMinutes = CooldownMinutes(GlobalData.Settings.Trading.GlobalBuyCooldownTime, interval);

        // Compare against the candle's CLOSE time: that is the moment this decision is taken, and
        // it is what LastTradeDate itself is written with. Comparing against the OPEN time made the
        // cooldown outlive itself by one base interval - 4 minutes on a 5m run, 14 on a 15m run -
        // so a coarser base interval discarded signals that a 1m run acted on.
        // A losing trade can buy a longer wait than the normal cooldown. It is counted from the
        // close of that losing position, not from the last fill, and it is a separate clock: a DCA
        // or take profit fill afterwards must not push it forward or cut it short.
        bool inLossCooldown = lossMinutes > 0
            && Symbol.LastLossDate.HasValue
            && Symbol.LastLossDate.Value.AddMinutes(lossMinutes) > LastCandle1mCloseTimeDate;

        if (inLossCooldown
            || (Symbol.LastTradeDate.HasValue && Symbol.LastTradeDate?.AddMinutes(buyMinutes) > LastCandle1mCloseTimeDate))
        {
            // Bypass cooldown when an unfilled position exists — no actual trade took place yet,
            // so a newer signal should be allowed to replace the waiting entry order.
            if (!PositionTools.OrdinaryPositionsOf(GlobalData.ActiveExchange!, Symbol)
                .Exists(p => p.Status == CryptoPositionStatus.Waiting))
            {
                reaction = inLossCooldown ? "is in cooldown after a loss" : "is in cooldown";
                return true;
            }
        }

        reaction = "";
        return false;
    }


    internal static List<CryptoSymbolInterval> OrderIntervalsForSignals(
        List<CryptoSymbolInterval> symbolIntervals, decimal lastPrice)
    {
        switch (GlobalData.Settings.Trading.SignalPriority)
        {
            case CryptoSignalPriority.LongestIntervalFirst:
                return [.. symbolIntervals.OrderByDescending(x => x.Interval!.Duration)];

            case CryptoSignalPriority.NearestEntryPrice:
                // By the signal that sits closest, so the interval holding the nearest entry is
                // judged first. An interval without signals has nothing to offer and goes last.
                return [.. symbolIntervals.OrderBy(x => x.SignalList.Count == 0
                    ? decimal.MaxValue
                    : x.SignalList.Min(s => Math.Abs(s.SignalPrice - lastPrice)))];

            default:
                return symbolIntervals;
        }
    }


    /// <summary>
    /// The signals of ONE interval in the order they are judged. Only
    /// <see cref="CryptoSignalPriority.NearestEntryPrice"/> has an opinion here; the other two decide
    /// between intervals and leave the list as it is.
    /// <para>
    /// In practice an interval holds at most ONE signal: SignalCreate calls ClearSignalsUpTo before
    /// adding, so a new signal empties its own interval and every lower one and only the newest
    /// survives. This method therefore does nothing today - it is here so the rule sits in one place
    /// for the day an interval can hold more than one, and so a test can state that.
    /// </para>
    /// </summary>
    internal static List<CryptoSignal> OrderSignals(List<CryptoSignal> signals, decimal lastPrice)
    {
        if (GlobalData.Settings.Trading.SignalPriority == CryptoSignalPriority.NearestEntryPrice)
            return [.. signals.OrderBy(s => Math.Abs(s.SignalPrice - lastPrice))];

        return signals;
    }


    private async Task CreateOrExtendPositionAsync()
    {
        string? lastPrice = Symbol.LastPrice?.ToString(Symbol.PriceDisplayFormat);
        string text = "Monitor " + Symbol.Name + " price=" + lastPrice;


        string reaction;
        // **************************************************
        // Global checks zoals barometer, active bot etc..
        // **************************************************

        // Als de bot niet actief is dan ook geen monitoring (queue leegmaken)
        // Blijkbaar is de bot dan door de gebruiker uitgezet, verwijder de signalen
        if (!GlobalData.Settings.Trading.Active)
        {
            //reaction = "trade-bot deactivated";
            //GlobalData.AddTextToLogTab($"{text} {reaction} (removed)");
            Symbol.ClearSignals();
            return;
        }

        // we doen (momenteel) alleen long posities
        if (!Symbol.LastPrice.HasValue)
        {
            reaction = "symbol price null";
            GlobalData.AddTextToLogTab($"{text} {reaction} (removed)");
            Symbol.ClearSignals();
            return;
        }

        // Om te voorkomen dat we te snel achter elkaar in dezelfde munt stappen
        // In candles (CooldownInCandles) the length depends on the interval of each signal, so the
        // check moves into the loop below; in minutes it holds for every signal at once.
        if (!GlobalData.Settings.Trading.CooldownInCandles && InTradeCooldown(null, out reaction))
        {
            GlobalData.AddTextToLogTab($"{text} {reaction} (removed)");
            Symbol.ClearSignals();
            return;
        }

        // Check the trading rules of the user (a quick drop of a symbol causes a pause)
        // Since 04-12-2026 per side, inside the loop below: a rule with a direction pauses only one side


        //GlobalData.AddTextToLogTab("Monitor " + symbol.Name); te druk in de log

        // ***************************************************************************
        // Per interval kan een signaal aanwezig zijn, regel de aankoop of de bijkoop
        // ***************************************************************************
        foreach (CryptoSymbolInterval symbolInterval in
            OrderIntervalsForSignals(Symbol.Data.SymbolIntervalList, Symbol.LastPrice!.Value))
        {
            CryptoInterval interval = symbolInterval.Interval!;
            // alleen voor de intervallen waar de candle net gesloten is
            // (0 % 180 = 0, 60 % 180 = 60, 120 % 180 = 120, 180 % 180 = 0)
            if (LastCandle1mCloseTime % interval.Duration == 0)
            {
                foreach (CryptoSignal signal in OrderSignals(symbolInterval.SignalList.ToList(), Symbol.LastPrice!.Value))
                {
                    text = "Monitor " + signal.DisplayText + " price=" + lastPrice;

                    // The trading rules of the user, for the side of this signal (a quick drop of a symbol causes a pause)
                    if (!TradingRules.CheckTradingRules(GlobalData.ActiveExchange!.Data, signal.Side, LastCandle1m.OpenTime, BaseIntervalDuration))
                    {
                        GlobalData.AddTextToLogTab($"{text} paused because of {GlobalData.ActiveExchange!.Data.GetPauseTrading(signal.Side).Text} (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }


                    // Does the user want to trade on this interval
                    if (!TradingConfig.Trading[signal.Side].IntervalPeriod.ContainsKey(interval.IntervalPeriod))
                    {
                        GlobalData.AddTextToLogTab("Monitor " + signal.DisplayText + " not trading on this interval (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }

                    // Does the user want to trade with this strategy
                    if (signal.Strategy == null || !TradingConfig.Trading[signal.Side].Strategy.ContainsKey(signal.Strategy))
                    {
                        GlobalData.AddTextToLogTab("Monitor " + signal.DisplayText + " not trading on this strategy (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }

                    // The cooldowns counted in candles of this signal's interval (open point 69)
                    if (GlobalData.Settings.Trading.CooldownInCandles && InTradeCooldown(interval, out string cooldownReaction))
                    {
                        GlobalData.AddTextToLogTab($"{text} {cooldownReaction} (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }

                    // Er zijn (technisch) niet altijd candles aanwezig
                    if (symbolInterval.CandleList.Count == 0)
                    {
                        GlobalData.AddTextToLogTab("Monitor " + signal.DisplayText + " no candles on this interval (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }

                    // Get the most recent candle (and check a lot of things)
                    CandleTime openTime = LastCandle1mCloseTime - interval.Duration;
                    var result = IndicatorEngine.CalculateIndicatorsForInterval(Symbol, interval, openTime, symbolInterval.IntervalPeriod);
                    if (!result.success)
                    {
                        GlobalData.AddTextToLogTab($"Monitor {Symbol.Name} unable to prepare indicators for interval {interval.Name} (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }

                    // Create the strategy and fill all the properties (todo: not a neat solution)
                    SignalCreateBase? algorithm = RegisterAlgorithms.GetAlgorithm(signal.Side, signal.Strategy);
                    if (algorithm == null)
                    {
                        GlobalData.AddTextToLogTab("Monitor " + signal.DisplayText + " unknown algorithm (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }
                    // Fill the missing properties
                    algorithm.Symbol = Symbol;
                    algorithm.Interval = signal.Interval;
                    algorithm.SymbolInterval = Symbol.GetSymbolInterval(signal.Interval.IntervalPeriod);
                    algorithm.CandleLast = result.candle!;


                    if (algorithm.GiveUp(signal))
                    {
                        GlobalData.AddTextToLogTab("Monitor " + signal.DisplayText + " " + algorithm.ExtraText + " giveup (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }

                    if (!algorithm.AllowStepIn(signal))
                    {
                        GlobalData.AddTextToLogTab(text + " " + algorithm.ExtraText + "  (not allowed yet, waiting)");
                        continue;
                    }

                    // A strategy may work its entry out again on the candle that let it in (stobb.band after
                    // waiting for the stochastic, 07-12-2026). Before anything below reads the signal's levels.
                    algorithm.ExtraText = "";
                    if (algorithm.RecalculateEntry(signal))
                        GlobalData.AddTextToLogTab($"{text} entry worked out again on the candle that let it in{algorithm.ExtraText}");


                    //******************************************
                    // GO!GO!GO! kan een aankoop of bijkoop zijn
                    // (kan aangeroepen worden op meerdere TF's)
                    //******************************************

                    // A strategy with parallel positions keeps a book of its own on this coin
                    if (RegisterAlgorithms.HasParallelPositions(signal.Strategy))
                    {
                        if (await TryOpenParallelPositionAsync(signal, symbolInterval, text))
                            return;
                        continue;
                    }

                    // And the ordinary strategies stay off a coin such a strategy holds positions on
                    if (PositionTools.PositionsOf(GlobalData.ActiveExchange!, Symbol).Any(PositionTools.IsParallel))
                    {
                        GlobalData.AddTextToLogTab($"{text} the coin holds parallel positions of another strategy (removed)");
                        symbolInterval.SignalList.Remove(signal);
                        continue;
                    }

                    {
                        // Room for another position on this coin (Trading.MaxPositionsPerCoin): the signal
                        // opens one of its own next to the open ones, long or short. With the default of 1
                        // there is never room once a position is open, and everything below is unchanged.
                        // A position its strategy already asked out of is left out: it closes on the next
                        // minute, so the signal goes the way of an empty coin (PositionTools.OccupyingPositionsOf).
                        List<CryptoPosition> coinPositions = PositionTools.OccupyingPositionsOf(GlobalData.ActiveExchange!, Symbol);
                        if (coinPositions.Count > 0 && coinPositions.Count < PositionTools.MaxPositionsPerCoin)
                        {
                            bool stop = await OpenNewPositionAsync(signal, symbolInterval, text, false);
                            // Used up once judged: a signal left behind would open another position on every
                            // candle until the coin is full (the same as TryOpenParallelPositionAsync).
                            symbolInterval.SignalList.Remove(signal);
                            if (stop)
                                return;
                            continue;
                        }

                        // The coin is full (or empty): the oldest waiting position may be replaced, otherwise
                        // the oldest position on the signal's side (DCA path below), otherwise the oldest one
                        CryptoPosition? position = coinPositions.Find(p => p.Status == CryptoPositionStatus.Waiting)
                            ?? coinPositions.Find(p => p.Side == signal.Side)
                            ?? (coinPositions.Count > 0 ? coinPositions[0] : null);

                        // Replace a Waiting (unfilled) position with the newer signal
                        // Not while its entry may have filled (EntryMayHaveFilled): then it goes the way
                        // of a cancel that failed, below
                        if (position != null && position.Status == CryptoPositionStatus.Waiting
                            && EntryMayHaveFilled(position, LastCandle1m, GlobalData.Clock.UtcNow))
                        {
                            GlobalData.AddTextToLogTab($"{text} not replacing {position.Side} position {position.Id}, its entry may have filled");
                            position.ForceCheckPosition = true;
                        }
                        else if (position != null && position.Status == CryptoPositionStatus.Waiting)
                        {
                            GlobalData.AddTextToLogTab($"{text} replacing unfilled {position.Side} position {position.Id} with new signal");

                            bool allCancelled = true;
                            foreach (CryptoPositionPart part in position.PartList.Values.ToList())
                            {
                                foreach (CryptoPositionStep step in part.StepList.Values.ToList())
                                {
                                    if (step.Status == CryptoOrderStatus.New)
                                    {
                                        var (cancelled, _) = await TradeTools.CancelOrder(Database, position, part, step,
                                            LastCandle1mCloseTimeDate, CryptoOrderStatus.PositionClosed, "replaced by new signal");
                                        if (!cancelled)
                                            allCancelled = false;
                                    }
                                }
                            }

                            if (allCancelled)
                            {
                                position.Status = CryptoPositionStatus.Cancelled;
                                position.CloseTime = LastCandle1mCloseTimeDate;
                                UpdateRow(position);

                                // 02-11-2026: this path does not pass ThreadCheckFinishedPosition, so the close
                                // for Altrady went missing: their entry stayed until its own expiration and the
                                // new signal below sent a second open, two positions there against one here.
                                if (ThreadCheckFinishedPosition.MustCloseAtAltrady(position))
                                    await AltradyWebhook.DelegateControlToAltradyAsync(position, command: "close");

                                // Remove without ClearSignals — signals are needed for the replacement position
                                GlobalData.ActiveExchange!.Data.PositionList.TryRemove(PositionTools.ListedKey(GlobalData.ActiveExchange!, position) ?? PositionTools.PositionListKey(position), out _);
                                GlobalData.SendMvvmMessage(new PositionIsClosedMessage(position));
                                GlobalData.PositionClosed?.Invoke(position);
                                GlobalData.PositionChanged?.Invoke(position, CryptoPositionEvent.Closed, null, null);
                                position = null;
                            }
                            else
                            {
                                // Cancel failed (order may have been filled in the meantime) — let normal processing handle it
                                position.ForceCheckPosition = true;
                            }
                        }

                        if (position == null)
                        {
                            if (await OpenNewPositionAsync(signal, symbolInterval, text, false))
                                return;
                            continue;
                        }
                        else
                        {
                            // We have an open position in this symbol (less checks)

                            // long positie: Alleen bijkopen als we ONDER de break-even prijs zitten
                            // short positie: Alleen bijkopen als we BOVEN de break-even prijs zitten
                            if ((position.Side == CryptoTradeSide.Long && signal.SignalPrice < position.BreakEvenPrice) ||
                                (position.Side == CryptoTradeSide.Short && signal.SignalPrice > position.BreakEvenPrice))
                            {
                                // A signal only ever adds to a position on its OWN side. Until 16-09-2026
                                // nothing here asked that question: the side checks before it are about
                                // whether this interval and strategy may trade at all
                                // (TradingConfig.Trading[signal.Side]), and the price check above reads
                                // position.Side. So a LONG signal on a coin holding a SHORT passed
                                // straight through, and it did so exactly when that short was deep under
                                // water - low enough for the band touch that fired the long, and at the
                                // same time above the break-even price of the short. The position then
                                // grew on the strength of a signal that says the other way.
                                //
                                // The line is also the measurement. How often this happened could not be
                                // read back afterwards: PendingDcaSignal carries the interval, the
                                // strategy, the price and the time, not the side, so nothing of it
                                // reached the DCA part in the database.
                                if (signal.Side != position.Side)
                                {
                                    GlobalData.AddTextToLogTab($"{text} {symbolInterval.Interval.Name} " +
                                        $"{signal.Side} signal does not belong to the open {position.Side} position (removed)");
                                    Symbol.ClearSignals();
                                    return;
                                }

                                // En een paar aanvullende condities...
                                if (!CanOpenAdditionalDca(position, out CryptoPositionStep? step, out decimal percentage, out decimal dcaPrice, out reaction))
                                {
                                    if (reaction != "")
                                    {
                                        GlobalData.AddTextToLogTab($"{text} {symbolInterval.Interval.Name} {reaction} (removed)");
                                    }
                                    Symbol.ClearSignals();
                                    return;
                                }

                                // Zo laat mogelijk controleren vanwege extra calls naar de exchange
                                var (success, reaction2) = AssetTools.FetchAssets(GlobalData.ActiveExchange);
                                if (!success)
                                {
                                    GlobalData.AddTextToLogTab(text + " " + reaction2);
                                    Symbol.ClearSignals();
                                    return;
                                }

                                var resultCheckAssets = AssetTools.CheckAvailableAssets(GlobalData.ActiveExchange!, Symbol, risk: RiskSizing.Input.From(position));
                                if (!resultCheckAssets.success)
                                {
                                    GlobalData.AddTextToLogTab(text + " " + resultCheckAssets.reaction);
                                    Symbol.ClearSignals();
                                    return;
                                }

                                // Signal the background thread to create the DCA part (all position
                                // mutations are serialized on the background thread under the semaphore).
                                position.PendingDcaSignal = new(signal.Interval, signal.Strategy, dcaPrice, LastCandle1mCloseTimeDate);
                                return;
                            }
                        }
                    }
                }
            }
        }
    }


    /// <summary>
    /// Opens a new position on this signal, after every check an entry has to pass. Was the body of
    /// the "no position yet" branch of <see cref="CreateOrExtendPositionAsync"/>; taken out unchanged
    /// on 23-10-2026 so the parallel positions (<see cref="TryOpenParallelPositionAsync"/>) go through
    /// exactly the same checks. Returns true when the caller has to stop looking at signals (the
    /// position was opened, or a check removed all signals of the symbol), false when only this
    /// signal was removed and the next one may be judged.
    /// </summary>
    /// <param name="parallel">The signal comes from a strategy with parallel positions: the coin may
    /// already hold positions of it, so only the long/short slots are counted.</param>
    private async Task<bool> OpenNewPositionAsync(CryptoSignal signal, CryptoSymbolInterval symbolInterval, string text, bool parallel)
    {
        string reaction;
        CryptoPosition? position = null;

        if (GlobalData.Settings.Trading.DisableNewPositions)
        {
            reaction = "openen van nieuwe posities niet toegestaan";
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            Symbol.ClearSignals();
            return true;
        }


        // Controles die noodzakelijk zijn voor een entry
        // (inclusief de overhead van controles van de analyser)
        // Deze code alleen uitvoeren voor de entry (niet een dca bijkoop)

        // A market Altrady does not carry (Paragon, an X-Perp) is still scanned and
        // still signals, but the trader does not open a position on it when Altrady
        // executes: the webhook would refuse it and leave a position without a
        // counterpart (Altrady) or an error per signal (PaperTradingAndAltrady).
        if (ProfitLockCalculator.UsesAltrady(GlobalData.Settings.Trading.TradeVia) && !AltradyWebhook.CanDelegate(Symbol))
        {
            GlobalData.AddTextToLogTab(text + $" product {Symbol.Product} is not carried by Altrady (removed)");
            Symbol.ClearSignals();
            return true;
        }

        // Is de barometer goed genoeg dat we willen traden?
        if (!TradingRules.CheckBarometerConditions(GlobalData.ActiveExchange!, Symbol.Quote, signal.Side, LastCandle1m.OpenTime, 60, out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            Symbol.ClearSignals();
            return true;
        }

        // Staat op de whitelist (kan leeg zijn)
        if (!SymbolTools.CheckSymbolWhiteListOversold(Symbol, signal.Side, out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            Symbol.ClearSignals();
            return true;
        }

        // Staat niet in de blacklist
        if (!SymbolTools.CheckSymbolBlackListOversold(Symbol, signal.Side, out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            Symbol.ClearSignals();
            return true;
        }

        // Heeft de munt genoeg 24h volume
        if (!SymbolTools.CheckValidMinimalVolume(Symbol, LastCandle1m.OpenTime, BaseIntervalDuration, out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            Symbol.ClearSignals();
            return true;
        }

        // Heeft de munt een redelijke prijs
        if (!SymbolTools.CheckValidMinimalPrice(Symbol, out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            Symbol.ClearSignals();
            return true;
        }

        // Munten waarvan de ticksize perc nogal groot is (barcode charts)
        if (!SymbolTools.CheckMinimumTickPercentage(Symbol, out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            Symbol.ClearSignals();
            return true;
        }

        // Controle of bepaalde intervallen in een uptrend of in een downtrend zijn
        if (!PositionTools.ValidTrendConditions(signal.Symbol, signal.Interval, TrendType.Primary, TradingConfig.Trading[signal.Side].Trend, out reaction))
        {
            if (TradingConfig.Trading[signal.Side].TrendLog)
                GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            symbolInterval.SignalList.Remove(signal);
            return false;
        }

        // Filter op de markettrend waarvan je wil dat die qua perc bullisch of bearisch zijn
        if (!PositionTools.ValidSymbolTrendConditions(signal.Symbol, TrendType.Primary, TradingConfig.Trading[signal.Side].SymbolTrend, out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            symbolInterval.SignalList.Remove(signal);
            return false;
        }

        // Additional INTERSECT filter on the secondary market trend (lower-timeframe scope).
        // Allows catching divergences such as Primary +100 / Secondary -63 where the lower
        // timeframe has already rolled over.
        if (!PositionTools.ValidSymbolTrendConditions(signal.Symbol, TrendType.Secondary, TradingConfig.Trading[signal.Side].SymbolTrendSecondary, out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            symbolInterval.SignalList.Remove(signal);
            return false;
        }

        // The market RSI band in which this side does not step in (reads every coin of the
        // quote, cached per minute, so after the cheap checks above)
        if (!PositionTools.ValidMarketRsiConditions(signal.Symbol, LastCandle1mCloseTime, TradingConfig.Trading[signal.Side], out reaction))
        {
            if (TradingConfig.Trading[signal.Side].MarketRsiLog)
                GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            symbolInterval.SignalList.Remove(signal);
            return false;
        }

        // The entry filters of the market-regime study, same rule as the analyzer
        if (!EntryFilters.Valid(signal.Symbol, signal.Side, LastCandle1mCloseTime, TradingConfig.Trading[signal.Side], out reaction))
        {
            GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            symbolInterval.SignalList.Remove(signal);
            return false;
        }

        // The market states in which this side steps in (reads every coin of the quote,
        // cached per hour)
        if (!PositionTools.ValidMarketStateConditions(signal.Symbol, LastCandle1mCloseTime, TradingConfig.Trading[signal.Side], out reaction))
        {
            if (TradingConfig.Trading[signal.Side].MarketStateLog)
                GlobalData.AddTextToLogTab(text + " " + reaction + " (removed)");
            symbolInterval.SignalList.Remove(signal);
            return false;
        }

        // Alleen deze 2 ondersteunen we op dit moment (bool CanTrade introduceren ofzo)
        // Voorlopig alleen traden op Bybit Spot en Perpetual (alleen daar kan ik het testen)
        if (!GlobalData.ActiveExchange!.IsSupported)
        {
            GlobalData.AddTextToLogTab(text + $" trader not supported on {GlobalData.ActiveExchange.Name} (removed)");
            Symbol.ClearSignals();
            return true;
        }


        // Locking omdat het aantal posities over de slot limits kunnen gaan
        // (er zijn x threads tegelijk met deze code aan de gang)
        await Semaphore.WaitAsync();
        try
        {
            // We willen 1 slot per symbol en x slots voor de long en shorts
            if (!SymbolTools.CheckAvailableSlots(GlobalData.ActiveExchange, Symbol, signal.Side, out reaction, parallel))
            {
                GlobalData.AddTextToLogTab($"{text} {reaction} (removed)");
                Symbol.ClearSignals();
                return true;
            }

            // At most this many new positions on this side within an hour
            SettingsCompiled sideSettings = TradingConfig.Trading[signal.Side];
            if (sideSettings.EntryLimitActive
                && EntryFilters.EntriesInLastHour(signal.Side, LastCandle1mCloseTimeDate) >= sideSettings.EntryLimitMaxPerHour)
            {
                GlobalData.AddTextToLogTab($"{text} already {sideSettings.EntryLimitMaxPerHour} new {signal.Side} positions within the hour (removed)");
                Symbol.ClearSignals();
                return true;
            }


            // GetSymbolData available assets from the exchange (as late as possible because of webcall)
            var resultFetchAssets = AssetTools.FetchAssets(GlobalData.ActiveExchange, true);
            if (!resultFetchAssets.success)
            {
                GlobalData.AddTextToLogTab($"{text} {resultFetchAssets.reaction}");
                Symbol.ClearSignals();
                return true;
            }

            // Enough stuff to take position? + entryAmount
            // reserveForDca: a new position commits the entry and every DCA level
            // behind it, because those are all placed as soon as the entry fills.
            var resultAvailableAssets = AssetTools.CheckAvailableAssets(GlobalData.ActiveExchange, Symbol, reserveForDca: true, risk: RiskSizing.Input.From(signal));
            if (!resultAvailableAssets.success)
            {
                GlobalData.AddTextToLogTab($"{text} {resultAvailableAssets.reaction}");
                Symbol.ClearSignals();
                return true;
            }
            var info = resultAvailableAssets.info; // short alias
            decimal entryQuote = resultAvailableAssets.entryQuoteAsset;

            // Check the assets, the symbol limits..

            // Bepaal het entry bedrag. Strategies that supplied an explicit entry
            // price (OverrideSignalPrice → signal.SignalPrice, e.g. vbs's band,
            // CHoCH/BOS break) enter at that level; otherwise at the current market price.
            decimal entryPrice = (signal.EntryPriceOverridden && signal.SignalPrice > 0
                ? signal.SignalPrice
                : Symbol.LastPrice!.Value).ClampPrice(signal.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);
            decimal entryBase = entryQuote / entryPrice;
            entryBase = entryBase.Clamp(Symbol.QuantityMinimum, Symbol.QuantityMaximum, Symbol.QuantityTickSize);
            entryBase = TradeTools.CorrectEntryQuantityIfWayLess(Symbol, entryQuote, entryBase, entryPrice);

            // Its rounded towards zero
            if (entryBase <= 0)
            {
                GlobalData.AddTextToLogTab(text + $" because of minimum quantity {Symbol.QuantityMinimum} and entry value {entryQuote} the buy is not possible");
                Symbol.ClearSignals();
                return true;
            }

            // Below the minimum allowed value. Weighed on the quantity that is
            // actually going to be ordered and not on the amount that was meant to be
            // staked: the clamp above puts the quantity on the size grid, so a stake of
            // 12 on a symbol whose tick is a whole coin at a price of 9 leaves an order
            // worth 9 - which the exchange refuses while the stake itself was over the
            // minimum.
            //
            // This replaces a comparison against QuantityMinimum that stood here until
            // 31-08-2026. It caught the same case on most symbols by accident, because a
            // quantity that lands on the very first step of the grid is nearly always
            // worth less than the minimum order value anyway. Nearly: on a symbol where
            // one tick is already worth more than that minimum it refused a perfectly
            // legitimate order of exactly one tick. On HyperLiquid that is XAUT0, whose
            // tick of 0.01 is worth 44.62 against a minimum order value of 10, and TSLA
            // at 15.80.
            decimal entryValue = entryBase * entryPrice;
            if (Symbol.QuoteValueMinimum > 0 && entryValue < Symbol.QuoteValueMinimum)
            {
                GlobalData.AddTextToLogTab(text + $" because of minimum value {entryValue} < {Symbol.QuoteValueMinimum} the buy is not possible (too little)");
                Symbol.ClearSignals();
                return true;
            }

            // And the same question for every other order this position is going
            // to place: the DCA levels behind the entry and the exit orders that
            // have to get us back out again. All of it is decided here, because
            // the entry is the only moment at which refusing costs nothing.
            //
            // Before 31-08-2026 this was half answered afterwards, by the closing
            // check in TradeTools.CalculatePositionResultsViaOrders: it weighed
            // the remaining quantity against the minimum order value and closed
            // the position when it fell short. That reading cannot tell an entry
            // that was too small to begin with from a genuine unsellable
            // remainder, and on ZECUSDC.PERP it wrote off a whole position - 0.01
            // ZEC bought for 8.16 against a minimum order value of 10 - as a
            // total loss while every coin was still held. Straightening things
            // out afterwards is not the place to decide whether we should have
            // entered at all.
            if (!TradeTools.CheckOrderSetAgainstSymbolLimits(Symbol, signal.Side,
                entryPrice, entryBase, signal.SlPercentage, out string limitReason, DcaLadder.Parse(signal.DcaLevels), signal.Strategy,
                signal.BollingerBandsPercentage))
            {
                GlobalData.AddTextToLogTab(text + $" because {limitReason} the position is not opened");
                Symbol.ClearSignals();
                return true;
            }

            // Enough money for the entry AND all of its DCA levels, weighed on
            // the entry value that is really going to be ordered. The check up in
            // CheckAvailableAssets asked this on the amount that was MEANT to be
            // staked, and putting the quantity onto the size grid has moved that
            // number since - in both directions.
            if (!AssetTools.CheckAssetsCoverEntryAndDca(GlobalData.ActiveExchange, Symbol,
                entryValue, out string assetReason))
            {
                GlobalData.AddTextToLogTab(text + $" not enough cash available {assetReason}");
                Symbol.ClearSignals();
                return true;
            }

            if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.RealTrading && GlobalData.ActiveExchange.TradingType == CryptoTradingType.Spot)
            {
                if (info.QuoteFree == 0 || entryBase * entryPrice > info.QuoteTotal)
                {
                    GlobalData.AddTextToLogTab($"{text} not enough assets available for trade entry {entryBase * entryPrice} > {info.QuoteTotal})");
                    Symbol.ClearSignals();
                    return true;
                }
            }


            // How the entry amount came about, once per position
            if (Symbol.QuoteData!.RiskPercentage > 0 && GlobalData.Settings.Trading.UseAssetManagement)
            {
                RiskSizing.EntryAmount(Symbol, GlobalData.ActiveExchange, RiskSizing.Input.From(signal), out string riskText);
                GlobalData.AddTextToLogTab($"{text} {riskText}");
            }

            // Create position + entry part
            position = PositionTools.CreatePosition(Symbol, signal.Strategy, signal.Side,
                signal.EventText, symbolInterval, LastCandle1mCloseTimeDate);
            PositionTools.AddSignalProperties(position, signal);
            // Held back from the free balance until the entry order is on the book,
            // so a position created on another symbol in the meantime cannot spend it
            position.PlannedEntryAmount = entryValue;
            InsertRow(position);
            PositionTools.AddPosition(position);
            EntryFilters.RecordEntry(signal.Side, LastCandle1mCloseTimeDate);
            PositionTools.ExtendPosition(Database, position, CryptoPartPurpose.Entry,
                signal.Interval, signal.Strategy, entryPrice, LastCandle1mCloseTimeDate);

            // The signal is used up now that it has a position (04-12-2026). Left in the list it was
            // judged again on every close of its interval until it expired, and while the entry was
            // still waiting that meant replacing its own position: run 2528 cancelled 4.018 15m
            // positions only to reopen them on the same signal and price, so a 15m entry stayed on
            // the book for up to 76 minutes instead of 46, and Altrady got a close and a new open
            // each time. A newer signal still replaces a waiting entry; only this one is done.
            SignalUsedUp(symbolInterval, signal);

            // Off-by-one diagnostic: compare the entry candle to the signal's trigger
            // candle. delayCandles == 1 means we entered at the trigger candle's close
            // (= next candle open, on time); == 2 means one candle too late.
            if (TraderTrace.TimingEnabled(Symbol))
            {
                double delayCandles = signal.Interval.Duration > 0
                    ? (LastCandle1mCloseTimeDate - signal.OpenDate).TotalMinutes / signal.Interval.Duration
                    : 0;
                TraderTrace.Timing(Symbol,
                    $"entry  {Symbol.Name} {signal.Interval.Name} {signal.Side} {signal.Strategy} " +
                    $"trigger.open={signal.OpenDate:yyyy-MM-dd HH:mm} trigger.close={signal.CloseDate:HH:mm} " +
                    $"entry={LastCandle1mCloseTimeDate:HH:mm} clock={GlobalData.Clock.UtcNow:HH:mm} " +
                    $"entryPrice={entryPrice} delayCandles={delayCandles:0.##}");
            }
        }
        finally
        {
            Semaphore.Release();
        }

        // Send the created position to the ViewModel
        GlobalData.SendMvvmMessage(new PositionIsCreatedMessage(position!));
        GlobalData.PositionCreated?.Invoke(position!);
        GlobalData.PositionChanged?.Invoke(position!, CryptoPositionEvent.New, null, null);
        return true;
    }


    /// <summary>
    /// Takes the signal that just opened a position out of its interval's list, and nothing else:
    /// the signals of other intervals, and any other signal in the same list, stay to be judged.
    /// </summary>
    internal static void SignalUsedUp(CryptoSymbolInterval symbolInterval, CryptoSignal signal)
    {
        symbolInterval.SignalList.Remove(signal);
    }


    /// <summary>
    /// A signal of a strategy with parallel positions (StrategyRegistration.ParallelPositions). Such
    /// a signal never adds to a position that is already open: it opens a position of its own next
    /// to the ones the strategy holds on this coin, with its own entry, DCA's and take profit. The
    /// strategy decides in its signal whether another position is wanted; this only guards what the
    /// trader cannot leave to it. Same return value as <see cref="OpenNewPositionAsync"/>.
    /// </summary>
    private async Task<bool> TryOpenParallelPositionAsync(CryptoSignal signal, CryptoSymbolInterval symbolInterval, string text)
    {
        // The exchange's own order routes carry no position id, so several positions on one coin cannot
        // be told apart there. Altrady can (its signal bot setting "Positions per market", a close
        // addresses one position by signal_id, see AltradyWebhook.BuildClosePayload), so since
        // 24-10-2026 only real trading is refused; that used to be everything but paper trading.
        if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.RealTrading)
        {
            GlobalData.AddTextToLogTab($"{text} {signal.Strategy} holds parallel positions, which is not possible with real trading (removed)");
            Symbol.ClearSignals();
            return true;
        }

        // Never next to a position of an ordinary strategy on the same coin
        if (PositionTools.HasPosition(GlobalData.ActiveExchange!, Symbol) != null)
        {
            GlobalData.AddTextToLogTab($"{text} {signal.Strategy} not next to the open position of another strategy (removed)");
            symbolInterval.SignalList.Remove(signal);
            return false;
        }

        bool stop = await OpenNewPositionAsync(signal, symbolInterval, text, true);

        // The signal is used up once it has been judged. An ordinary strategy can leave it in the
        // list, because its next candle finds the position under the symbol name and goes the DCA
        // way; here nothing does, so a signal left behind opened a position of its own on every
        // candle until it expired (run 593: five positions on the same gap top within five minutes).
        // The strategy signals again on the next candle if it still wants an entry.
        symbolInterval.SignalList.Remove(signal);
        return stop;
    }


    /// <summary>
    /// The price of a limit entry: the signal price, moved EntryLimitOffsetPercentage in the adverse
    /// direction (lower for a long, higher for a short) so the order waits for a pullback.
    /// </summary>
    internal static decimal LimitEntryPrice(CryptoTradeSide side, decimal signalPrice, decimal offsetPercentage)
    {
        if (offsetPercentage <= 0 || offsetPercentage >= 100)
            return signalPrice;
        return PricePlacement.Adverse(side, signalPrice, offsetPercentage);
    }


    private decimal CorrectBuyOrDcaPrice(CryptoPosition position, decimal price)
    {
        if (position.Side == CryptoTradeSide.Long)
        {
            // Corrected on the close of the candle. The open is deliberately not used: on a green
            // candle it sits far below the market, which pushes the order much further away than
            // the one tick needed to keep a limit order from filling straight away.
            // Equal counts as too high: the signal price is usually the close of the signal candle,
            // so leaving it alone on equality puts the order right ON the market and it fills at once.
            decimal x = LastCandle1m.Close;
            if (x <= price)
                price = x - position.Symbol.PriceTickSize;

            // Gecorrigeerd op de laatst bekende prijs
            if (position.Symbol.LastPrice.HasValue)
            {
                x = (decimal)position.Symbol.LastPrice;
                if (x <= price)
                    price = x - position.Symbol.PriceTickSize;
            }
        }
        else
        {
            // Corrected on the close of the candle, see the long side above.
            decimal x = LastCandle1m.Close;
            if (x >= price)
                price = x + position.Symbol.PriceTickSize;

            // Gecorrigeerd op de laatst bekende prijs
            if (position.Symbol.LastPrice.HasValue)
            {
                x = (decimal)position.Symbol.LastPrice;
                if (x >= price)
                    price = x + position.Symbol.PriceTickSize;
            }
        }

        return price;
    }



    /// <summary>
    /// Absolute TP price for one level's profit distance (%), anchored on
    /// position.TpGridBreakEvenPrice (Entry+Dca fills only, fee-corrected) - NOT on
    /// position.BreakEvenPrice, which also shifts every time a sibling TP level fills (it banks the
    /// realized profit into Returned and shrinks Quantity), causing every still-open TP level to be
    /// repriced and re-placed. TpGridBreakEvenPrice does shift on a new DCA fill, same as
    /// GetMissingFixedPercentageDcaPrices below already assumes.
    /// multiplier = +1 long / -1 short, so the TP sits above for a long, below for a short.
    /// </summary>
    private decimal CalculateTpPrice(CryptoPosition position, decimal percentage)
    {
        int multiplier = position.Side == CryptoTradeSide.Long ? +1 : -1;

        // Past its deadline the profit target is abandoned and the position leaves at whatever the
        // market offers. Aiming one tick THROUGH the last price rather than at it is what makes
        // this an exit instead of another target: an order sitting exactly at the last close only
        // fills if price comes back to it, which for the positions this rule is meant to catch -
        // the ones that walked away and did not return - is precisely what will not happen.
        // A strategy that asked for the exit (ExitRequested) takes the very same door.
        if (IsPastMaxDuration(position) || position.ExitRequested)
        {
            decimal tick = Symbol.PriceTickSize;
            decimal exit = LastCandle1m.Close - (multiplier * tick);
            return exit.ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);
        }

        decimal breakEven = position.TpGridBreakEvenPrice;
        // Through PricePlacement since 26-09-2026 (open point 27): a short's target used to be
        // breakEven * (1 - p), which is further away in log terms than the long's breakEven * (1 + p).
        //decimal price = PricePlacement.Favorable(position.Side, breakEven, percentage);
        // Placed the way Altrady places a take profit since 24-10-2026: a short's target is
        // breakEven / (1 + p), see PricePlacement.TakeProfit.
        decimal price = PricePlacement.TakeProfit(position.Side, breakEven, percentage);
        return price.ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);
    }


    /// <summary>
    /// Whether this position has been open longer than Trading.MaxPositionDurationDays allows.
    /// Zero (the default) switches the rule off entirely.
    /// <para>
    /// Static and taking the clock reading as an argument because two callers need the same answer
    /// from different places: the pricing above, and CandleCanMovePosition - the gate that decides
    /// whether a candle is worth looking at. Without the gate agreeing, a position whose deadline
    /// passes on a quiet candle is skipped and never leaves.
    /// </para>
    /// </summary>
    internal static bool IsPastMaxDuration(CryptoPosition position, DateTime now)
    {
        decimal days = GlobalData.Settings.Trading.MaxPositionDurationDays;
        if (days <= 0)
            return false;
        return now >= position.CreateTime.AddDays((double)days);
    }


    private bool IsPastMaxDuration(CryptoPosition position)
        => IsPastMaxDuration(position, LastCandle1mCloseTimeDate);


    /// <summary>
    /// Whether a position has to be handled on this candle even though the candle reaches none of
    /// its trigger prices: its maximum duration ran out, the Keltner/PSAR profit lock is due to step,
    /// or the strategy asked for the exit. Used by the trigger-price skip in NewCandleArrivedAsync,
    /// the third gate between a candle and a repriced order next to CandleCanMovePosition and
    /// ShouldRunHandlePosition.
    /// </summary>
    internal static bool NeedsAttentionRegardlessOfPrice(CryptoPosition position, CandleTime closeTime)
        => IsPastMaxDuration(position, closeTime.ToDateTime())
        || KeltnerPsarStepDue(position, closeTime)
        || position.ExitRequested
        || IsEntryWithdrawn(position);


    /// <summary>
    /// The strategy withdrew the standing entry and the position is still waiting. The flag means
    /// nothing any more once the entry filled: what is withdrawn is the order on the book, not the
    /// trade (see CheckEntryWithdrawal, which also clears it).
    /// </summary>
    internal static bool IsEntryWithdrawn(CryptoPosition position)
        => position.EntryWithdrawn && position.Status == CryptoPositionStatus.Waiting;


    /// <summary>
    /// Whether the entry of a waiting position may already have filled, in full or in part, while
    /// the position still says Waiting. A fill takes a while to become a trade here: live, the order
    /// update is handled ten seconds later (TradeHandler, DelayUntil), a real exchange reports it
    /// seconds after the fact, and a large order can fill in several steps. Withdrawing or cancelling
    /// the entry in that window acts on an order that may be a trade by now: ETHEUR on 25-10-2026
    /// 06:40 was "withdrawn" a millisecond after its paper fill and ten seconds before that fill was
    /// booked. Any one of these is enough:
    /// <list type="bullet">
    /// <item>an entry order is no longer New (partly filled, or filled but not booked yet);</item>
    /// <item>the order list holds a fill of an entry order;</item>
    /// <item>an order update of the position is still being handled (DelayUntil; not in the emulator,
    /// which handles a fill on the spot, the same exception ThreadCheckPosition makes);</item>
    /// <item>with real trading only, the candle reached the order: the exchange decides whether a
    /// touch fills and tells us later. A paper fill is decided here on the candle, and is in the
    /// order list by now when it happened.</item>
    /// </list>
    /// A yes is never final: the question comes back on the next candle.
    /// </summary>
    internal static bool EntryMayHaveFilled(CryptoPosition position, CryptoCandle candle, DateTime now)
    {
        if (!GlobalData.IsEmulatorMode && position.DelayUntil.HasValue && position.DelayUntil.Value >= now)
            return true;

        bool realTrading = GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.RealTrading;
        bool isLong = position.Side == CryptoTradeSide.Long;
        CryptoOrderSide entryOrderSide = position.GetEntryOrderSide();
        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            if (part.Purpose != CryptoPartPurpose.Entry)
                continue;

            foreach (CryptoPositionStep step in part.StepList.Values.ToList())
            {
                if (step.Side != entryOrderSide)
                    continue;

                if (step.Status == CryptoOrderStatus.PartiallyFilled || step.Status.IsFilled() || step.QuantityFilled > 0)
                    return true;

                // Only a fill counts: an earlier entry order that was cancelled can be in the list as well
                CryptoOrder? order = step.OrderId == null ? null : position.OrderList.Find(step.OrderId);
                if (order != null && (order.Status == CryptoOrderStatus.PartiallyFilled || order.Status.IsFilled() || order.QuantityFilled > 0))
                    return true;

                // A limit order fills at its price or better, a market order at once (an entry is
                // never a stop order, HandleEntryPart refuses those)
                if (realTrading && step.Status == CryptoOrderStatus.New
                    && (step.OrderType == CryptoOrderType.Market
                     || (step.OrderType == CryptoOrderType.Limit && (isLong ? candle.Low <= step.Price : candle.High >= step.Price))))
                    return true;
            }
        }
        return false;
    }


    /// <summary>
    /// Asks the strategy that opened the position whether it wants out (SignalCreateBase.IsExitSignal),
    /// on the close of a candle of the position's own interval. A yes sets ExitRequested, after which
    /// CalculateTpPrice aims the take profit through the last price and both candle gates let the
    /// position through; a waiting entry is cancelled instead.
    /// <para>
    /// Only strategies that declare HasExitSignal are asked, and the flag is never cleared here: a
    /// position on its way out stays on its way out. Runs BEFORE the trigger-price skip in
    /// NewCandleArrivedAsync, because that skip is exactly what would otherwise hide the exit - the
    /// cross back happens on candles that reach no trigger price.
    /// </para>
    /// </summary>
    private void CheckStrategyExit(CryptoPosition position)
    {
        if (position.ExitRequested || position.CloseTime.HasValue)
            return;
        if (position.Status != CryptoPositionStatus.Waiting && position.Status != CryptoPositionStatus.Trading)
            return;

        CryptoInterval? interval = position.Interval;
        if (interval == null || position.Strategy == null)
            return;

        // Only on the close of a candle of the position's interval, the rhythm the entry was made in.
        if (LastCandle1mCloseTime % interval.Duration != 0)
            return;

        SignalCreateBase? algorithm = RegisterAlgorithms.GetAlgorithm(position.Side, position.Strategy);
        if (algorithm == null || !algorithm.HasExitSignal)
            return;

        // The candle that just closed on that interval, with its indicators.
        CandleTime openTime = LastCandle1mCloseTime - interval.Duration;
        var result = IndicatorEngine.CalculateIndicatorsForInterval(Symbol, interval, openTime, interval.IntervalPeriod);
        if (!result.success || result.candle == null)
            return;

        algorithm.Symbol = Symbol;
        algorithm.Interval = interval;
        algorithm.SymbolInterval = Symbol.GetSymbolInterval(interval.IntervalPeriod);
        algorithm.CandleLast = result.candle;

        if (!algorithm.IndicatorsOkay(result.candle) || !algorithm.IsExitSignal())
            return;

        position.ExitRequested = true;
        position.ForceCheckPosition = true;
        GlobalData.AddTextToLogTab($"{Symbol.Name} {position.SideText} position {position.Id} exit requested by {position.Strategy}: {algorithm.ExtraText}");
    }

    /// <summary>
    /// Asks the strategy of an open position whether its take profit moves
    /// (SignalCreateBase.HasMovingTakeProfit), on the close of a candle of the position's own
    /// interval. The new level is stored as the position's TpPercentage, measured from
    /// TpGridBreakEvenPrice like every take profit, and the position is forced through the gates so
    /// HandlePosition replaces the order on this same candle (after the fills of this candle, which
    /// the old order stood through). The new order works from the next candle on.
    /// </summary>
    // internal (was private) since 08-12-2026: the scenario tests replay a position minute by minute
    // and call it on the same closes PrepareCandleAsync does
    internal void CheckStrategyTakeProfit(CryptoPosition position)
    {
        if (position.ExitRequested || position.CloseTime.HasValue)
            return;
        if (position.Status != CryptoPositionStatus.Trading || position.Quantity <= 0)
            return;

        CryptoInterval? interval = position.Interval;
        if (interval == null || position.Strategy == null)
            return;

        // Only on the close of a candle of the position's interval, the rhythm the entry was made in.
        if (LastCandle1mCloseTime % interval.Duration != 0)
            return;

        SignalCreateBase? algorithm = RegisterAlgorithms.GetAlgorithm(position.Side, position.Strategy);
        if (algorithm == null || !algorithm.HasMovingTakeProfit)
            return;
        position.TakeProfitMoves = true;

        decimal breakEvenPrice = position.TpGridBreakEvenPrice;
        if (breakEvenPrice <= 0)
            return;

        // The candle that just closed on that interval, with its indicators.
        CandleTime openTime = LastCandle1mCloseTime - interval.Duration;
        var result = IndicatorEngine.CalculateIndicatorsForInterval(Symbol, interval, openTime, interval.IntervalPeriod);
        if (!result.success || result.candle == null)
            return;

        algorithm.Symbol = Symbol;
        algorithm.Interval = interval;
        algorithm.SymbolInterval = Symbol.GetSymbolInterval(interval.IntervalPeriod);
        algorithm.CandleLast = result.candle;

        if (!algorithm.IndicatorsOkay(result.candle))
            return;
        decimal? percentage = algorithm.MovingTakeProfitPercentage(breakEvenPrice);
        if (percentage == null || percentage <= 0 || percentage == position.TpPercentage)
            return;

        decimal? oldPercentage = position.TpPercentage;
        position.TpPercentage = percentage;
        position.ForceCheckPosition = true;
        if (ScannerLog.Logger.IsTraceEnabled)
            ScannerLog.Logger.Trace($"{Symbol.Name} {position.SideText} position {position.Id} take profit moves from {oldPercentage:N2}% to {percentage:N2}% (break-even {breakEvenPrice.ToString0()})");
    }

    /// <summary>
    /// Asks the strategy of a WAITING position with a standing entry (StrategyRegistration.StandingEntry)
    /// whether the entry order may stay on the book (SignalCreateBase.WithdrawEntry), on the close of
    /// a candle of the position's own interval. A no sets EntryWithdrawn, after which
    /// CancelOrdersIfClosedOrTimeoutOrReposition cancels the order and closes the position as a timeout.
    /// Not while the order may have filled already (EntryMayHaveFilled): the question then waits
    /// for the next candle, and by then the fill is a trade or it did not happen.
    /// </summary>
    private void CheckEntryWithdrawal(CryptoPosition position)
    {
        // The entry filled after all (before the cancel got there, or while the fill was on its way):
        // a trade is not the strategy's to withdraw, and a flag left standing would keep forcing the
        // position through the candle gates for the rest of its life
        if (position.EntryWithdrawn && position.Status != CryptoPositionStatus.Waiting)
            position.EntryWithdrawn = false;

        if (position.EntryWithdrawn || position.ExitRequested || position.CloseTime.HasValue)
            return;
        if (position.Status != CryptoPositionStatus.Waiting || !RegisterAlgorithms.HasStandingEntry(position.Strategy))
            return;

        CryptoInterval? interval = position.Interval;
        if (interval == null)
            return;

        // Only on the close of a candle of the position's interval, the rhythm the entry was made in.
        if (LastCandle1mCloseTime % interval.Duration != 0)
            return;

        SignalCreateBase? algorithm = RegisterAlgorithms.GetAlgorithm(position.Side, position.Strategy);
        if (algorithm == null)
            return;

        // The candle that just closed on that interval, with its indicators.
        CandleTime openTime = LastCandle1mCloseTime - interval.Duration;
        var result = IndicatorEngine.CalculateIndicatorsForInterval(Symbol, interval, openTime, interval.IntervalPeriod);
        if (!result.success || result.candle == null)
            return;

        algorithm.Symbol = Symbol;
        algorithm.Interval = interval;
        algorithm.SymbolInterval = Symbol.GetSymbolInterval(interval.IntervalPeriod);
        algorithm.CandleLast = result.candle;

        if (!algorithm.WithdrawEntry(position))
            return;

        // Asked after the strategy on purpose: the common answer is "stays", and that needs no check
        if (EntryMayHaveFilled(position, LastCandle1m, GlobalData.Clock.UtcNow))
        {
            ScannerLog.Logger.Trace($"{Symbol.Name} {position.SideText} position {position.Id} entry withdrawal postponed, the order may have filled: {algorithm.ExtraText}");
            return;
        }

        position.EntryWithdrawn = true;
        position.ForceCheckPosition = true;
        GlobalData.AddTextToLogTab($"{Symbol.Name} {position.SideText} position {position.Id} entry withdrawn by {position.Strategy}: {algorithm.ExtraText}");
    }


    /// <summary>
    /// Closes the position when the whole market of the quote moved Trading.{Side}.MarketExit
    /// percent against it since the entry (see MarketMove). Asked once per whole hour, the rhythm
    /// the market move is measured in, and only for a filled position. Uses the same door as the
    /// strategy exit: ExitRequested makes CalculateTpPrice aim through the last price, and the
    /// scanner's own close sends the close signal to Altrady.
    /// </summary>
    private void CheckMarketExit(CryptoPosition position)
    {
        if (position.ExitRequested || position.CloseTime.HasValue || position.Status != CryptoPositionStatus.Trading)
            return;

        SettingsCompiled settings = TradingConfig.Trading[position.Side];
        if (!settings.MarketExitActive || Symbol.QuoteData == null)
            return;

        // Once per whole hour
        if (LastCandle1mCloseTime % 60 != 0)
            return;

        CandleTime entryTime = CandleTime.AlignFromDateTime(position.CreateTime, 1);
        double? move = settings.MarketExitUseBtc
            ? MarketMove.BtcSince(Symbol.QuoteData, entryTime, LastCandle1mCloseTime)
            : MarketMove.Since(Symbol.QuoteData, entryTime, LastCandle1mCloseTime);
        if (!move.HasValue || !MarketExitDue(position.Side, move.Value, settings.MarketExitPercentage))
            return;

        position.ExitRequested = true;
        position.ForceCheckPosition = true;
        GlobalData.AddTextToLogTab($"{Symbol.Name} {position.SideText} position {position.Id} exit requested: " +
            $"{(settings.MarketExitUseBtc ? "BTC" : "the market")} moved {move.Value:N2}% since the entry, {settings.MarketExitPercentage.ToString0("N1")}% against the position is the limit");
    }


    /// <summary>
    /// Has the market moved <paramref name="percentage"/> or more against a position on
    /// <paramref name="side"/>? A long is against a falling market, a short against a rising one.
    /// </summary>
    internal static bool MarketExitDue(CryptoTradeSide side, double marketMove, decimal percentage)
        => percentage > 0 && MarketMove.ForSide(marketMove, side) <= -(double)percentage;


    /// <summary>
    /// Closes a position that has been open for Trading.ProfitExitAfterHours as soon as a candle closes
    /// at a profit (see <see cref="ProfitExitDue"/>). Uses the same door as the market exit:
    /// ExitRequested makes CalculateTpPrice aim through the last price, and the scanner's own close
    /// sends the close signal to Altrady, which has no such rule of its own.
    /// <para>
    /// Asked on every candle AFTER its fills, unlike the market exit: a candle that runs through the take
    /// profit closes the position there, and a request made before that fill would mark it as a close at the
    /// market, for which a close signal goes to Altrady as well (ThreadCheckFinishedPosition.ClosedOnTakeProfit).
    /// </para>
    /// </summary>
    private void CheckProfitExit(CryptoPosition position)
    {
        if (position.ExitRequested || position.CloseTime.HasValue || position.Status != CryptoPositionStatus.Trading)
            return;
        if (!ProfitExitDue(position, LastCandle1m.Close, LastCandle1mCloseTimeDate))
            return;

        position.ExitRequested = true;
        position.ForceCheckPosition = true;
        GlobalData.AddTextToLogTab($"{Symbol.Name} {position.SideText} position {position.Id} exit requested: " +
            $"open for more than {GlobalData.Settings.Trading.ProfitExitAfterHours.ToString0("N1")} hours and the close {LastCandle1m.Close.ToString0()} " +
            $"is {GlobalData.Settings.Trading.ProfitExitPercentage.ToString0("N2")}% or more beyond the break-even price {position.TpGridBreakEvenPrice.ToString0()}");
    }


    /// <summary>
    /// Has the position been open for Trading.ProfitExitAfterHours and did the candle close
    /// Trading.ProfitExitPercentage or more at the profitable side of break-even?
    /// <para>
    /// Measured from TpGridBreakEvenPrice and not from BreakEvenPrice: the latter drops (for a long)
    /// with every partial take profit, so the rest would leave below the level that was asked for.
    /// A take profit that is already trailing is left alone: that position reached its target and its
    /// stop follows the price.
    /// </para>
    /// </summary>
    internal static bool ProfitExitDue(CryptoPosition position, decimal close, DateTime now)
    {
        SettingsTrading trading = GlobalData.Settings.Trading;
        if (trading.ProfitExitAfterHours <= 0 || position.TpGridBreakEvenPrice <= 0)
            return false;
        if (now < position.CreateTime.AddHours((double)trading.ProfitExitAfterHours))
            return false;
        if (trading.TakeProfitTrailPercentage > 0 && position.TakeProfitTrailStopPrice > 0)
            return false;

        decimal level = PricePlacement.Favorable(position.Side, position.TpGridBreakEvenPrice, Math.Max(0m, trading.ProfitExitPercentage));
        return position.Side == CryptoTradeSide.Long ? close >= level : close <= level;
    }


    /// <summary>
    /// Has the position moved far enough into profit to arm the profit lock? The whole candle has to
    /// be past the trigger, not just the wick that reached it: for a long the lowest point of the
    /// OHLC (the low) has to sit above the trigger price, for a short the highest point (the high)
    /// has to sit below it. A candle that only spikes through the trigger and pulls back leaves the
    /// stop loss where it was.
    /// </summary>
    internal static bool ProfitLockArmed(CryptoTradeSide side, decimal breakEvenPrice,
        decimal triggerPercentage, decimal candleLow, decimal candleHigh, out decimal profitPercentage)
    {
        profitPercentage = 0;
        if (breakEvenPrice <= 0)
            return false;

        int multiplier = side == CryptoTradeSide.Long ? +1 : -1;
        decimal favorable = side == CryptoTradeSide.Long ? candleLow : candleHigh;
        profitPercentage = multiplier * (favorable - breakEvenPrice) / breakEvenPrice * 100m;
        return profitPercentage >= triggerPercentage;
    }


    /// <summary>
    /// Whether the price REACHED the trigger this candle (the high for a long, the low for a short),
    /// measured from <paramref name="anchor"/>: how Altrady starts its Follow price trailing stop.
    /// </summary>
    internal static bool ProfitLockReached(CryptoTradeSide side, decimal anchor,
        decimal triggerPercentage, decimal candleLow, decimal candleHigh, out decimal profitPercentage)
    {
        profitPercentage = 0;
        if (anchor <= 0)
            return false;

        int multiplier = side == CryptoTradeSide.Long ? +1 : -1;
        decimal best = side == CryptoTradeSide.Long ? candleHigh : candleLow;
        profitPercentage = multiplier * (best - anchor) / anchor * 100m;
        return profitPercentage >= triggerPercentage;
    }


    /// <summary>
    /// The plain average price of everything bought in (entry and DCA fills), without fees: the
    /// "average entry" Altrady measures its percentages from. 0 when nothing filled yet.
    /// </summary>
    internal static decimal AverageEntryPrice(CryptoPosition position)
    {
        CryptoOrderSide entrySide = position.GetEntryOrderSide();
        decimal value = 0, quantity = 0;
        foreach (CryptoPositionPart part in position.PartList.Values)
        {
            if (part.Purpose != CryptoPartPurpose.Entry && part.Purpose != CryptoPartPurpose.Dca)
                continue;
            foreach (CryptoPositionStep step in part.StepList.Values)
            {
                if (step.Side != entrySide || !step.Status.IsFilled() || step.QuantityFilled <= 0)
                    continue;
                value += step.AveragePrice * step.QuantityFilled;
                quantity += step.QuantityFilled;
            }
        }
        return quantity > 0 ? value / quantity : 0;
    }


    private static bool _unsupportedLockReported;


    private (decimal? stop, decimal? limit) CalculateSlPrices(CryptoPosition position)
    {
        // Manual override from the "Position remove stop loss" menu item: no stop/limit at all,
        // regardless of strategy or global settings, until the position is closed.
        if (position.StopLossDisabled)
            return (null, null);

        // Only paper-trade mode supports SL orders (real trading would need OCO, not yet implemented).
        if (GlobalData.Settings.Trading.TradeVia != CryptoTradeVia.PaperTrade && GlobalData.Settings.Trading.TradeVia != CryptoTradeVia.PaperTradingAndAltrady)
            return (null, null);

        // Find the most extreme DCA step price (lowest buy for long, highest sell for short)
        decimal? extremeDcaPrice = FindExtremeDcaPrice(position);

        var input = new StopLossCalculator.SlInput
        {
            Side = position.Side,
            SlPercentage = position.SlPercentage,
            EntryPrice = position.EntryPrice!.Value,
            ExtremeDcaPrice = extremeDcaPrice,
            // The global stop lies this far beyond the farthest DCA, measured from the entry like Altrady
            DeepestDcaPercentage = extremeDcaPrice.HasValue
                ? StopLossCalculator.DeepestDcaPercentage(TradeTools.EffectiveDcaList(position), position.SlPercentage) : null,
            // A strategy without a stop loss (StrategyRegistration.WithoutStopLoss) is not given the global one
            //GlobalStopLossPercentage = RegisterAlgorithms.HasNoStopLoss(position.Strategy) ? 0m : GlobalData.Settings.Trading.StopLossPercentage,
            GlobalStopLossPercentage = RegisterAlgorithms.HasNoStopLoss(position.Strategy) ? 0m : BandLevels.GlobalStopLossPercentage(GlobalData.Settings.Trading),
            //GlobalStopLossLimitPercentage = GlobalData.Settings.Trading.StopLossLimitPercentage,
        };
        var result = StopLossCalculator.Calculate(input);

        ScannerLog.Logger.Trace(
            $"PositionMonitor.CalculateSlPrices {position.Symbol.Name} {position.Side}: " +
            $"source={result.Source} (SlPct={position.SlPercentage}) " +
            $"stop={result.Stop} limit={result.Limit} " +
            //$"(StopPct={GlobalData.Settings.Trading.StopLossPercentage} LimitPct={GlobalData.Settings.Trading.StopLossLimitPercentage})");
            $"(StopPct={GlobalData.Settings.Trading.StopLossPercentage})");

        // Clamp to symbol tick/min/max
        decimal? stop = result.Stop?.ClampPrice(position.Side, position.Symbol.PriceMinimum, position.Symbol.PriceMaximum, position.Symbol.PriceTickSize);
        decimal? limit = result.Limit?.ClampPrice(position.Side, position.Symbol.PriceMinimum, position.Symbol.PriceMaximum, position.Symbol.PriceTickSize);

        // Profit lock: once the position has reached MoveSlToBreakEvenPercentage in profit (the
        // trigger) with a whole candle, move the SL up to protect the profit (sticky — the flag
        // never resets, so a later pullback cannot loosen it). Where the stop lands depends on
        // MoveSlToBreakEvenMethod: Fixed puts it at BE + MoveSlToBreakEvenSlPercentage and leaves
        // it there, TrailingPercentage keeps it MoveSlToBreakEvenTrailPercentage behind the best
        // price the position has seen.
        // Keeping the SL percentage below the trigger leaves room between the price and the stop;
        // equal percentages put the stop right where the trigger fired, which is what the setting
        // did when it was one value.
        // Open DCA orders are cancelled separately in CancelOrdersIfClosedOrTimeoutOrReposition
        // once the flag is set.
        // The two Altrady protections (BREAK_EVEN and FOLLOW_TAKE_PROFIT) are armed by a filled take
        // profit instead of a trigger percentage; they are handled in their own block below.
        if (GlobalData.Settings.Trading.MoveSlToBreakEven
            && ProfitLockCalculator.IsArmedByTakeProfit(GlobalData.Settings.Trading.MoveSlToBreakEvenMethod))
        {
            (stop, limit) = ApplyTakeProfitLock(position, stop, limit);
        }
        else if (GlobalData.Settings.Trading.MoveSlToBreakEven
            && !ProfitLockCalculator.IsSupportedByAltrady(GlobalData.Settings.Trading.MoveSlToBreakEvenMethod)
            && ProfitLockCalculator.UsesAltrady(GlobalData.Settings.Trading.TradeVia))
        {
            // Altrady does not know this method and keeps its initial stop; moving only our own stop
            // would let the two administrations drift apart (10-10-2026). Only without Altrady.
            if (!_unsupportedLockReported)
            {
                _unsupportedLockReported = true;
                GlobalData.AddTextToLogTab($"Profit lock {GlobalData.Settings.Trading.MoveSlToBreakEvenMethod} is not applied: " +
                    "Altrady does not support it, the stop stays where Altrady keeps it (choose trailing, break even after TP1 or follow take profit)");
            }
        }
        else if (GlobalData.Settings.Trading.MoveSlToBreakEven
            && position.BreakEvenPrice > 0)
        {
            int multiplier = position.Side == CryptoTradeSide.Long ? +1 : -1;
            decimal triggerPct = GlobalData.Settings.Trading.MoveSlToBreakEvenPercentage;
            decimal trailPct = GlobalData.Settings.Trading.MoveSlToBreakEvenTrailPercentage;
            bool trailing = GlobalData.Settings.Trading.MoveSlToBreakEvenMethod == CryptoProfitLockMethod.TrailingPercentage;
            // Never place the stop beyond the trigger level: that is at or through the price that
            // just armed the lock, so it would fill on the spot.
            decimal lockPct = Math.Min(GlobalData.Settings.Trading.MoveSlToBreakEvenSlPercentage, triggerPct);

            // The trailing method is Altrady's "Follow price" (the webhook hands it over as
            // trailing_percentage / trailing_distance), so it arms the way Altrady arms it: the trigger
            // is measured from the plain average entry price, and trailing starts as soon as the price
            // REACHES it. BreakEvenPrice drops after every partial take profit, so measured from there
            // the lock armed far too early (run 2661, BNB short of 02-02: in the minute TP1 filled,
            // where Altrady started 4 hours later). Changed 10-10-2026. The fixed and Keltner methods
            // have no Altrady counterpart and keep their own rule.
            bool armed;
            decimal profitPct;
            if (trailing)
                armed = ProfitLockReached(position.Side, AverageEntryPrice(position), triggerPct,
                    LastCandle1m.Low, LastCandle1m.High, out profitPct);
            else
                armed = ProfitLockArmed(position.Side, position.BreakEvenPrice, triggerPct,
                    LastCandle1m.Low, LastCandle1m.High, out profitPct);
            if (!position.SlMovedToBreakEven && armed)
            {
                position.SlMovedToBreakEven = true;
                string where = trailing ? $"trailing {trailPct:N2}% behind the price" : $"BE+{lockPct:N2}%";
                GlobalData.AddTextToLogTab($"{position.Symbol.Name} profit lock: SL moved to {where} (trigger {triggerPct:N2}%, profit reached {profitPct:N2}%)");
            }

            if (position.SlMovedToBreakEven)
            {
                decimal lockLevel;
                if (GlobalData.Settings.Trading.MoveSlToBreakEvenMethod == CryptoProfitLockMethod.TrailingKeltnerPsar
                    && position.Interval != null)
                {
                    // Keltner channel and parabolic SAR of the position interval (open point 48). The
                    // level only changes when a position-interval candle closes, so it is recomputed
                    // then (or when there is no level yet) and read back from TrailingStopPrice in
                    // between - which also carries it over a restart.
                    decimal floor = ProfitLockCalculator.FixedStop(position.Side, position.BreakEvenPrice, lockPct, lockPct);
                    if ((position.TrailingStopPrice <= 0 || LastCandle1mCloseTime % position.Interval.Duration == 0)
                        && TryKeltnerPsar(position.Interval, out CryptoCandle channelCandle, out decimal keltnerLower,
                            out decimal keltnerUpper, out decimal psar))
                    {
                        position.TrailingStopPrice = ProfitLockCalculator.KeltnerPsarStop(position.Side,
                            channelCandle.Low, channelCandle.High, keltnerLower, keltnerUpper, psar,
                            position.Symbol.PriceTickSize, floor, position.TrailingStopPrice);
                    }
                    lockLevel = position.TrailingStopPrice > 0 ? position.TrailingStopPrice : floor;
                }
                else if (trailing)
                {
                    // Follow the best price the position has seen - for the trail that IS the high
                    // (the low for a short), even though arming needs the whole candle. The ratchet
                    // sits in the calculator and the level in TrailingStopPrice, so neither a
                    // pullback nor a restart can hand back ground the position already gained.
                    decimal best = position.Side == CryptoTradeSide.Long ? LastCandle1m.High : LastCandle1m.Low;
                    position.TrailingStopPrice = ProfitLockCalculator.TrailingStop(
                        position.Side, best, trailPct, position.TrailingStopPrice);
                    lockLevel = position.TrailingStopPrice;
                }
                else
                    lockLevel = ProfitLockCalculator.FixedStop(position.Side, position.BreakEvenPrice, lockPct, lockPct);

                decimal lockStop = lockLevel
                    .ClampPrice(position.Side, position.Symbol.PriceMinimum, position.Symbol.PriceMaximum, position.Symbol.PriceTickSize);
                decimal lockLimit = ProfitLockCalculator.StopLimit(position.Side, lockStop)
                    .ClampPrice(position.Side, position.Symbol.PriceMinimum, position.Symbol.PriceMaximum, position.Symbol.PriceTickSize);

                // Tighten only: move the stop when there was none, or when the lock level is
                // tighter than the current stop (long: higher is tighter; short: lower is tighter).
                if (ProfitLockCalculator.Tightens(position.Side, lockStop, stop))
                {
                    stop = lockStop;
                    limit = lockLimit;
                }
            }
        }

        return (stop, limit);
    }


    /// <summary>
    /// The highest take profit level of the position that has completely filled AT ITS TARGET
    /// (1-based), 0 when none has.
    /// <para>
    /// The stop loss rides on the same order as every take profit level (Price is the target,
    /// StopPrice the stop), so a closed take profit part on its own says nothing: a stopped-out
    /// position closes those parts too. Counting that as "TP1 filled" moved the stop of the rest to
    /// break-even, above a price that had just fallen through the stop, and the paper fill then
    /// booked it at break-even - emulator runs 2277-2282 (07-10-2026) showed zero losing positions
    /// because of it. Only a fill closer to the target than to the stop counts.
    /// </para>
    /// </summary>
    internal static int HighestFilledTakeProfitLevel(CryptoPosition position)
    {
        // COUNTED, not read from the part number. The levels fill in order, so the number of take
        // profit parts that filled at their target is the highest level reached. The part number is
        // not the level: a position gets its take profit parts twice at the entry (one set of four
        // cancelled, then parts 5 to 8), so TP1 sat on part 5 and was read as "5 levels filled" -
        // which put the stop on TP4, far beyond the price, and the paper fill booked it there.
        // Measured 09-10-2026 on run 2508: all 2.491 positions had eight take profit parts, and
        // every position that reached TP1 closed its rest at the TP4 price.
        int filled = 0;
        CryptoOrderSide side = position.GetTakeProfitOrderSide();
        foreach (CryptoPositionPart part in position.PartList.Values)
        {
            if (part.Purpose != CryptoPartPurpose.TakeProfit || !part.CloseTime.HasValue)
                continue;

            CryptoPositionStep? step = PositionTools.FindPositionPartStep(part, side, true);
            if (step != null && IsFilledAtTarget(step))
                filled++;
        }
        return filled;
    }


    /// <summary>
    /// Whether a filled take profit step was filled by its target (Price) and not by the stop
    /// (StopPrice) that rides on the same order.
    /// </summary>
    internal static bool IsFilledAtTarget(CryptoPositionStep step)
    {
        if (step.AveragePrice <= 0)
            return false;
        if (!step.StopPrice.HasValue)
            return true;
        return Math.Abs(step.AveragePrice - step.Price) < Math.Abs(step.AveragePrice - step.StopPrice.Value);
    }


    /// <summary>
    /// The stop protections Altrady runs itself once a take profit has filled: BREAK_EVEN moves the
    /// stop to the entry after TP1, FOLLOW_TAKE_PROFIT also moves it to TP1 after TP2, to TP2 after
    /// TP3, and so on. The scanner follows along so its own administration closes at the same level.
    /// The anchor is TpGridBreakEvenPrice, the price the take profits are placed from: the average
    /// entry plus the commission, a fraction of a percent above Altrady's plain average entry.
    /// </summary>
    private (decimal? stop, decimal? limit) ApplyTakeProfitLock(CryptoPosition position, decimal? stop, decimal? limit)
    {
        int filledLevels = HighestFilledTakeProfitLevel(position);
        List<decimal> percentages = TradeTools.EffectiveTpList(position).Select(e => e.Percentage).ToList();
        decimal? lockLevel = ProfitLockCalculator.TakeProfitStop(position.Side, GlobalData.Settings.Trading.MoveSlToBreakEvenMethod,
            position.TpGridBreakEvenPrice, filledLevels, percentages);
        if (lockLevel == null)
            return (stop, limit);

        if (!position.SlMovedToBreakEven)
        {
            position.SlMovedToBreakEven = true;
            GlobalData.AddTextToLogTab($"{position.Symbol.Name} profit lock: TP{filledLevels} filled, SL moved to {lockLevel.Value.ToString0()} " +
                $"({GlobalData.Settings.Trading.MoveSlToBreakEvenMethod})");
        }

        decimal lockStop = lockLevel.Value
            .ClampPrice(position.Side, position.Symbol.PriceMinimum, position.Symbol.PriceMaximum, position.Symbol.PriceTickSize);
        decimal lockLimit = ProfitLockCalculator.StopLimit(position.Side, lockStop)
            .ClampPrice(position.Side, position.Symbol.PriceMinimum, position.Symbol.PriceMaximum, position.Symbol.PriceTickSize);

        // A stop on the wrong side of the price (above it for a long) is no protection: a real
        // exchange fills it at the market at once, and the paper fill would book it at the stop
        // price - a profit that never existed. Never move the stop there.
        //
        // Changed 09-10-2026: refusing it put the ORIGINAL stop back on the rest of the position
        // (run 2545: a quarter left open for six days at -6.8% after the stop at TP1 was hit).
        // Altrady moves the stop anyway and closes at the market at once; the paper fill now does
        // the same, a stop beyond the price fills at the open of the next candle
        // (PaperTrading.StopFillPrice), so no profit is invented. Only noted in the log.
        if (!StopIsBehindThePrice(position.Side, lockStop, LastCandle1m.Close))
            ScannerLog.Logger.Info($"{position.Symbol.Name} profit lock: SL {lockStop.ToString0()} lies beyond the price " +
                $"{LastCandle1m.Close.ToString0()} (TP{filledLevels} filled), closes at the market");

        // Tighten only, like the other methods
        if (ProfitLockCalculator.Tightens(position.Side, lockStop, stop))
            return (lockStop, lockLimit);
        return (stop, limit);
    }


    /// <summary>Whether a stop sits on the losing side of the price: below it for a long, above it for a short.</summary>
    internal static bool StopIsBehindThePrice(CryptoTradeSide side, decimal stop, decimal price)
        => side == CryptoTradeSide.Long ? stop < price : stop > price;


    /// <summary>What a trailing last take profit adds to the order placement of one round.</summary>
    internal readonly record struct TakeProfitTrail(decimal? Stop, decimal? Limit, decimal? Wake, decimal? TargetPrice);


    /// <summary>
    /// The trailing last take profit (SettingsTrading.TakeProfitTrailPercentage), Altrady's
    /// trailing_distance on its last take profit. Until the price reaches the last level that level
    /// is not sold there; from then on a stop follows the best price at the trailing distance and
    /// only ever moves towards more profit. The level's own limit is parked far away so the target
    /// can never fill it - the stop is the exit. A position past its maximum duration or with an
    /// exit requested leaves the normal way.
    /// <para>
    /// Changes the price of the trailing level in <paramref name="targets"/> and returns its stop,
    /// the price that moves the trail (or arms it) and the real target, or an empty result when the
    /// trailing is off or the last level is not open.
    /// </para>
    /// </summary>
    private TakeProfitTrail ApplyTakeProfitTrail(CryptoPosition position, int lastLevel,
        List<(int Level, CryptoPositionPart Part, decimal Price, decimal Quantity)> targets)
    {
        decimal trailPct = GlobalData.Settings.Trading.TakeProfitTrailPercentage;
        if (trailPct <= 0 || trailPct >= 99)
            return default;

        // Leaving the normal way: the target becomes the exit price, but an armed trail keeps
        // protecting the last level until that exit fills (otherwise it fell back to the looser
        // shared stop for those minutes).
        if (IsPastMaxDuration(position) || position.ExitRequested)
        {
            if (position.TakeProfitTrailStopPrice <= 0)
                return default;
            decimal exitStop = position.TakeProfitTrailStopPrice
                .ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);
            decimal exitLimit = ProfitLockCalculator.StopLimit(position.Side, exitStop)
                .ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);
            return new TakeProfitTrail(exitStop, exitLimit, null, null);
        }

        int index = targets.FindIndex(t => t.Level == lastLevel);
        if (index < 0)
            return default;

        var target = targets[index];
        decimal targetPrice = target.Price;
        bool isLong = position.Side == CryptoTradeSide.Long;
        decimal best = isLong ? LastCandle1m.High : LastCandle1m.Low;

        decimal previous = position.TakeProfitTrailStopPrice;
        if (previous > 0 || (isLong ? best >= targetPrice : best <= targetPrice))
        {
            position.TakeProfitTrailStopPrice = ProfitLockCalculator.TrailingStop(position.Side, best, trailPct, previous);
            if (previous <= 0)
                GlobalData.AddTextToLogTab($"{position.Symbol.Name} TP{lastLevel + 1} reached at {targetPrice.ToString0()}, " +
                    $"trailing {trailPct:N2}% behind the price from {position.TakeProfitTrailStopPrice.ToString0()}");
            if (position.TakeProfitTrailStopPrice != previous)
                UpdateRow(position);
        }

        // Park the limit where it cannot fill, the stop does the exit
        decimal parked = (isLong ? targetPrice * 10m : targetPrice / 10m)
            .ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);
        targets[index] = (target.Level, target.Part, parked, target.Quantity);

        if (position.TakeProfitTrailStopPrice <= 0)
            return new TakeProfitTrail(null, null, targetPrice, targetPrice);

        decimal stop = position.TakeProfitTrailStopPrice
            .ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);
        decimal limit = ProfitLockCalculator.StopLimit(position.Side, stop)
            .ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);
        decimal wake = ProfitLockCalculator.PriceThatMovesTrailingStop(position.Side, stop, trailPct);
        return new TakeProfitTrail(stop, limit, wake, targetPrice);
    }


    /// <summary>
    /// The nearest price on the profitable side that has to wake the position up: the targets of the
    /// normal levels, and for a trailing last level the price that arms or moves its trail.
    /// </summary>
    internal static decimal NearestTakeProfitPrice(CryptoTradeSide side,
        List<(int Level, CryptoPositionPart Part, decimal Price, decimal Quantity)> targets, int lastLevel, TakeProfitTrail trail)
    {
        bool isLong = side == CryptoTradeSide.Long;
        decimal? nearest = null;
        foreach (var t in targets)
        {
            decimal price = t.Level == lastLevel && trail.Wake.HasValue ? trail.Wake.Value : t.Price;
            if (nearest == null || (isLong ? price < nearest : price > nearest))
                nearest = price;
        }
        return nearest ?? targets[0].Price;
    }


    // The channel settings of the old trader: Skender's defaults for both indicators.
    private const int KeltnerEmaPeriods = 20;
    private const double KeltnerMultiplier = 2;
    private const int KeltnerAtrPeriods = 10;
    private const double PsarAccelerationStep = 0.02;
    private const double PsarMaxAccelerationFactor = 0.2;
    private const int KeltnerPsarWindow = 150;

    /// <summary>
    /// The last CLOSED candle of the interval with its Keltner channel and parabolic SAR, computed
    /// over the most recent <see cref="KeltnerPsarWindow"/> closed candles. False when there are too
    /// few candles or an indicator has no value yet.
    /// </summary>
    private bool TryKeltnerPsar(CryptoInterval interval, out CryptoCandle candle, out decimal keltnerLower,
        out decimal keltnerUpper, out decimal psar)
    {
        candle = default;
        keltnerLower = 0;
        keltnerUpper = 0;
        psar = 0;

        CryptoSymbolInterval symbolInterval = Symbol.GetSymbolInterval(interval.IntervalPeriod);
        var candles = symbolInterval.CandleList;

        // Walk back from the last closed candle of the interval; stop at the first gap
        CandleTime openTime = (LastCandle1mCloseTime - interval.Duration).AlignToIntervalMinutes(interval.Duration);
        List<CryptoCandle> window = new(KeltnerPsarWindow);
        while (window.Count < KeltnerPsarWindow && candles.TryGetValue(openTime, out CryptoCandle c))
        {
            window.Add(c);
            openTime -= interval.Duration;
        }
        if (window.Count < 2 * KeltnerEmaPeriods)
            return false;
        window.Reverse();

        IReadOnlyList<IQuote> quotes = window.AsQuotes();
        KeltnerResult keltner = quotes.ToKeltner(KeltnerEmaPeriods, KeltnerMultiplier, KeltnerAtrPeriods)[^1];
        ParabolicSarResult sar = quotes.ToParabolicSar(PsarAccelerationStep, PsarMaxAccelerationFactor)[^1];
        if (keltner.LowerBand == null || keltner.UpperBand == null || sar.Sar == null)
            return false;

        candle = window[^1];
        keltnerLower = (decimal)keltner.LowerBand.Value;
        keltnerUpper = (decimal)keltner.UpperBand.Value;
        psar = (decimal)sar.Sar.Value;
        return true;
    }


    /// <summary>
    /// A Keltner/PSAR profit lock that is armed moves its stop on every close of a position-interval
    /// candle, whatever the price does - so that close has to get through both price fences
    /// (CandleCanMovePosition and ShouldRunHandlePosition), just like the maximum duration.
    /// </summary>
    internal static bool KeltnerPsarStepDue(CryptoPosition position, CandleTime closeTime)
    {
        return GlobalData.Settings.Trading.MoveSlToBreakEven
            && GlobalData.Settings.Trading.MoveSlToBreakEvenMethod == CryptoProfitLockMethod.TrailingKeltnerPsar
            && position.SlMovedToBreakEven
            && position.Interval != null
            && closeTime % position.Interval.Duration == 0;
    }


    private static decimal? FindExtremeDcaPrice(CryptoPosition position)
    {
        CryptoOrderSide dcaOrderSide = position.GetEntryOrderSide();

        // problem, if the dca has just been closed we use the global BE and risk being stopped out right away
        //CryptoPositionStep? stepDca = PositionTools.FindOpenStep(position, dcaOrderSide, CryptoPartPurpose.Dca);
        //if (stepDca != null)
        //    breakEven = stepDca.Price;
        CryptoPositionStep? stepDca;
        if (dcaOrderSide == CryptoOrderSide.Buy)
        {
            // Across all DCA parts: entry step with the lowest price (long: lowest dca=buy)
            stepDca = position.PartList.Values
                .Where(p => p.Purpose == CryptoPartPurpose.Dca)
                .SelectMany(p => p.StepList.Values)
                .Where(s => s.Side == dcaOrderSide)
                .MinBy(s => s.Price);
        }
        else
        {
            // Across all DCA parts: entry step with the highest price (short: highest dca sell)
            stepDca = position.PartList.Values
                .Where(p => p.Purpose == CryptoPartPurpose.Dca)
                .SelectMany(p => p.StepList.Values)
                .Where(s => s.Side == dcaOrderSide)
                .MaxBy(s => s.Price);
        }

        return stepDca?.Price;
    }


    private async Task HandleEntryPart(CryptoPosition position, CryptoPositionPart part, CryptoOrderType orderType)
    {
        // Controleer de entry
        CryptoOrderSide entryOrderSide = position.GetEntryOrderSide();
        CryptoPositionStep? step = PositionTools.FindPositionPartStep(part, entryOrderSide, false);


        // defaults
        string logText = "placing";
        decimal? entryPrice = null;
        CryptoOrderType entryOrderType = orderType;
        CryptoTrailing trailing = CryptoTrailing.None;

        if (step == null && part.Quantity == 0) // entry
        {
            //entryPrice = CalculateEntryOrDcaPrice(position, part, part.SignalPrice);

            // Wat wordt de prijs? (hoe graag willen we in de trade?)
            switch (orderType)
            {
                case CryptoOrderType.Limit:
                    // A standing entry sits on the strategy's own price, without the offset
                    //entryPrice = CorrectBuyOrDcaPrice(position, LimitEntryPrice(position.Side, part.SignalPrice,
                    //    RegisterAlgorithms.HasStandingEntry(position.Strategy) ? 0m : GlobalData.Settings.Trading.EntryLimitOffsetPercentage)
                    //    .ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize));
                    // 01-11-2026: the offset is for the entry only. A DCA part also arrives here as a limit,
                    // but its SignalPrice is already the exact DCA level, the same price Altrady gets
                    // (AltradyWebhook sends the DCA levels without the offset).
                    decimal entryOffset = part.Purpose == CryptoPartPurpose.Entry && !RegisterAlgorithms.HasStandingEntry(position.Strategy)
                        ? GlobalData.Settings.Trading.EntryLimitOffsetPercentage : 0m;
                    entryPrice = CorrectBuyOrDcaPrice(position, LimitEntryPrice(position.Side, part.SignalPrice, entryOffset)
                        .ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize));
                    break;
                case CryptoOrderType.Market:
                    entryPrice = part.Symbol.LastPrice ?? 0;
                    break;
            }
        }




        if (entryPrice.HasValue)
        {
            decimal? stop = null;
            decimal? limit = null;

            // Amount is het instap bedrag (niet de quantity)
            decimal entryValue;
            if (position.Invested == 0)
            {
                // Bepaal het entry bedrag, dat kan een vast bedrag of een perc van de totaal beschikbare quote asset zijn
                // Since 20-10-2026 the percentage is of the whole account, the same base the asset
                // check used a moment before (TradeTools.GetEntryAmount).
                entryValue = TradeTools.GetEntryAmount(Symbol, GlobalData.ActiveExchange, RiskSizing.Input.From(position));
                // No log line here on purpose: ExchangeBase.Dump reports the placed entry order
                // right after this, including the quantity and value AFTER rounding - which is
                // what the user actually needs. Logging the raw amount beforehand only repeated
                // the configured entry amount on every attempt.
            }
            else
            {
                //quoteAmount = position.EntryAmount.Value * part.PartNumber * GlobalData.Settings.Trading.DcaFactor;
                //else
                // Gebaseerd op Zignally, inleg verdubbelen (wat vaak een tekort aan assets geeft)
                //    quoteAmount = (position.Invested - position.Returned + position.Commission) * GlobalData.Settings.Trading.DcaFactor;

                // Als ik nu wist hoe en waar ik dat moest vullen (voor trailing werkt het ook)!
                //if (part.EntryAmount.HasValue)
                //    quoteAmount = part.EntryAmount.Value;
                //else

                // Een gewijzigde dca list is een probleem (qua aantallen en percentages), als we een nieuwe
                // DCA proberen te plaatsen dan moet er uiteindelijk wel een probleem gaan ontstaan (dure vergissing)
                // TODO: Wat is een betere oplossing?
                // Use part.PartNumber (1-based dca level, see TradeTools.CalculateProfitAndBreakEvenPrice) instead of
                // position.PartCount: PartCount only counts already-FILLED dca's, but multiple dca parts can now be
                // open (pending) at the same time when they are all placed at once, so each needs its own factor.
                int dcaLevelIndex = part.PartNumber - 1;
                List<CryptoDcaEntry> dcaList = TradeTools.EffectiveDcaList(position);
                if (position.EntryAmount.HasValue && dcaLevelIndex >= 0 && dcaLevelIndex < dcaList.Count)
                {
                    var dcaEntry = dcaList[dcaLevelIndex];
                    // dcaEntry.Factor is a percentage of the entry amount (100 = 1x, 200 = 2x, ...)
                    entryValue = (decimal)position.EntryAmount * dcaEntry.Factor / 100m;
                    GlobalData.AddTextToLogTab($"{position.Symbol.Name} averaging down with DCA {part.PartNumber} of "
                        + $"{dcaList.Count} at {dcaEntry.Percentage}% from the entry price: "
                        + $"{entryValue} {Symbol.Quote} extra ({dcaEntry.Factor}% of the {position.EntryAmount} {Symbol.Quote} entry)");
                }
                else
                {
                    // DCA, verdubbelen, gebaseerd op Zignally (geeft snel een asset tekort)
                    entryValue = position.Invested - position.Returned + position.Commission;
                    GlobalData.AddTextToLogTab($"{position.Symbol.Name} WARNING: DCA {part.PartNumber} has no matching level in the "
                        + $"DCA list ({dcaList.Count} levels configured) - the list was probably changed "
                        + $"while this position was open. Falling back to doubling the invested amount: {entryValue} {Symbol.Quote} extra");
                }
            }

            if (entryValue <= 0)
            {
                string text = $"{position.Symbol.Name} Er is geen bedrag of percentage ingevuld in de {position.Symbol.Quote} basismunt";
                GlobalData.AddTextToLogTab(text);
                throw new Exception(text);
            }


            decimal price, entryQuantity;
            switch (entryOrderType)
            {
                case CryptoOrderType.Market:
                case CryptoOrderType.Limit:
                    // Voor market en limit nemen we de actionprice (quantiry berekenen)
                    price = (decimal)entryPrice;
                    if (price == 0)
                        price = Symbol.LastPrice ?? 0;
                    price = price.ClampPrice(position.Side, Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);

                    entryQuantity = entryValue / price; // "afgerond"
                    entryQuantity = entryQuantity.Clamp(Symbol.QuantityMinimum, Symbol.QuantityMaximum, Symbol.QuantityTickSize);
                    if (position.Invested == 0)
                        entryQuantity = TradeTools.CorrectEntryQuantityIfWayLess(Symbol, entryValue, entryQuantity, price);

                    break;
                case CryptoOrderType.StopLimit:
                    //// Voor de stopLimit moet de price en stop berekend worden
                    //price = (decimal)entryPrice + ((decimal)entryPrice * 1.5m / 100); // ergens erboven
                    //price = price.Clamp(Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);

                    //stop = (decimal)entryPrice;
                    //stop = stop?.Clamp(Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);

                    //entryQuantity = entryValue / (decimal)stop; // "afgerond"
                    //entryQuantity = entryQuantity.Clamp(Symbol.QuantityMinimum, Symbol.QuantityMaximum, Symbol.QuantityTickSize);
                    //if (position.Invested == 0)
                    //    entryQuantity = TradeTools.CorrectEntryQuantityIfWayLess(Symbol, entryValue, entryQuantity, price);

                    throw new Exception($"{entryOrderType} niet ondersteund");
                //break;
                default:
                    // Voor de OCO moeten er 3 prijzen berekend worden
                    // De OCO en eventueel andere types worden niet ondersteund
                    // OCO = stoplimit + extra limit die x% onder de stop zit.

                    //price = (decimal)actionPrice + ((decimal)actionPrice * 1.5m / 100); // ergens erboven
                    //price = price.Clamp(Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);

                    //stop = (decimal)actionPrice;
                    //stop = stop?.Clamp(Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);

                    //limit = (decimal)actionPrice - ((decimal)actionPrice * 1.5m / 100); // ergens erboven
                    //limit = limit?.Clamp(Symbol.PriceMinimum, Symbol.PriceMaximum, Symbol.PriceTickSize);

                    //quantity = quoteAmount / (decimal)stop; // "afgerond"
                    //quantity = quantity.Clamp(Symbol.QuantityMinimum, Symbol.QuantityMaximum, Symbol.QuantityTickSize);
                    throw new Exception($"{entryOrderType} niet ondersteund");
                    //break;
            }

            // The entry order as it is really going to be placed. The whole set was already weighed
            // when the position was created, but two of its inputs are read again here: a market
            // entry takes the price of this moment, and an entry expressed as a percentage takes a
            // balance that has moved since. So the answer can have changed, and no order goes out
            // that the exchange would refuse. The position then stays Waiting and is timed out by
            // the usual Entry Remove Time rule.
            if (part.Purpose == CryptoPartPurpose.Entry && position.Invested == 0 &&
                !TradeTools.CheckOrderSetAgainstSymbolLimits(Symbol, position.Side, price, entryQuantity,
                    position.SlPercentage, out string entryLimitReason, position.DcaList, position.Strategy, position.BollingerBandsPercentage))
            {
                GlobalData.AddTextToLogTab($"{position.Symbol.Name} entry order not placed because {entryLimitReason}");
                return;
            }

            if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.Altrady)
            {
                part.CloseTime = LastCandle1mCloseTimeDate;
                UpdateRow(part);

                position.Reposition = false;
                position.EntryPrice = price;
                // EntryAmount is the entry in QUOTE everywhere else (the DCA sizing takes a percentage
                // of it, the PaperTradingAndAltrady branch below stores tradeParams.QuoteQuantity, and
                // the Altrady webhook sends it as quote_amount or converts it to base_amount). The
                // base quantity that was stored here went out as a quote amount.
                position.EntryAmount = entryQuantity * price;
                position.UpdateTime = LastCandle1mCloseTimeDate;
                position.CloseTime = LastCandle1mCloseTimeDate;
                position.Status = CryptoPositionStatus.Altrady;
                UpdateRow(position);

                // Only the entry is delegated, see the note in the PaperTradingAndAltrady branch below
                if (part.Purpose == CryptoPartPurpose.Entry)
                {
                    await AltradyWebhook.DelegateControlToAltradyAsync(position);
                    UpdateRow(position);
                }
            }
            else if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.PaperTradingAndAltrady)
            {
                // Place the paper-trade order locally
                var exchangeApi = GlobalData.ActiveExchange!.GetApiInstance();
                (bool result, TradeParams? tradeParams) result = await exchangeApi.PlaceOrder(Database,
                    position, part, LastCandle1mCloseTimeDate,
                    entryOrderType, entryOrderSide, entryQuantity, price, stop, limit);
                if (result.tradeParams is not null)
                {
                    if (result.result)
                    {
                        if (part.Purpose == CryptoPartPurpose.Entry)
                        {
                            position.EntryPrice = result.tradeParams.Price;
                            position.EntryAmount = result.tradeParams.QuoteQuantity;
                        }
                        step = PositionTools.CreatePositionStep(position, part, result.tradeParams, trailing);
                        InsertRow(step);
                        PositionTools.AddPositionPartStep(part, step);
                        UpdateRow(part);
                        UpdateRow(position);

                        ExchangeBase.Dump(position, result.result, result.tradeParams, logText);

                        PaperAssets.Change(GlobalData.ActiveExchange!, position.Symbol, position.Side, result.tradeParams.OrderSide,
                            step.Status, result.tradeParams.Quantity, result.tradeParams.QuoteQuantity, "HandleEntryPart.PaperAndAltrady");

                        // Also delegate control to Altrady, but ONLY for the entry. Opening a position is
                        // the only thing we delegate — a dca, a moved take profit or a close is not
                        // supported. Sending it anyway means Altrady opens a SECOND position with its own
                        // id instead of adding to the first one (2026-08-13: AKEUSDT 12:00:00 id 58624873
                        // and, when the entry filled and the dca was placed, 12:01:11 id 58624883).
                        //
                        // The webhook goes out BEFORE the paper fill, so a refusal can still be undone
                        // cleanly: the paper order is on the book but not filled, and cancelling it only
                        // releases the reservation.
                        if (part.Purpose == CryptoPartPurpose.Entry)
                        {
                            bool accepted = await AltradyWebhook.DelegateControlToAltradyAsync(position);
                            UpdateRow(position);
                            if (!accepted)
                            {
                                await ClosePaperPositionAfterAltradyRefusal(position, part, step);
                                return;
                            }
                        }

                        if (step.OrderType == CryptoOrderType.Market)
                        {
                            await PaperTrading.CreatePaperTrade(Database, position, part, step, LastCandle1m.Close, LastCandle1m.OpenTime, BaseIntervalDuration);
                            position.Reposition = false;
                        }
                    }
                    else
                    {
                        ExchangeBase.Dump(position, result.result, result.tradeParams, logText);
                    }
                }
            }
            else
            {
                // Place the entry order (paper trading, exchange trading or backtest)
                var exchangeApi = GlobalData.ActiveExchange!.GetApiInstance();
                (bool result, TradeParams? tradeParams) result = await exchangeApi.PlaceOrder(Database,
                    position, part, LastCandle1mCloseTimeDate,
                    entryOrderType, entryOrderSide, entryQuantity, price, stop, limit);
                if (result.tradeParams is not null)
                {
                    if (result.result)
                    {
                        if (part.Purpose == CryptoPartPurpose.Entry)
                        {
                            position.EntryPrice = result.tradeParams.Price;
                            position.EntryAmount = result.tradeParams.QuoteQuantity;
                        }
                        step = PositionTools.CreatePositionStep(position, part, result.tradeParams, trailing);
                        InsertRow(step);
                        PositionTools.AddPositionPartStep(part, step);
                        UpdateRow(part);
                        UpdateRow(position);

                        ExchangeBase.Dump(position, result.result, result.tradeParams, logText);

                        // Reserve the assets on papertrading/emulator
                        PaperAssets.Change(GlobalData.ActiveExchange!, position.Symbol, position.Side, result.tradeParams.OrderSide,
                            step.Status, result.tradeParams.Quantity, result.tradeParams.QuoteQuantity, "HandleEntryPart.HandleEntryPart");

                        // For paper/backtest: immediately fill a market order.
                        // CreatePaperTrade → HandleTradeAsync → CalculatePositionResultsViaOrders sets Reposition=true.
                        // We reset it here so the outer monitor loop does not try to reposition the TP a second time
                        // in the same candle tick (which would cancel and recreate it unnecessarily).
                        if (GlobalData.Settings.Trading.TradeVia != CryptoTradeVia.RealTrading && step.OrderType == CryptoOrderType.Market)
                        {
                            await PaperTrading.CreatePaperTrade(Database, position, part, step, LastCandle1m.Close, LastCandle1m.OpenTime, BaseIntervalDuration);
                            position.Reposition = false;
                        }
                    }
                    else
                    {
                        ExchangeBase.Dump(position, result.result, result.tradeParams, logText);
                    }
                }
            }
        }
    }


    /// <summary>
    /// Altrady did not take the entry: take the paper side back to where it was before the order, so the
    /// two books stay in step. The entry order is still unfilled at this point (the webhook is sent before
    /// the paper fill), so cancelling it is enough; nothing has been booked on the paper balances yet.
    /// The position leaves the position list with status Cancelled, the same way a replaced waiting
    /// position does (CreateOrExtendPositionAsync), so the coin is free again for the next signal.
    /// </summary>
    private async Task ClosePaperPositionAfterAltradyRefusal(CryptoPosition position, CryptoPositionPart part, CryptoPositionStep step)
    {
        var (cancelled, _) = await TradeTools.CancelOrder(Database, position, part, step,
            LastCandle1mCloseTimeDate, CryptoOrderStatus.PositionClosed, "cancelling because Altrady refused the position");
        if (!cancelled)
        {
            // Cannot happen on paper (Cancel never fails there); leave it to the normal processing
            position.ForceCheckPosition = true;
            return;
        }

        part.CloseTime = LastCandle1mCloseTimeDate;
        UpdateRow(part);

        position.Status = CryptoPositionStatus.Cancelled;
        position.CloseTime = LastCandle1mCloseTimeDate;
        position.UpdateTime = LastCandle1mCloseTimeDate;
        UpdateRow(position);

        PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, true);
        GlobalData.AddTextToLogTab($"{position.Symbol.Name} paper position closed because Altrady refused it");
    }



    /// Determine which fixed-percentage DCA levels (GlobalData.Settings.Trading.DcaList) still need to be
    /// created for this position - i.e. levels that have no Dca part yet, filled or still open/pending.
    /// Returns the (fixed % from the original entry price) target price for each missing level, in order,
    /// together with its index in the DCA list. That index is needed to price a level: its cost is the
    /// entry amount times ITS factor, and levels beyond the signal SL are skipped below - so counting
    /// on from existingDcaParts would line the factors up one level off.
    private List<(int levelIndex, decimal price)> GetMissingFixedPercentageDcaPrices(CryptoPosition position)
    {
        List<(int levelIndex, decimal price)> prices = [];

        // Een DCA zonder een voorgaande entry is onmogelijk
        if (!position.EntryPrice.HasValue || position.TpGridBreakEvenPrice == 0 || position.Invested == 0)
            return prices;

        //decimal entryPrice = position.TpGridBreakEvenPrice;
        // A ladder of the strategy's own is measured from the signal price instead: those levels lie
        // on the strategy's price levels (mac: the cloud lines) and Altrady gets them as fixed prices,
        // so the two administrations place them on the same price.
        //if (position.DcaList != null && position.SignalPrice > 0)
        //    entryPrice = position.SignalPrice;
        // One anchor for the scanner and the Altrady webhook, which sends every DCA as a fixed price
        // from it (20-10-2026)
        decimal entryPrice = TradeTools.DcaGridAnchor(position);
        List<CryptoDcaEntry> dcaList = TradeTools.EffectiveDcaList(position);
        foreach (int i in MissingDcaLevelIndexes(position))
        {
            var dcaEntry = dcaList[i];
            //decimal diffPrice = entryPrice * Math.Abs(dcaEntry.Percentage) / 100m;
            //prices.Add((i, position.Side == CryptoTradeSide.Long ? entryPrice - diffPrice : entryPrice + diffPrice));
            // Through PricePlacement, the one place every DCA, take profit and stop price is computed
            // (10-10-2026). It was computed here, in CanOpenAdditionalDca and in the order check of
            // TradeTools separately, and the three did not agree for a short.
            prices.Add((i, PricePlacement.Adverse(position.Side, entryPrice, Math.Abs(dcaEntry.Percentage))));
        }
        return prices;
    }


    /// <summary>
    /// The indexes in the DCA list of the levels this position has not created a part for yet, and
    /// will create one for. The pricing above and the reservation in PaperAssets.UnplacedCommitment
    /// both read this, so what is placed and what is held back for it can never disagree.
    /// <para>
    /// No entry price is needed: a position that is still waiting for its entry already has all of
    /// its levels ahead of it.
    /// </para>
    /// </summary>
    internal static List<int> MissingDcaLevelIndexes(CryptoPosition position)
    {
        List<int> levels = [];

        // Afgesloten DCA parts sluiten we uit (omdat we zogenaamde jojo's uitvoeren, zie CanOpenAdditionalDca)
        //int existingDcaParts = position.PartList.Values.Count(p => p.Purpose == CryptoPartPurpose.Dca && !p.CloseTime.HasValue);
        //
        // Every DCA part counts, closed ones too (changed 09-10-2026). A DCA part's PartNumber is its
        // sequence among ALL DCA parts and HandleEntryPart/PaperAssets read PartNumber - 1 as its
        // level; skipping closed parts here re-created a level under the next part number, which
        // then sized it with the factor of the level after it. Nothing sells a DCA part on its own
        // any more (no jojo), so a closed DCA part can only belong to a closed position anyway.
        int existingDcaParts = position.PartList.Values.Count(p => p.Purpose == CryptoPartPurpose.Dca);

        List<CryptoDcaEntry> dcaList = TradeTools.EffectiveDcaList(position);
        for (int i = existingDcaParts; i < dcaList.Count; i++)
        {
            var dcaEntry = dcaList[i];

            // When the strategy provides a signal SL, skip DCA levels that fall beyond it —
            // those would never fill because the SL triggers first.
            if (position.SlPercentage.HasValue && dcaEntry.Percentage >= position.SlPercentage.Value)
                continue;

            levels.Add(i);
        }
        return levels;
    }


    private void ProcessPendingDcaSignal(CryptoPosition position)
    {
        var request = position.PendingDcaSignal;
        if (request == null)
            return;
        position.PendingDcaSignal = null;

        if (position.Status != CryptoPositionStatus.Trading || position.CloseTime.HasValue)
            return;

        PositionTools.ExtendPosition(Database, position, CryptoPartPurpose.Dca,
            request.Interval, request.Strategy,
            request.DcaPrice, request.CandleCloseTime);

        position.TriggerPriceTop = null;
        position.TriggerPriceBottom = null;
    }


    /// <summary>
    /// Which of the missing DCA levels can be paid for right now, nearest level first.
    /// <para>
    /// What used to guard this spot was AssetTools.CheckAvailableAssets, and that asked the wrong
    /// question: it measures one ENTRY amount against the free balance, while what is about to be
    /// placed is a set of DCA orders of an entirely different size (entry x factor per level). So it
    /// refused on a balance that had room for the orders and passed on one that did not - which is
    /// where the "not enough cash available" lines in the log came from.
    /// </para>
    /// <para>
    /// Levels are dropped from the far end: the nearest one is hit first, so that is the one worth
    /// having. Whatever does not fit is simply missing from the position and gets another chance on
    /// the next pass, once a take profit or a stop loss has freed money up.
    /// </para>
    /// </summary>
    private List<(int levelIndex, decimal price)> AffordableDcaLevels(CryptoPosition position,
        List<(int levelIndex, decimal price)> missingLevels, string text)
    {
        // Without asset management nothing is refused for lack of money, and without a known entry
        // amount there is nothing to compute a level's cost from (HandleDcaPart falls back to
        // doubling the invested amount there, which is not ours to predict).
        if (!GlobalData.Settings.Trading.UseAssetManagement || !position.EntryAmount.HasValue)
            return missingLevels;

        var info = AssetTools.GetAsset(GlobalData.ActiveExchange!, Symbol);

        // These levels are already held back from the free balance for THIS position (see
        // PaperAssets.UnplacedCommitment), so that money is ours to spend here - without adding it
        // back a position would refuse the very levels it reserved.
        decimal available = info.QuoteFree + PaperAssets.UnplacedDcaCommitment(position);

        List<(int levelIndex, decimal price)> affordable = [];
        decimal committed = 0;
        foreach (var level in missingLevels)
        {
            // Same sum HandleDcaPart uses: the factor is a percentage of the entry amount
            decimal cost = (decimal)position.EntryAmount * TradeTools.EffectiveDcaList(position)[level.levelIndex].Factor / 100m;
            if (committed + cost > available)
                break;
            committed += cost;
            affordable.Add(level);
        }

        if (affordable.Count < missingLevels.Count)
            GlobalData.AddTextToLogTab($"{text}: {affordable.Count} of {missingLevels.Count} level(s) fit in the free "
                + $"{Symbol.Quote}={available} - the rest follows once money is freed up");

        return affordable;
    }


    private async Task CheckAddDcaFixedPercentage(CryptoPosition position)
    {
        // Alle resterende DCA-niveaus in 1x plaatsen zodra de entry gevuld is (in plaats van steeds te
        // wachten tot de vorige DCA gevuld is) - elk niveau krijgt zijn eigen part op zijn vaste %-prijs
        // vanaf de entry, en wordt direct als losse open limit-order neergezet.
        if (position.Status == CryptoPositionStatus.Trading)
        {
            // No new DCA orders once the SL has been moved to break-even
            if (position.SlMovedToBreakEven)
                return;

            // Nor on a delisted symbol: the position is being closed (DelistedPositions), a new DCA
            // order would only be placed and cancelled again right after
            if (position.Delisted)
                return;

            List<(int levelIndex, decimal price)> missingLevels = GetMissingFixedPercentageDcaPrices(position);
            if (missingLevels.Count > 0)
            {
                string text = $"{position.Symbol.Name} + {missingLevels.Count} DCA('s) bijplaatsen";

                // Zo laat mogelijk controleren vanwege extra calls naar de exchange
                var (success, reaction) = AssetTools.FetchAssets(GlobalData.ActiveExchange);
                if (!success)
                {
                    GlobalData.AddTextToLogTab(text + " " + reaction);
                    Symbol.ClearSignals();
                    return;
                }

                // Only the levels there is money for - measured against what a DCA order really costs
                missingLevels = AffordableDcaLevels(position, missingLevels, text);
                if (missingLevels.Count == 0)
                {
                    Symbol.ClearSignals();
                    return;
                }

                foreach ((_, decimal dcaPrice) in missingLevels)
                {
                    // Corrigeer de prijs indien de koers ondertussen al lager of hoger ligt dan dit niveau
                    decimal price = dcaPrice;
                    if (position.Side == CryptoTradeSide.Long)
                    {
                        if (position.Symbol.LastPrice.HasValue && position.Symbol.LastPrice < price)
                            price = (decimal)position.Symbol.LastPrice - position.Symbol.PriceTickSize;
                    }
                    else
                    {
                        if (position.Symbol.LastPrice.HasValue && position.Symbol.LastPrice > price)
                            price = (decimal)position.Symbol.LastPrice + position.Symbol.PriceTickSize;
                    }

                    // De positie uitbreiden nalv een nieuw signaal (de xe bijkoop wordt altijd een aparte DCA)
                    PositionTools.ExtendPosition(Database, position, CryptoPartPurpose.Dca, position.Interval!, position.Strategy,
                        price, LastCandle1mCloseTimeDate);
                }

                // De net aangemaakte parts hebben nog geen correct PartNumber (= dca niveau) totdat dit
                // herberekend is, en HandlePosition (dat zo na deze aanroep de orders plaatst) heeft dat
                // PartNumber meteen nodig om per niveau de juiste Factor te bepalen.
                await TradeTools.CalculatePositionResultsViaOrders(Database, position, forceCalculation: true);
            }
        }
    }


    /// <summary>
    /// Closes a position whose entry never filled as a timeout.
    /// </summary>
    private void CloseUnfilledEntryAsTimeout(CryptoPosition position, CryptoOrderStatus cancelStatus)
    {
        position.Status = CryptoPositionStatus.Timeout;
        position.UpdateTime = LastCandle1mCloseTimeDate;
        position.CloseTime = LastCandle1mCloseTimeDate;
        UpdateRow(position);

        // Nothing was bought: the entry never filled. LastTradeDate was
        // stamped when the part was PLACED (PositionTools.CreatePositionPart),
        // so without this the symbol would sit out the full buy cooldown
        // after a timeout, discarding signals as "is in cooldown" although
        // no trade took place. The short wait after a tradingrules or
        // barometer cancel (set right after the cancel) is deliberate and stays.
        if (cancelStatus != CryptoOrderStatus.TradingRules && cancelStatus != CryptoOrderStatus.BarameterToLow)
            Symbol.LastTradeDate = null;

        // Older timeouts without a fill go after Trading.RemoveTimeoutPositionsAfterHours (at most once an hour)
        PositionTools.RemoveExpiredTimeoutPositions(Database);
    }


    /// <summary>
    /// The second half of cancelling an entry with real trading. The cancel takes only what had not
    /// filled yet and the report of what did comes seconds later, so the cancel left the position
    /// open: waiting with its entry part closed, or trading on a partly filled entry whose fill was
    /// not booked yet. A fill that comes in is booked as one (TradeTools.CalculatePositionResultsViaOrders)
    /// and the position trades with what it got. Once the report had its chance
    /// (TradeTools.AwaitsCancelReport) and nothing was bought, the position closes as the timeout it
    /// would have been at once. With paper trading the close follows the cancel directly and this
    /// finds nothing to do.
    /// </summary>
    private void CloseEntryAfterCancelReport(CryptoPosition position)
    {
        if (position.CloseTime.HasValue || position.Invested != 0)
            return;
        if (position.Status != CryptoPositionStatus.Waiting && position.Status != CryptoPositionStatus.Trading)
            return;

        CryptoOrderSide entryOrderSide = position.GetEntryOrderSide();
        CryptoPositionStep? cancelled = null;
        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            if (part.Purpose != CryptoPartPurpose.Entry)
                continue;
            // A waiting position is only left open with its entry part closed by the cancel
            if (position.Status == CryptoPositionStatus.Waiting && !part.CloseTime.HasValue)
                return;

            foreach (CryptoPositionStep step in part.StepList.Values.ToList())
            {
                if (step.Side != entryOrderSide)
                    continue;
                // Still on the book, or (partly) filled: then it is not a cancelled entry
                if (step.Status < CryptoOrderStatus.Canceled || step.QuantityFilled > 0)
                    return;
                if (step.CancelInProgress && step.CloseTime.HasValue && (cancelled == null || step.CloseTime > cancelled.CloseTime))
                    cancelled = step;
            }
        }
        if (cancelled == null)
            return;

        DateTime now = GlobalData.Clock.UtcNow;
        if (TradeTools.AwaitsCancelReport(position, now) || EntryMayHaveFilled(position, LastCandle1m, now))
            return;

        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            if (part.Purpose == CryptoPartPurpose.Entry && !part.CloseTime.HasValue)
            {
                part.CloseTime = LastCandle1mCloseTimeDate;
                UpdateRow(part);
            }
        }
        CloseUnfilledEntryAsTimeout(position, cancelled.Status);
        GlobalData.AddTextToLogTab($"{Symbol.Name} {position.SideText} position {position.Id} closed as a timeout, no fill of the cancelled entry was reported");
    }


    public async Task CancelOrdersIfClosedOrTimeoutOrReposition(CryptoPosition position)
    {
        // Voor ondersteuning van long/short
        CryptoOrderSide entryOrderSide = position.GetEntryOrderSide();
        CryptoOrderSide takeProfitOrderSide = position.GetTakeProfitOrderSide();

        // An entry cancelled earlier whose fill report (real trading) had its chance by now
        CloseEntryAfterCancelReport(position);


        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            if (!part.CloseTime.HasValue)
            {
                foreach (CryptoPositionStep step in part.StepList.Values.ToList())
                {
                    // A partly filled entry still has its remainder on the book, and the reasons below
                    // to take an entry away apply to that remainder as well. What filled stays: it is
                    // booked once the exchange reports the final state of the order, and that opens
                    // the part again (TradeTools.CalculatePositionResultsViaOrders). Until then the
                    // part is closed like any entry that timed out, or HandleEntryPart would place a
                    // second entry order in it.
                    bool partlyFilledEntry = step.Status == CryptoOrderStatus.PartiallyFilled
                        && step.Side == entryOrderSide && part.Purpose == CryptoPartPurpose.Entry;
                    if (step.Status != CryptoOrderStatus.New && !partlyFilledEntry)
                        continue;

                    bool timeOut = false;
                    bool closePart = true;
                    string cancelReason = "";
                    CryptoOrderStatus newStatus = CryptoOrderStatus.Expired;


                    // Wellicht bij een hele negatieve of positieve baromer alsnog de DCA orders weghalen (maar dat doen we nu bewust niet)
                    //PauseBecauseOfBarometerLong = !TradingRules.CheckBarometerValues(Symbol.QuoteData.PauseTradingLong, Symbol.QuoteData, CryptoTradeSide.Long, LastCandle1m, out string _);
                    //PauseBecauseOfBarometerShort = !TradingRules.CheckBarometerValues(Symbol.QuoteData.PauseTradingShort, Symbol.QuoteData, CryptoTradeSide.Short, LastCandle1m, out string _);

                    if (step.Side == entryOrderSide)
                    {
                        // De orders van een gesloten positie allemaal annuleren (dat zijn de fixed perc buy orders)
                        if (position.CloseTime.HasValue)
                        {
                            newStatus = CryptoOrderStatus.PositionClosed;
                            cancelReason = "cancelling because the position is closing";
                        }


                        // The strategy withdrew the signal before the entry filled: its exit rule fired
                        // while the position was still waiting. Treated as a timeout, so the order goes
                        // and, being the only part, the position with it.
                        // Not while the order may have filled (EntryMayHaveFilled): that is a trade by
                        // now, which the exit takes care of. Asked again on the next candle.
                        else if (position.ExitRequested && part.Purpose == CryptoPartPurpose.Entry && step.Trailing == CryptoTrailing.None)
                        {
                            if (partlyFilledEntry || !EntryMayHaveFilled(position, LastCandle1m, GlobalData.Clock.UtcNow))
                            {
                                timeOut = true;
                                newStatus = CryptoOrderStatus.Timeout;
                                cancelReason = "cancelling because the strategy withdrew the entry";
                            }
                        }

                        // A standing entry the strategy took off the book (WithdrawEntry): the same way out
                        else if (IsEntryWithdrawn(position) && part.Purpose == CryptoPartPurpose.Entry && step.Trailing == CryptoTrailing.None)
                        {
                            if (partlyFilledEntry || !EntryMayHaveFilled(position, LastCandle1m, GlobalData.Clock.UtcNow))
                            {
                                timeOut = true;
                                newStatus = CryptoOrderStatus.Timeout;
                                cancelReason = "cancelling because the strategy withdrew the entry";
                            }
                        }

                        // Een eventuele aan- of bijkoop kan worden geannuleerd indien de instap te lang duurt ("Remove Time")
                        // (een toekomstige gereserveerde DCA buy orders of actieve trailing orders moeten we niet annuleren)
                        // Verwijder openstaande buy orders die niet gevuld worden binnen zoveel X minuten/candles?
                        // En dan mag eventueel de positie gesloten worden (indien het uit 1 deelpositie bestaat)
                        // A standing entry has no time limit: it stays until it fills or the strategy withdraws it
                        else if (part.Purpose == CryptoPartPurpose.Entry && step.Trailing == CryptoTrailing.None
                            && !RegisterAlgorithms.HasStandingEntry(position.Strategy))
                        {
                            // Is de order ouder dan X minuten dan deze verwijderen
                            CryptoSymbolInterval symbolInterval = Symbol.GetSymbolInterval(part.Interval!.IntervalPeriod);
                            if (step.CreateTime.AddMinutes(GlobalData.Settings.Trading.EntryRemoveTime * symbolInterval.Interval.Duration) < LastCandle1mCloseTimeDate)
                            {
                                // Trades worden niet altijd op het juiste tijdstip opgemerkt (de user ticker ligt er vaak uit)
                                // Controleer daarom eerst of de order gevallen is, synchroniseer de trades en herberekenen het geheel..

                                // Soms wordt een trade niet gerapporteerd en dan gaat er van alles mis in onze beredeneringen.
                                // (met een partial fill gaat deze code ook gedeeltelijk fout, later nog eens beter nazoeken)
                                // Haal alle trades van deze order op, wellicht gaat dat beter dan via alle trades?
                                // (achteraf gezien, wellicht is dit een betere c.q. betrouwbaardere methode om de trades te halen?)
                                //GlobalData.AddTextToLogTab($"TradeHandler: DETECTIE: ORDER {data.OrderId} NIET GEVONDEN! PANIC MODE ;-)");

                                await TradeTools.CalculatePositionResultsViaOrders(Database, position, forceCalculation: true);

                                // Check the orders, if its still not filled than timeout
                                // (a partly filled one loses its remainder; an order that may have
                                // filled while the report is on its way waits for the next candle)
                                if ((step.Status == CryptoOrderStatus.New && !EntryMayHaveFilled(position, LastCandle1m, GlobalData.Clock.UtcNow))
                                    || step.Status == CryptoOrderStatus.PartiallyFilled)
                                {
                                    timeOut = true;
                                    newStatus = CryptoOrderStatus.Timeout;
                                    cancelReason = "cancelling because of a timeout";
                                }
                            }
                        }

                        // Cancel unfilled DCA orders once the SL has been moved to break-even
                        else if (part.Purpose == CryptoPartPurpose.Dca && position.SlMovedToBreakEven)
                        {
                            newStatus = CryptoOrderStatus.ChangedBreakEven;
                            cancelReason = "cancel DCA because SL moved to break-even";
                        }
                    }
                    else if (step.Side == takeProfitOrderSide)
                    {
                        // Verwijder TP orders vanwege een aanpassing in de BE door een buy of sell
                        if (position.Reposition)
                        {
                            newStatus = CryptoOrderStatus.ChangedBreakEven;
                            cancelReason = "cancelling because break even moved";
                        }
                    }


                    if (cancelReason != "")
                    {
                        var (success, _) = await TradeTools.CancelOrder(Database, position, part, step,
                            LastCandle1mCloseTimeDate, newStatus, cancelReason);
                        if (success)
                        {
                            position.TriggerPriceTop = null;
                            position.TriggerPriceBottom = null;

                            // Na een timeout (barometer, tradingrules) even 5 minuten helemaal niets doen
                            if (newStatus == CryptoOrderStatus.TradingRules || newStatus == CryptoOrderStatus.BarameterToLow)
                                Symbol.LastTradeDate = LastCandle1mCloseTimeDate.AddMinutes(-CooldownMinutes(GlobalData.Settings.Trading.GlobalBuyCooldownTime, position.Interval) + 5);

                            if (timeOut)
                            {
                                // Door het verwijderen van de laatste buy kan een positie gesloten worden
                                if (closePart)
                                {
                                    part.CloseTime = LastCandle1mCloseTimeDate;
                                    UpdateRow(part);

                                    // Als de entry niet lukt dan mag de positie gesloten worden
                                    // With real trading not yet: the cancel only takes what had not
                                    // filled, and the report of what did may still be on its way. The
                                    // position stays waiting meanwhile (its entry part is closed, so no
                                    // new entry order is placed) and CloseEntryAfterCancelReport decides.
                                    if (part.Purpose == CryptoPartPurpose.Entry && position.Status == CryptoPositionStatus.Waiting
                                        && !TradeTools.AwaitsCancelReport(position, GlobalData.Clock.UtcNow))
                                        CloseUnfilledEntryAsTimeout(position, newStatus);
                                }


                                await TradeTools.CalculatePositionResultsViaOrders(Database, position, false);
                            }
                        }
                    }

                }
            }
        }


        // Pas op: Het doorrekenen voor de BE kost je 2 tot 5 seconden! (de positie en alle steps worden bewaard, dus niet zomaar uitvoeren!)

        if (position.Reposition)
        {
            position.Reposition = false;
            UpdateRow(position);
        }

        // Een afgesloten posities is niet meer interessant, verplaatsen
        //GlobalData.Logger.Info($"analyze.HandlePosition.CancelOrdersIfClosedOrTimeoutOrReposition.After({Symbol.Name})");
        if (position.CloseTime.HasValue)
        {
            bool hasOpenOrder = false;
            foreach (CryptoPositionPart part in position.PartList.Values.ToList())
            {
                if (!part.CloseTime.HasValue)
                {
                    foreach (CryptoPositionStep step in part.StepList.Values.ToList())
                    {
                        if (step.Status == CryptoOrderStatus.New)
                        {
                            hasOpenOrder = true;
                        }
                    }
                }
            }

            // Move if all the DCA orders are properly cancelled
            if (!hasOpenOrder)
            {
                PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, true);
            }
        }
    }

    internal async Task<bool> CancelAllOrders(CryptoPosition position, CryptoOrderSide takeProfitOrderSide)
    {
        if (position.Quantity > 0)
        {
            foreach (CryptoPositionPart part in position.PartList.Values.ToList())
            {
                if (!part.CloseTime.HasValue)
                {
                    // Has it an open takeprofit order?
                    CryptoPositionStep? step = PositionTools.FindPositionPartStep(part, takeProfitOrderSide, false);
                    if (step != null && step.Status == CryptoOrderStatus.New && step.Side == takeProfitOrderSide)
                    {
                        string cancelReason = $"cancel because of change BE";
                        var (success, _) = await TradeTools.CancelOrder(Database, position, part, step,
                            LastCandle1mCloseTimeDate, CryptoOrderStatus.ChangedBreakEven, cancelReason);
                        if (success)
                        {
                            // niets?
                            //step.RemainingDust = 0; // reset
                            // There are problems closing the position because of dust, added some debugging
                            GlobalData.AddTextToLogTab($"Monitor {Symbol.Name} CancelAllOrders - reset TP RemainingDust?????? {step.RemainingDust}");
                        }
                        else
                            return false;
                    }
                }
            }
        }

        return true;
    }


    /// <summary>
    /// Find the nearest unfilled DCA order price (closest to the current market price).
    /// Long: highest unfilled DCA buy. Short: lowest unfilled DCA sell.
    /// Returns null when no open DCA orders exist.
    /// </summary>
    internal static decimal? FindNearestUnfilledDcaPrice(CryptoPosition position)
    {
        CryptoOrderSide dcaOrderSide = position.GetEntryOrderSide();
        decimal? nearest = null;

        foreach (var part in position.PartList.Values)
        {
            if (part.Purpose != CryptoPartPurpose.Dca || part.CloseTime.HasValue)
                continue;

            CryptoPositionStep? step = PositionTools.FindPositionPartStep(part, dcaOrderSide, false);
            if (step == null)
                continue;

            if (nearest == null)
                nearest = step.Price;
            else if (position.Side == CryptoTradeSide.Long)
                nearest = Math.Max(nearest.Value, step.Price);
            else
                nearest = Math.Min(nearest.Value, step.Price);
        }

        return nearest;
    }


    /// <summary>
    /// Whether an exit order has to be cancelled and placed again because its price no longer
    /// matches what the calculation asks for. A difference of one tick or less does not count: that
    /// is the price grid shifting under an unchanged calculation, not a decision to exit somewhere
    /// else.
    /// <para>
    /// HyperLiquid publishes no tick size, so the scanner derives one per symbol and it used to come
    /// out one decimal finer or coarser than the hour before (see PriceTickFromMarkPrice in the
    /// HyperLiquid Perpetual Symbol.cs, fixed on 30-08-2026). Every take profit and stop loss order
    /// of an open position then differed from the recomputed price by a fraction of a tick, was
    /// cancelled and placed again in the same spot, and announced itself over Telegram as "cancel
    /// because of change BE" - while the break-even price had not moved at all. Costing the order
    /// its place in the queue and two exchange calls over a difference the exchange cannot even
    /// represent is not worth it, whichever exchange starts doing this next.
    /// </para>
    /// <para>
    /// A tick size of zero - an exchange that states none - falls back to the exact comparison this
    /// replaced.
    /// </para>
    /// </summary>
    internal static bool PriceMoved(decimal? current, decimal? wanted, decimal tickSize)
    {
        if (current == null && wanted == null)
            return false;
        if (current == null || wanted == null)
            return true;
        return Math.Abs(current.Value - wanted.Value) > tickSize;
    }


    /// <summary>
    /// Whether a take profit order has to be cancelled and placed again because its quantity no
    /// longer matches what the calculation asks for. On spot the wanted quantity is first rounded
    /// down onto the quantity step, so the dust below one step does not count as a change.
    /// <para>
    /// Only the step, deliberately not the minimum and maximum quantity: dust is what is left below
    /// one step, it has nothing to do with the limits. A minimum that is filled in wrongly would
    /// otherwise be lifted into the wanted quantity and turn it into an absurd number.
    /// </para>
    /// <para>
    /// A spot buy pays its fee in the coin itself, so the position quantity is the filled quantity
    /// minus that fee and has more decimals than the quantity step (ETHEUR.SPOT on Bitvavo,
    /// 25-10-2026: 0.0078024 bought, 0.25% fee, 0.0077828940 held, order placed for 0.00778289).
    /// The last take profit level takes that unrounded remainder, never equalled its own order and
    /// was cancelled and placed again at the same price on every pass, announced as "cancel because
    /// of change BE" while the break-even price had not moved.
    /// </para>
    /// <para>
    /// Futures places the quantity as it is (contracts, no dust), so there the comparison stays exact.
    /// </para>
    /// </summary>
    internal static bool TakeProfitQuantityMoved(decimal current, decimal wanted, CryptoTradingType tradingType, decimal quantityTickSize)
    {
        if (tradingType == CryptoTradingType.Spot && quantityTickSize > 0)
            wanted -= wanted % quantityTickSize;
        return current != wanted;
    }


    public async Task HandlePosition(CryptoPosition position)
    {
        //GlobalData.Logger.Info($"position:" + LastCandle1m.OhlcText(Symbol, GlobalData.IntervalList[0], Symbol.PriceDisplayFormat, true, false, true));
        Dictionary<int, CryptoPositionPart> takeProfitPartsByLevel = [];
        // Profiling of the phases (05-12-2026), see PipelineProfiler.RecordHandlePosition
        long profStart = Stopwatch.GetTimestamp();
        long profEntryDca = 0, profTpCompute = 0, profTpReplace = 0, profTriggers = 0;
        bool profReplaced = false;

        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            // voor de niet afgesloten parts...
            if (!part.CloseTime.HasValue && part.Purpose != CryptoPartPurpose.TakeProfit)
            {
                // Prepare checks if we have a valid candle in the interval (from the part or position)
                // A standing entry is a limit order on the signal price by definition (StrategyRegistration.StandingEntry)
                bool pausedByTradingRules = position.Side == CryptoTradeSide.Long ? PauseBecauseOfTradingRulesLong : PauseBecauseOfTradingRulesShort;
                if (!pausedByTradingRules && part.Purpose == CryptoPartPurpose.Entry)
                    await HandleEntryPart(position, part, RegisterAlgorithms.HasStandingEntry(position.Strategy)
                        ? CryptoOrderType.Limit : GlobalData.Settings.Trading.EntryOrderType);

                // Check DCA - always allowed, even during a TradingRules pause (averaging into an
                // existing position is not gated by the market-wide pause, see CheckThePosition)
                // A DCA is always a limit order
                if (part.Purpose == CryptoPartPurpose.Dca)
                    await HandleEntryPart(position, part, CryptoOrderType.Limit);
            }
        }

        long profTpStart = Stopwatch.GetTimestamp();
        profEntryDca = profTpStart - profStart;

        // remember the tp parts, one per configured TP level - PartNumber is the 1-based level
        // ("TP 1", "TP 2", ...); convert back to the 0-based index used for TpList/levels lookups.
        // Collected AFTER the entry and DCA parts are handled, not in the same loop: a market entry
        // fills inside HandleEntryPart, the fill queues the position again and (in the emulator at
        // once) a nested HandlePosition places the take profit parts 1 to 4. A list taken before
        // that missed them, so this call created parts 5 to 8 and cancelled the orders of 1 to 4 -
        // on every position since August (2 take profit parts instead of 1 in the archive of
        // 30-08-2026), and with four levels the duplicate TP1 filled twice (09-10-2026).
        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            if (part.Purpose == CryptoPartPurpose.TakeProfit)
                takeProfitPartsByLevel[part.PartNumber - 1] = part;
        }


        if (position.Quantity > 0)
        {
            CryptoOrderSide takeProfitOrderSide = position.GetTakeProfitOrderSide();
            List<CryptoTpEntry> levels = TradeTools.EffectiveTpList(position);

            // A level stays "open" until its part exists and has been fully filled (CloseTime set).
            List<int> openLevelIndexes = [];
            for (int i = 0; i < levels.Count; i++)
            {
                bool closed = takeProfitPartsByLevel.TryGetValue(i, out CryptoPositionPart? existing)
                    && existing.CloseTime.HasValue;
                if (!closed)
                    openLevelIndexes.Add(i);
            }

            // Every level is closed but there are still coins: one candle filled a DCA and the exit
            // order at the same time. The exit order only covered the quantity before that DCA, so
            // its part was closed while the DCA quantity has no exit order at all. Without this the
            // position stays Trading forever without a take profit or stop loss (CAKEUSDC.PERP on
            // HyperLiquid, position 73, 01-09-2026: a wick to -7.9% filled DCA 2 at 1.7906 and the
            // stop at 1.719 in the same minute, the 33.6 CAKE of that DCA sat unprotected for days).
            // Reopen the last level - a new part would get the next part number and no longer map
            // to a TP level - so the loop below places a fresh exit order for what is left.
            if (openLevelIndexes.Count == 0)
            {
                decimal remaining = position.Quantity - position.RemainingDust;
                int reopenLevel = TakeProfitLevelToReopen(takeProfitPartsByLevel, levels.Count, remaining, Symbol.QuantityMinimum);
                if (reopenLevel >= 0)
                {
                    CryptoPositionPart reopenPart = takeProfitPartsByLevel[reopenLevel];
                    reopenPart.CloseTime = null;
                    UpdateRow(reopenPart);
                    openLevelIndexes.Add(reopenLevel);
                    GlobalData.AddTextToLogTab($"{Symbol.Name} reopening TP{reopenLevel + 1}: {remaining.ToString0()} {Symbol.Base} left without an exit order " +
                        "(a DCA and the exit order filled in the same candle)");
                }
            }

            if (openLevelIndexes.Count > 0)
            {
                // Always create a separate take profit part per level (if it didn't exist yet)
                foreach (int i in openLevelIndexes)
                {
                    if (!takeProfitPartsByLevel.ContainsKey(i))
                        takeProfitPartsByLevel[i] = PositionTools.ExtendPosition(Database, position, CryptoPartPurpose.TakeProfit, position.Interval!,
                            position.Strategy, 0, GlobalData.Clock.UtcNow);
                }

                decimal openFractionSum = openLevelIndexes.Sum(i => levels[i].Factor);
                int lastOpenIndex = openLevelIndexes[^1];

                // Splits the CURRENT remaining position quantity across the still-open levels, weighted
                // by their configured share. Re-normalizing the fractions against the live (shrinking
                // when a sibling level fills, or growing on a DCA) quantity keeps each already-open
                // level's absolute target stable - only the last open level absorbs the exact
                // remainder/dust, same role the single combined TP order used to have.
                List<(int Level, CryptoPositionPart Part, decimal Price, decimal Quantity)> ComputeTargets()
                {
                    decimal allocated = 0;
                    List<(int, CryptoPositionPart, decimal, decimal)> result = [];
                    foreach (int i in openLevelIndexes)
                    {
                        CryptoPositionPart part = takeProfitPartsByLevel[i];
                        decimal quantity;
                        if (i == lastOpenIndex)
                            quantity = position.Quantity - allocated; // remainder, absorbs dust/rounding
                        else
                        {
                            decimal fraction = openFractionSum > 0 ? levels[i].Factor / openFractionSum : 0;
                            quantity = (position.Quantity * fraction).Clamp(Symbol.QuantityMinimum, Symbol.QuantityMaximum, Symbol.QuantityTickSize);
                            allocated += quantity;
                        }
                        decimal price = CalculateTpPrice(position, levels[i].Percentage);
                        result.Add((i, part, price, quantity));
                    }
                    return result;
                }

                List<(int Level, CryptoPositionPart Part, decimal Price, decimal Quantity)> targets = ComputeTargets();
                (decimal? stop, decimal? limit) sl = CalculateSlPrices(position);
                // A trailing last take profit gets its own stop; every other level keeps the shared one
                TakeProfitTrail trail = ApplyTakeProfitTrail(position, levels.Count - 1, targets);
                (decimal? stop, decimal? limit) StopFor(int level)
                    => level == levels.Count - 1 && trail.Stop.HasValue && ProfitLockCalculator.Tightens(position.Side, trail.Stop.Value, sl.stop)
                        ? (trail.Stop, trail.Limit)
                        : sl;

                bool anyChange = false;
                Dictionary<int, bool> hadExistingOrder = [];
                decimal tickSize = Symbol.PriceTickSize;
                foreach (var t in targets)
                {
                    CryptoPositionStep? order = PositionTools.FindPositionPartStep(t.Part, takeProfitOrderSide, false);
                    hadExistingOrder[t.Level] = order != null;
                    (decimal? levelStop, decimal? levelLimit) = StopFor(t.Level);
                    if (order == null
                        || TakeProfitQuantityMoved(order.Quantity, t.Quantity, Symbol.Exchange.TradingType, Symbol.QuantityTickSize)
                        || PriceMoved(order.Price, t.Price, tickSize)
                        || PriceMoved(order.StopPrice, levelStop, tickSize)
                        || PriceMoved(order.StopLimitPrice, levelLimit, tickSize))
                    {
                        if (order != null)
                            GlobalData.AddTextToLogTab($"{Symbol.Name} SELL correction TP{t.Level + 1}: {order.Price:N6} to {t.Price.ToString0()}");
                        anyChange = true;
                    }
                }

                long profReplaceStart = Stopwatch.GetTimestamp();
                profTpCompute = profReplaceStart - profTpStart;
                bool cancelFailed = false;
                if (anyChange)
                {
                    profReplaced = true;
                    // Cancel all open take profit orders (across every level)
                    if (await CancelAllOrders(position, takeProfitOrderSide))
                    {
                        // Calculate the BE price (without the previous commission for the TP order)
                        TradeTools.CalculateProfitAndBreakEvenPrice(position);
                        targets = ComputeTargets();
                        sl = CalculateSlPrices(position);
                        trail = ApplyTakeProfitTrail(position, levels.Count - 1, targets);

                        foreach (var t in targets)
                        {
                            string text = hadExistingOrder.GetValueOrDefault(t.Level) ? $"modifying TP{t.Level + 1} " : $"placing TP{t.Level + 1} ";
                            (decimal? levelStop, decimal? levelLimit) = StopFor(t.Level);

                            // And place the take profit order for this level (last open level minimizes dust)
                            await TradeTools.PlaceTakeProfitOrderAtPrice(Database, position, t.Part,
                                t.Price, levelStop, levelLimit, LastCandle1mCloseTimeDate, text, t.Quantity, includeDust: t.Level == lastOpenIndex);
                        }

                        // The trailing level was placed at a parked price; show the real target
                        if (trail.TargetPrice.HasValue)
                        {
                            position.ProfitPrice = trail.TargetPrice.Value;
                            UpdateRow(position);
                        }
                    }
                    else
                    {
                        GlobalData.AddErrorToLogTab($"Monitor {Symbol.Name} not all orders could be removed!!!! (partial filled or error?)");
                        cancelFailed = true;
                    }
                }

                long profTriggersStart = Stopwatch.GetTimestamp();
                profTpReplace = profTriggersStart - profReplaceStart;
                if (!cancelFailed)
                {
                    decimal? nearestDca = FindNearestUnfilledDcaPrice(position);
                    // Wake up on the nearest real target: the parked price of a trailing level is not
                    // one, its wake-up is the price that arms or moves the trail. On the other side the
                    // tightest stop counts, which is the trail once it is above the shared stop.
                    decimal nearestTp = NearestTakeProfitPrice(position.Side, targets, levels.Count - 1, trail);
                    (decimal? nearestStop, _) = StopFor(levels.Count - 1);
                    UpdateTriggerPrices(position, nearestTp, nearestStop ?? sl.stop, nearestDca);
                }
                profTriggers = Stopwatch.GetTimestamp() - profTriggersStart;
            }
            else
                profTpCompute = Stopwatch.GetTimestamp() - profTpStart;
        }
        else if (position.Status == CryptoPositionStatus.Waiting)
        {
            long profWaitingStart = Stopwatch.GetTimestamp();
            UpdateTriggerPricesForWaiting(position);
            profTriggers = Stopwatch.GetTimestamp() - profWaitingStart;
        }

        PipelineProfiler.RecordHandlePosition(profEntryDca, profTpCompute, profTpReplace, profTriggers, profReplaced);
    }


    internal static void UpdateTriggerPricesForWaiting(CryptoPosition position)
    {
        CryptoOrderSide entryOrderSide = position.GetEntryOrderSide();
        CryptoPositionStep? entryStep = null;
        foreach (var part in position.PartList.Values)
        {
            if (part.Purpose == CryptoPartPurpose.Entry && !part.CloseTime.HasValue)
            {
                entryStep = PositionTools.FindPositionPartStep(part, entryOrderSide, false);
                break;
            }
        }

        if (entryStep == null || entryStep.Status != CryptoOrderStatus.New)
            return;

        if (entryStep.OrderType == CryptoOrderType.Market)
            return;

        bool isLong = position.Side == CryptoTradeSide.Long;

        if (entryStep.OrderType == CryptoOrderType.Limit)
        {
            if (isLong)
            {
                position.TriggerPriceBottom = entryStep.Price;
                position.TriggerPriceTop = decimal.MaxValue;
            }
            else
            {
                position.TriggerPriceTop = entryStep.Price;
                position.TriggerPriceBottom = 0;
            }
        }
        else if (entryStep.OrderType == CryptoOrderType.StopLimit && entryStep.StopPrice.HasValue)
        {
            if (isLong)
            {
                position.TriggerPriceTop = entryStep.StopPrice.Value;
                position.TriggerPriceBottom = entryStep.Price;
            }
            else
            {
                position.TriggerPriceBottom = entryStep.StopPrice.Value;
                position.TriggerPriceTop = entryStep.Price;
            }
        }
    }


    /// <summary>
    /// Which take profit level has to be reopened because the position still holds coins while every
    /// level has been filled, or -1 when nothing has to happen. That situation only arises when a DCA
    /// and the exit order fill in the same candle (see HandlePosition). The last level is the one to
    /// reopen: it is the level that absorbs the remainder anyway. A level without a part is already
    /// open (HandlePosition creates the part), so nothing is reopened as long as one of those exists,
    /// and a remainder below the minimum order quantity cannot be sold, so it is left to the position
    /// close in TradeTools.
    /// </summary>
    internal static int TakeProfitLevelToReopen(IReadOnlyDictionary<int, CryptoPositionPart> takeProfitPartsByLevel,
        int levelCount, decimal remainingQuantity, decimal quantityMinimum)
    {
        if (levelCount <= 0)
            return -1;
        if (remainingQuantity <= 0 || remainingQuantity < quantityMinimum)
            return -1;

        for (int i = 0; i < levelCount; i++)
        {
            if (!takeProfitPartsByLevel.TryGetValue(i, out CryptoPositionPart? part) || !part.CloseTime.HasValue)
                return -1; // this level is still open, HandlePosition takes care of it
        }
        return levelCount - 1;
    }


    internal static bool ShouldRunHandlePosition(CryptoPosition position, decimal candleHigh, decimal candleLow)
    {
        if (position.TriggerPriceTop == null && position.TriggerPriceBottom == null)
            return true;
        if (position.TriggerPriceTop != null && candleHigh >= position.TriggerPriceTop.Value)
            return true;
        if (position.TriggerPriceBottom != null && candleLow <= position.TriggerPriceBottom.Value)
            return true;
        return false;
    }


    /// <summary>
    /// The price fence above, plus the one reason to look at a position that has nothing to do with
    /// price: its maximum duration has run out.
    /// <para>
    /// There are TWO gates between a candle and a repriced order, and both have to agree.
    /// CandleCanMovePosition decides whether the replay descends into the minute candles at all;
    /// this one decides whether the orders are recomputed once it has. Teaching only the first one
    /// about the deadline is not enough, and it fails in a way that looks like it works: measured on
    /// runs 436-438 (28-08-2026) a "7 day" limit still left positions running 36.8 days and a
    /// "30 day" limit changed nothing whatsoever, because the exit order was only ever repriced on a
    /// candle that happened to reach a trigger - which is exactly what the walked-away positions the
    /// rule exists for do not do.
    /// </para>
    /// </summary>
    internal static bool ShouldRunHandlePosition(CryptoPosition position, decimal candleHigh,
        decimal candleLow, DateTime now)
    {
        if (IsPastMaxDuration(position, now))
            return true;
        if (position.ExitRequested)
            return true;
        if (KeltnerPsarStepDue(position, CandleTime.FromDateTime(now)))
            return true;
        return ShouldRunHandlePosition(position, candleHigh, candleLow);
    }


    internal static void UpdateTriggerPrices(CryptoPosition position, decimal nearestTpPrice, decimal? slStop, decimal? nearestDcaPrice = null)
    {
        bool isLong = position.Side == CryptoTradeSide.Long;

        // Favorable side: nearest TP, capped by profit-lock threshold if applicable
        decimal favorablePrice = nearestTpPrice;
        // The protections armed by a take profit fill need no boundary of their own: the nearest TP
        // already is the price that moves their stop.
        if (GlobalData.Settings.Trading.MoveSlToBreakEven && position.BreakEvenPrice > 0
            && !ProfitLockCalculator.IsArmedByTakeProfit(GlobalData.Settings.Trading.MoveSlToBreakEvenMethod))
        {
            int multiplier = isLong ? +1 : -1;
            decimal boundary = 0;

            if (!position.SlMovedToBreakEven)
            {
                // Not armed yet: wake up on the candle that reaches the trigger.
                decimal lockPct = GlobalData.Settings.Trading.MoveSlToBreakEvenPercentage;
                boundary = ProfitLockCalculator.TriggerPrice(position.Side, position.BreakEvenPrice, lockPct);
            }
            else if (GlobalData.Settings.Trading.MoveSlToBreakEvenMethod == CryptoProfitLockMethod.TrailingPercentage
                     && position.TrailingStopPrice > 0)
            {
                // Armed and trailing: the stop has to move on every new extreme, so the boundary is
                // the price that would move it - anything short of that leaves the stop untouched
                // and HandlePosition can be skipped exactly as before.
                boundary = ProfitLockCalculator.PriceThatMovesTrailingStop(position.Side,
                    position.TrailingStopPrice, GlobalData.Settings.Trading.MoveSlToBreakEvenTrailPercentage);
            }

            if (boundary > 0)
            {
                if (isLong)
                    favorablePrice = Math.Min(favorablePrice, boundary);
                else
                    favorablePrice = Math.Max(favorablePrice, boundary);
            }
        }

        // Unfavorable side: the nearest of SL and unfilled DCA (closer to current price)
        decimal? unfavorablePrice = slStop;
        if (nearestDcaPrice != null)
        {
            if (unfavorablePrice == null)
                unfavorablePrice = nearestDcaPrice;
            else if (isLong)
                unfavorablePrice = Math.Max(unfavorablePrice.Value, nearestDcaPrice.Value);
            else
                unfavorablePrice = Math.Min(unfavorablePrice.Value, nearestDcaPrice.Value);
        }

        if (isLong)
        {
            position.TriggerPriceTop = favorablePrice;
            position.TriggerPriceBottom = unfavorablePrice;
        }
        else
        {
            position.TriggerPriceBottom = favorablePrice;
            position.TriggerPriceTop = unfavorablePrice;
        }
    }



    public async Task CheckThePosition(CryptoPosition position)
    {
        // Pauzeren vanwege de trading regels of te lage barometer
        CheckPauseBecauseOfTradingRules();

        // Profiling: sub-breakdown of the positionCheck bucket's "other" path (see PipelineProfiler).
        // Runs on every candle that has an open position (not gated behind ForceCheckPosition like
        // CalculatePositionResultsViaOrders), so this is the candidate for the bulk of positionCheck.
        long profCancelStart = Stopwatch.GetTimestamp();
        long profDcaTicks = 0;
        long profHandleTicks = 0;

        //Monitor.Enter(position);
        try
        {
            // Verwijder orders voor verschillende redenenen (timeout, barometer, tradingrules, positie gesloten, reposition enzovoort)
            await CancelOrdersIfClosedOrTimeoutOrReposition(position);
            long profDcaStart = Stopwatch.GetTimestamp();
            long profCancelTicks = profDcaStart - profCancelStart;

            if (!position.CloseTime.HasValue)
            {
                // Statistics for the grid: the lowest and highest price since the signal
                // Moved on 18-11-2026 to UpdatePositionStatistics: this method only runs on a candle
                // that can move the position, and not at all once the take profit filled
                //SignalStatistics.UpdatePosition(position, LastCandle1m.Low, LastCandle1m.High);

                // Process any signal-based DCA that the candle thread queued up
                ProcessPendingDcaSignal(position);

                // Een DCA op een bestaande positie altijd direct toestaan, ook tijdens een
                // marktbrede TradingRules-pauze (bv. snelle BTC-beweging) - alleen nieuwe
                // entries worden door die pauze geblokkeerd, niet het bijkopen op een lopende positie.
                await CheckAddDcaFixedPercentage(position);
                long profHandleStart = Stopwatch.GetTimestamp();
                profDcaTicks = profHandleStart - profDcaStart;

                // Plaats of modificeer de buy of sell orders + optionele LockProfits.
                // Gate: skip when the candle stays inside the trigger boundaries (TP/SL
                // prices only change on order fills, settings changes, or profit-lock —
                // all of which invalidate the triggers via ForceCheckPosition or above).
                if (ShouldRunHandlePosition(position, LastCandle1m.High, LastCandle1m.Low, LastCandle1mCloseTimeDate))
                    await HandlePosition(position);
                profHandleTicks = Stopwatch.GetTimestamp() - profHandleStart;
            }
            else
            {
                profDcaTicks = Stopwatch.GetTimestamp() - profDcaStart;
            }

            PipelineProfiler.RecordCheckPositionPhases(
                cancel: profCancelTicks,
                dca: profDcaTicks,
                handle: profHandleTicks);
        }
        finally
        {
            //Monitor.Exit(position);
        }
    }


    /// <summary>
    /// True when this candle can move the position: it reaches one of the trigger prices, the
    /// triggers are unknown, a check was forced, or a waiting entry has run past its timeout.
    /// Only when this is false can the whole order/position handling be skipped.
    ///
    /// Static so the replay can ask the same question about a base candle before deciding whether
    /// to descend into the underlying minute candles.
    /// </summary>
    public static bool CandleCanMovePosition(CryptoPosition position, CryptoCandle candle, CandleTime candleCloseTime)
    {
        if (position.TriggerPriceTop == null || position.TriggerPriceBottom == null)
            return true;
        if (position.ForceCheckPosition)
            return true;
        if (candle.High >= position.TriggerPriceTop.Value || candle.Low <= position.TriggerPriceBottom.Value)
            return true;

        // (a standing entry has no time limit, see StrategyRegistration.StandingEntry)
        if (position.Status == CryptoPositionStatus.Waiting && position.Interval != null
            && !RegisterAlgorithms.HasStandingEntry(position.Strategy))
        {
            DateTime timeoutAt = position.CreateTime.AddMinutes(
                GlobalData.Settings.Trading.EntryRemoveTime * position.Interval.Duration);
            if (candleCloseTime.ToDateTime() >= timeoutAt)
                return true;
        }

        // A position past its maximum duration has to be looked at even on a candle that reaches
        // no trigger price - that is the whole point of the deadline, and those candles are exactly
        // the quiet ones this gate would otherwise skip.
        if (IsPastMaxDuration(position, candleCloseTime.ToDateTime()))
            return true;

        // The Keltner/PSAR profit lock moves on the close of a position-interval candle, quiet or not
        if (KeltnerPsarStepDue(position, candleCloseTime))
            return true;

        // Same reasoning for a strategy that asked for the exit: the candle that follows the cross
        // back is as likely as not a quiet one.
        if (position.ExitRequested)
            return true;

        // And for a standing entry the strategy withdrew
        if (IsEntryWithdrawn(position))
            return true;

        // The profit exit is asked on every minute close: on the best price of the candle one of its
        // minutes may be due
        if (position.Status == CryptoPositionStatus.Trading && !position.CloseTime.HasValue
            && ProfitExitDue(position, position.Side == CryptoTradeSide.Long ? candle.High : candle.Low, candleCloseTime.ToDateTime()))
            return true;

        return false;
    }


    /// <summary>
    /// Order handling for ONE candle: fill what fills, then let the position react — placing the
    /// take profit / DCA / stop loss and recalculating the trigger prices. Deliberately without the
    /// signal side (SignalPrepare/SignalExecute), which stays on the base interval.
    ///
    /// This is what the replay calls per minute candle once a base candle turns out to touch a
    /// trigger. Handling the fill on the coarse candle instead would stamp it at the END of that
    /// candle, so every follow-up order would only start existing minutes later — that is what made
    /// a 5m run miss a take profit a 1m run did take.
    /// </summary>
    public async Task ProcessOrdersAsync()
    {
        var exchange = GlobalData.ActiveExchange!;
        if (!PositionTools.HasAnyPosition(exchange, Symbol))
            return;

        // The price statistics of this minute, around the fills (see UpdatePositionStatistics)
        List<CryptoPosition> notFilledYet = UpdatePositionStatistics(PositionTools.PositionsOf(exchange, Symbol), LastCandle1m);

        if (GlobalData.Settings.Trading.TradeVia != CryptoTradeVia.RealTrading)
            await PaperTrading.PaperTradingCheckOrders(Database, exchange, Symbol, LastCandle1m, BaseIntervalDuration);

        UpdatePositionStatistics(notFilledYet, LastCandle1m);

        // Re-lookup: the fill cascade may have closed or replaced the position.
        foreach (CryptoPosition position in PositionTools.PositionsOf(exchange, Symbol))
        {
            CheckProfitExit(position);
            await GlobalData.ThreadCheckPosition!.AddToQueue(position);
        }
    }


    /// <summary>
    /// The lowest and highest price of a position since its entry filled (PriceMin/PriceMax and
    /// their percentages of the signal price), fed with one candle. Called twice per candle, around
    /// the fills: first for every position, before the orders fill, so the candle that fills the
    /// take profit and closes the position still counts; then again with the positions that had
    /// not filled anything before, so the candle that fills the entry counts too. A position whose
    /// entry has not filled is skipped by SignalStatistics.UpdatePosition itself.
    ///
    /// Before 18-11-2026 this ran inside CheckThePosition, only on candles that reached a trigger
    /// price and never on the take-profit candle, so a position closed at +1% could show a
    /// maximum of 0%. Returns the positions that had not filled their entry yet.
    /// </summary>
    internal static List<CryptoPosition> UpdatePositionStatistics(IEnumerable<CryptoPosition> positions, CryptoCandle candle)
    {
        List<CryptoPosition> notFilledYet = [];
        foreach (CryptoPosition position in positions)
        {
            if (position.Invested > 0)
                SignalStatistics.UpdatePosition(position, candle.Low, candle.High);
            else
                notFilledYet.Add(position);
        }
        return notFilledYet;
    }


    /// <summary>
    /// Set by the replay when the orders of this base candle were already handled per minute
    /// candle. The pipeline then skips its own order handling — redoing it on the coarse candle
    /// would fill at coarse-candle prices and stamp it at the end of the candle.
    /// </summary>
    public bool OrdersAlreadyProcessed { get; set; }


    // Handed from PrepareCandleAsync to TradeCandleAsync. False when the first half returned early
    // or failed, in which case the original single method did nothing more either.
    private bool tradeStepWanted;
    private bool canSkipPositionProcessing;
    // The positions of the coin whose order handling this candle can skip (see PrepareCandleAsync)
    private readonly HashSet<CryptoPosition> skippablePositions = [];
    private bool skipSignals;
    private long profPrepareStart;
    private long profExecuteStart;
    private long profExecuteTicks;
    private long profTradeTicksBeforeSignals;


    /// <summary>
    /// We have a new candle (for the scanner a 1m interval, emulator can be a higher
    /// interval candle), calculate the signals
    /// <para>
    /// Two halves. <see cref="PrepareCandleAsync"/> touches only this symbol (indicators, order
    /// fills, signals); <see cref="TradeCandleAsync"/> decides on positions and orders, and that
    /// reads state every symbol shares - the free balance and the slots. The live scanner runs them
    /// straight after each other. The emulator runs the first half of all symbols of a minute in
    /// parallel and then the second half one symbol at a time in a fixed order: with both halves
    /// in parallel, whichever thread happened to come first got the last slot or the last free
    /// money, and the same run gave a different result every time (Session2 runs 49 and 71,
    /// 13-10-2026: +5044.78 against +4746.87 on identical settings).
    /// </para>
    /// </summary>
    public async Task NewCandleArrivedAsync()
    {
        await PrepareCandleAsync();
        await TradeCandleAsync();
    }


    /// <summary>
    /// The first half of <see cref="NewCandleArrivedAsync"/>: everything that only reads and writes
    /// this symbol. Order fills do change the shared balance, but only by adding to it, which ends
    /// in the same total whatever the order of the threads.
    /// </summary>
    public async Task PrepareCandleAsync()
    {
        tradeStepWanted = false;
        try
        {
            if (!GlobalData.Settings.Signal.Active ||
                !Symbol.QuoteData!.FetchCandles ||
                Symbol.Status == 0 ||
                !Symbol.LastPrice.HasValue)
                return;

            //GlobalData.Logger.Trace($"SignalCreate.PrepareIndicators.Start {Symbol.Name} {Interval.Name} {Side}");
            //string traceText = LastCandle1m.OhlcText(Symbol, GlobalData.IntervalList[0], Symbol.PriceDisplayFormat, true, false, true);
            //ScannerLog.Logger.Trace($"NewCandleArrivedAsync.Signals " + traceText);

            // Single lookup: reused for the signal skip and the trigger-price check below.
            List<CryptoPosition> ordinaryPositions = PositionTools.OrdinaryPositionsOf(GlobalData.ActiveExchange!, Symbol);
            // Every position on the coin: the ordinary one above first, then the parallel ones of a
            // strategy that may hold several (see PositionTools.PositionListKey). For an ordinary
            // strategy this is the one position above or nothing, and everything below that loops
            // over it does exactly what it did for that single position.
            List<CryptoPosition> positions = PositionTools.PositionsOf(GlobalData.ActiveExchange!, Symbol);
            if (positions.Count == 0)
            {
                // Is the Symbol a new one?
                if (!SymbolTools.CheckNewCoin(Symbol, out string response))
                {
                    if (GlobalData.Settings.Signal.LogSymbolMustExistsDays)
                        GlobalData.AddTextToLogTab($"{Symbol.Name} {response}");
                    if (GlobalData.Settings.General.DebugSignalCreate && (GlobalData.Settings.General.DebugSymbol == Symbol.Name || GlobalData.Settings.General.DebugSymbol == ""))
                        ScannerLog.Logger.Info($"{Symbol.Name} {response}");
                    Symbol.Data.LastCandleSkipped = true;
                    return;
                }

                // Is the volume valid within a certain minimal limit
                // candleStart wants the OPEN time of the candle plus its duration; this passed the
                // close time with duration 1, which describes the NEXT candle.
                if (!Symbol.CheckValidMinimalVolume(LastCandle1m.OpenTime, BaseIntervalDuration, out response))
                {
                    if (GlobalData.Settings.Signal.LogMinimalVolume)
                        GlobalData.AddTextToLogTab($"{Symbol.Name} {response}");
                    if (GlobalData.Settings.General.DebugSignalCreate && (GlobalData.Settings.General.DebugSymbol == Symbol.Name || GlobalData.Settings.General.DebugSymbol == ""))
                        ScannerLog.Logger.Info($"{Symbol.Name} {response}");
                    Symbol.Data.LastCandleSkipped = true;
                    return;
                }

                // Is the price valid within a certain minimal limit
                if (!Symbol.CheckValidMinimalPrice(out response))
                {
                    if (GlobalData.Settings.Signal.LogMinimalPrice)
                        GlobalData.AddTextToLogTab($"{Symbol.Name} {response}");
                    if (GlobalData.Settings.General.DebugSignalCreate && (GlobalData.Settings.General.DebugSymbol == Symbol.Name || GlobalData.Settings.General.DebugSymbol == ""))
                        ScannerLog.Logger.Info($"{Symbol.Name} {response}");
                    Symbol.Data.LastCandleSkipped = true;
                    return;
                }
            }

            // Profiling timestamps. GetTimestamp is a cheap QueryPerformanceCounter read; the totals
            // are only accumulated when PipelineProfiler.Enabled (the emulator turns it on), so the
            // live scanner is unaffected. Splits this method into indicators / algorithms / trade
            // handling / position-finished check so we can see where the dominant pipeline cost sits.
            profPrepareStart = Stopwatch.GetTimestamp();

            // Alway's calculate the indicators, queue the fvg and dlz zones etc
            await SignalPrepare.ExecuteAsync(Symbol, LastCandle1m, LastCandle1mCloseTime);
            Symbol.Data.LastCandleSkipped = false;
            profExecuteStart = Stopwatch.GetTimestamp();

            // The strategy's own way out, asked on every close of the position's interval. Before the
            // skip decision below, because a requested exit has to force the position through it.
            foreach (CryptoPosition position in positions)
                CheckStrategyExit(position);

            // The take profit of a strategy that moves it with the market, on the same closes
            foreach (CryptoPosition position in positions)
                CheckStrategyTakeProfit(position);

            // The same door when the whole market turned against the position since its entry
            foreach (CryptoPosition position in positions)
                CheckMarketExit(position);

            //GlobalData.Logger.Trace($"NewCandleArrivedAsync.Positions " + traceText);

            // When a position exists and the candle stays inside the known TP/SL/DCA
            // boundaries, order simulation and position processing can be skipped entirely.
            canSkipPositionProcessing = false;
            skippablePositions.Clear();
            foreach (CryptoPosition position in positions)
            {
                bool canSkipThisPosition = false;
                Interlocked.Increment(ref PipelineProfiler.SkipHasPosition);
                if (position.TriggerPriceTop == null || position.TriggerPriceBottom == null)
                    Interlocked.Increment(ref PipelineProfiler.SkipTriggersNull);
                else if (position.ForceCheckPosition)
                    Interlocked.Increment(ref PipelineProfiler.SkipForceCheck);
                else if (LastCandle1m.High >= position.TriggerPriceTop.Value
                      || LastCandle1m.Low <= position.TriggerPriceBottom.Value)
                    Interlocked.Increment(ref PipelineProfiler.SkipPriceOutside);
                // The reasons to look at a position that have nothing to do with price, the same ones
                // CandleCanMovePosition and ShouldRunHandlePosition know. This gate did not, so on a 1m
                // base the maximum duration never fired on a quiet candle: run 1765 (limit 14 days)
                // kept positions open for 21.7 and 30 days without a single repricing.
                else if (NeedsAttentionRegardlessOfPrice(position, LastCandle1mCloseTime))
                    Interlocked.Increment(ref PipelineProfiler.SkipForceCheck);
                else
                {
                    Interlocked.Increment(ref PipelineProfiler.SkipSuccess);
                    canSkipThisPosition = true;
                }

                // (a standing entry has no time limit, see StrategyRegistration.StandingEntry)
                if (canSkipThisPosition && position.Status == CryptoPositionStatus.Waiting
                    && !RegisterAlgorithms.HasStandingEntry(position.Strategy))
                {
                    var interval = position.Interval;
                    if (interval != null)
                    {
                        var timeoutAt = position.CreateTime.AddMinutes(
                            GlobalData.Settings.Trading.EntryRemoveTime * interval.Duration);
                        if (LastCandle1mCloseTimeDate >= timeoutAt)
                            canSkipThisPosition = false;
                    }
                }

                if (canSkipThisPosition)
                    skippablePositions.Add(position);
            }
            // The order handling below is for the whole coin, so it can only be skipped when every
            // position on it can (with a single position: exactly when that one can)
            canSkipPositionProcessing = positions.Count > 0 && skippablePositions.Count == positions.Count;

            // The price statistics of every position on every candle, quiet ones included, and
            // before the fills so the candle that fills the take profit counts. When the replay
            // already handled this base candle per minute, ProcessOrdersAsync did it per minute.
            List<CryptoPosition> notFilledYet = OrdersAlreadyProcessed ? [] : UpdatePositionStatistics(positions, LastCandle1m);

            // Orders first, signals after. An order this candle fills changes the position (Waiting
            // becomes Trading), and that is what decides whether the signal work is needed at all -
            // so it has to have happened before we ask. No second lookup needed: the fill mutates
            // the very object existingPosition points at, and it does not leave PositionList here.
            if (!canSkipPositionProcessing)
            {
                // Simulate Trade indien openstaande orders gevuld zijn
                //GlobalData.Logger.Info($"analyze.PaperTradingCheckOrders({Symbol.Name})");
                // Only with a position on the coin (31-12-2026): handing over Database opens the connection,
                // and a coin without a position has no order to check. That was a connection with two PRAGMAs
                // for every coin on every candle, some 40 million in run 3585.
                //if (GlobalData.Settings.Trading.TradeVia != CryptoTradeVia.RealTrading && !OrdersAlreadyProcessed)
                if (positions.Count > 0 && GlobalData.Settings.Trading.TradeVia != CryptoTradeVia.RealTrading && !OrdersAlreadyProcessed)
                    await PaperTrading.PaperTradingCheckOrders(Database, GlobalData.ActiveExchange!, this.Symbol, LastCandle1m, BaseIntervalDuration);
            }

            // An entry this candle filled: the fill candle counts as well
            UpdatePositionStatistics(notFilledYet, LastCandle1m);

            // A position that has been open for a while and stands at a profit. After the fills of this
            // candle (see CheckProfitExit); a position that leaves cannot be skipped any more.
            foreach (CryptoPosition position in positions)
            {
                CheckProfitExit(position);
                if (position.ExitRequested && skippablePositions.Remove(position))
                    canSkipPositionProcessing = false;
            }

            // A standing entry that is still waiting after the fills of this candle: does the strategy
            // still want it on the book? After the fills on purpose - an entry that filled on this
            // candle is a trade by now and is not the strategy's to withdraw any more.
            foreach (CryptoPosition position in positions)
                CheckEntryWithdrawal(position);

            // Only skip signal generation for filled positions (status >= Trading).
            // Waiting (unfilled) positions allow signals so a newer signal can replace them.
            // Only the ordinary position counts here: a strategy with parallel positions has to keep
            // judging the coin while it holds some, its next position comes from a new signal.
            // Since Trading.MaxPositionsPerCoin: skip only once the coin is full and none of its
            // positions is still waiting. With the default of 1 that is the old rule exactly.
            // A position its strategy asked out of (CheckStrategyExit above, on this same candle) does
            // not count: it closes on the next minute, and the signal of the other side belongs to this
            // candle (PositionTools.OccupyingPositionsOf). Filtered here rather than fetched again, the
            // list above is from before the exit check but holds the same position objects.
            List<CryptoPosition> occupyingPositions = PositionTools.LeavingPositionsFreeTheCoin
                ? ordinaryPositions.FindAll(p => !p.ExitRequested)
                : ordinaryPositions;
            skipSignals = occupyingPositions.Count >= PositionTools.MaxPositionsPerCoin
                && !occupyingPositions.Exists(p => p.Status < CryptoPositionStatus.Trading);

            // Also stay quiet for a short while after the last fill on this symbol. Closing a
            // position IS a fill (take profit or stop loss), so this covers the case where the
            // position just disappeared from PositionList - which, depending on the base interval,
            // may or may not already have happened by the time we get here.
            if (!skipSignals && Symbol.LastTradeDate.HasValue
                && Symbol.LastTradeDate.Value.AddMinutes(GlobalData.Settings.Trading.SignalCooldownAfterTradeTime) > LastCandle1mCloseTimeDate)
                skipSignals = true;

            // Calculate signals and touch of the dlz and fvg zones
            long profSignalExecuteStart = Stopwatch.GetTimestamp();
            if (!skipSignals)
                await SignalExecute.ExecuteAsync(Symbol, LastCandle1mCloseTime);

            // The execute bucket is SignalExecute.ExecuteAsync and nothing else (see TradeCandleAsync)
            profExecuteTicks = Stopwatch.GetTimestamp() - profSignalExecuteStart;
            profTradeTicksBeforeSignals = profSignalExecuteStart - profExecuteStart;
            tradeStepWanted = true;
        }
        catch (Exception error)
        {
            // Soms is niet alles goed gevuld en dan krijgen we range errors e.d.
            ScannerLog.Logger.Error(error, "");
            GlobalData.AddErrorToLogTab($"{Symbol.Name} error Monitor {error.Message}");
        }
    }


    /// <summary>
    /// The second half of <see cref="NewCandleArrivedAsync"/>: open, extend and handle the position.
    /// Reads the free balance and the slots, so the emulator runs it one symbol at a time.
    /// </summary>
    public async Task TradeCandleAsync()
    {
        if (!tradeStepWanted)
            return;
        tradeStepWanted = false;
        try
        {
            long profTradeStart = Stopwatch.GetTimestamp();

            // Pause because of trading rules or low barometer
            CheckPauseBecauseOfTradingRules();

            // Stepping in runs REGARDLESS of the trigger-price skip. That skip guards the ORDER
            // handling - it states that no order can have been touched by this candle - but the
            // step-in asks something else entirely: should a waiting, unfilled position be replaced
            // by a newer signal? That question does not depend on whether an order was touched.
            //
            // Keeping it inside the skip tied the answer to how much of the market the base candle
            // covers. Replacing needs the trigger price to be reached without the order filling,
            // which happens at exactly the entry price (the trigger uses <=, the fill uses <). On a
            // 15m run the candle spans the whole quarter and closes on the quarter boundary, so
            // both conditions meet; on a 1m run the candle at that same boundary only covers the
            // final minute, so they never do. Same market, five times as many replacements.
            //
            //TODO: Reuse the preparedIndicatorDataList in the CreateOrExtendPositionAsync?
            // Open or extend a position
            //if (signalList.Count > 0) // alway's?
            if (!skipSignals)
                await CreateOrExtendPositionAsync();
            long profPositionCheckStart = Stopwatch.GetTimestamp();

            // Check the positions
            // Profiling: dedicated wrap of exactly this statement, as a cross-check against the
            // positionCheck bucket below (which times the same statement via subtraction) — the two
            // totals should match.
            long profAddToQueueStart = Stopwatch.GetTimestamp();

            // Re-lookup: the position may have been created or replaced during
            // CreateOrExtendPositionAsync. When the minute candles already handled the orders, only
            // a position created just now still needs this — an existing one has been reacting per
            // minute all along.
            //
            // Outside the trigger-price skip, for the same reason CreateOrExtendPositionAsync is:
            // this is where a freshly created position gets its entry order PLACED. The skip is
            // about the OLD position's trigger prices, so on a base interval whose candle happened
            // to stay inside them the step above created the position and this line then refused to
            // place its order - which arrived a base candle later, at whatever the price was by
            // then. Two runs, same decision at the same minute, different entry price.
            //
            // Per position since parallel positions exist (23-10-2026): a coin can hold several, and
            // only the ones that can move on this candle go on the queue. A position created just now
            // is not among the skippable ones of PrepareCandleAsync and is waiting anyway.
            foreach (CryptoPosition currentPosition in PositionTools.PositionsOf(GlobalData.ActiveExchange!, Symbol))
            {
                if ((!skippablePositions.Contains(currentPosition) || currentPosition.Status == CryptoPositionStatus.Waiting)
                    && (!OrdersAlreadyProcessed || currentPosition.Status == CryptoPositionStatus.Waiting))
                    await GlobalData.ThreadCheckPosition!.AddToQueue(currentPosition);
            }
            PipelineProfiler.RecordAddToQueue(Stopwatch.GetTimestamp() - profAddToQueueStart);

            // The execute bucket is SignalExecute.ExecuteAsync and nothing else. It used to run from
            // the end of SignalPrepare to profTradeStart, which also covered CheckStrategyExit, the
            // skip decision and PaperTradingCheckOrders: in run 1620 that was 98% of a sub-bucket
            // labelled "barometer + loop", and whoever optimised on it looked in the wrong place
            // (open point 87). Those three now count as trade, where they belong.
            // Trade is measured in two pieces since the split into PrepareCandleAsync and
            // TradeCandleAsync: in the emulator the wait between the two halves is not this symbol's work.
            PipelineProfiler.Record(
                prepare: profExecuteStart - profPrepareStart,
                execute: profExecuteTicks,
                trade: profTradeTicksBeforeSignals + (profPositionCheckStart - profTradeStart),
                positionCheck: Stopwatch.GetTimestamp() - profPositionCheckStart);

            //GlobalData.Logger.Trace($"NewCandleArrivedAsync.Clean " + traceText);

            // Remove old candles or CandleData
            // Profiling: this tail previously ran AFTER PipelineProfiler.Record above, so it fell
            // outside every bucket.
            //
            // Skipped in emulator mode — the comment here used to claim that was already the case
            // while the guard was missing, and it did real damage. CleanCandleDataAsync trims each
            // CandleList back to GetCandleFetchStart, which for 1m is InitialCandleCountFetch
            // (1450 candles once the barometer has been calculated). SignalCreate's 24-hour change
            // looks back 1441 candles, so the margin is nine candles and in practice the lookup
            // failed; it then silently fell back to the OLDEST candle in the list via
            // TryGetFirstCandle, producing a wrong 24-hour change that differed per run because the
            // trim happened at different moments. A replay owns its own memory management: the
            // TickRunner prunes between chunks using IndicatorWarmup.WarmupDepth, which reserves
            // the full day plus barometer window for 1m.
            long profCleanCandleStart = Stopwatch.GetTimestamp();
            if (!GlobalData.IsEmulatorMode && Symbol.Data.ZoneLock.CurrentCount > 0)
                await CandleTools.CleanCandleDataAsync(Symbol, LastCandle1mCloseTime);
            PipelineProfiler.RecordCleanCandle(Stopwatch.GetTimestamp() - profCleanCandleStart);

            //GlobalData.Logger.Trace($"NewCandleArrivedAsync.Done " + traceText);
        }
        catch (Exception error)
        {
            // Soms is niet alles goed gevuld en dan krijgen we range errors e.d.
            ScannerLog.Logger.Error(error, "");
            GlobalData.AddErrorToLogTab($"{Symbol.Name} error Monitor {error.Message}");
        }
    }

}