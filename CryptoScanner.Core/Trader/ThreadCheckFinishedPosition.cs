using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Exchange.Altrady;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal;

using System.Diagnostics;

namespace CryptoScanner.Core.Trader;


public class ThreadCheckFinishedPosition
{
    private readonly SemaphoreSlim QueueSemaphore = new(1);
    private readonly CancellationTokenSource cancellationToken = new();
    private readonly Dictionary<string, (CryptoPosition position, string? orderId, CryptoOrderStatus? status)> Queue = [];

    // Reused DB connection(s) for the emulator's per-candle position checks (see AddToQueue). ONE PER
    // THREAD: serial replay reuses a single connection; parallel replay (TickRunner.RunParallel) runs the
    // symbol pipeline on several worker threads at once, and a SQLite connection is not thread-safe, so
    // each thread gets its own. trackAllValues lets CloseEmulatorConnection dispose them all at run end.
    private ThreadLocal<CryptoDatabase> _emulatorDatabase = NewEmulatorDatabase();

    private static ThreadLocal<CryptoDatabase> NewEmulatorDatabase() => new(OpenDatabase, trackAllValues: true);


    public void Stop()
    {
        cancellationToken.Cancel();
        CloseEmulatorConnection();
        GlobalData.AddTextToLogTab("Stop position check finished handler");
    }

    /// <summary>
    /// Releases the reused emulator connection(s) — one per worker thread (see <see cref="AddToQueue"/>).
    /// Called at the END of an emulator run (EmulatorDb.FinishRun), when the parallel replay has finished
    /// so no thread is using them, so the DB file is not left with an open handle: the emulator deletes
    /// the file on a Reset, which fails on Windows while a handle is open, and a stale handle would point
    /// at the recreated file. A fresh (empty) set is installed for the next run.
    /// </summary>
    public void CloseEmulatorConnection()
    {
        ThreadLocal<CryptoDatabase> previous = _emulatorDatabase;
        _emulatorDatabase = NewEmulatorDatabase();
        foreach (CryptoDatabase database in previous.Values)
            database.Dispose();
        previous.Dispose();
    }

    public async Task AddToQueue(CryptoPosition position, string? orderId = null, CryptoOrderStatus? status = null)
    {
        if (GlobalData.IsEmulatorMode)
        {
            // Opening a fresh CryptoDatabase (connection + PRAGMA setup) on every call dominated the run
            // profile (positionCheck was ~52% of the pipeline). Reuse a per-thread connection instead:
            // .Value opens one on first use on this thread and returns the same one afterwards. Per-thread
            // (not one shared) because parallel replay runs this on several worker threads concurrently.
            await ProcessPosition(_emulatorDatabase.Value!, position, orderId, status);
        }
        else
        {

            await QueueSemaphore.WaitAsync();
            try
            {
                ////await position.ProcessPositionSemaphore.WaitAsync();
                //try
                //{
                //var bla = Queue.Contains(position);
                //var isPresent = Queue.Any(d => d.position == position);
                //if (Queue.Any(d => d.position == position)) //Dupes.ContainsKey(position.Symbol.Name))
                // Keyed like the position list (PositionTools.PositionListKey): symbol#id for every
                // position since 24-10-2026, so a coin with several positions does not merge them into one
                string queueKey = PositionTools.PositionListKey(position);
                if (Queue.TryGetValue(queueKey, out (CryptoPosition position, string? orderId, CryptoOrderStatus? status) foundPosition))
                {
                    if (status.HasValue)
                        foundPosition.status = status;
                    if (orderId != null)
                        foundPosition.orderId = orderId;
                    // ValueTuple is a struct: TryGetValue returned a copy, so write the merged
                    // orderId/status back into the queue or the update is silently lost.
                    Queue[queueKey] = foundPosition;
                    ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: Positie {position.Symbol.Name} duplicate {position.Status} check={position.ForceCheckPosition} {position.DelayUntil} {orderId} {status}");
                    return;
                }
                //}
                //finally
                //{
                //    //ProcessPositionSemaphore.Release();
                //}

                //Queue.Add((position, orderId, status));
                _ = Queue.TryAdd(queueKey, (position, orderId, status));
            }
            finally
            {
                QueueSemaphore.Release();
            }
        }
    }

    private static CryptoDatabase OpenDatabase()
    {
        var database = new CryptoDatabase();
        database.Open();
        return database;
    }


    //private static async Task<bool> UpdatePositionStatisticsAsync(CryptoPosition position)
    //{
    //    if (position.CloseTime == null && GlobalData.IsEmulatorMode)
    //    {
    //        CryptoSymbolInterval symbolInterval = position.Symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
    //        if (symbolInterval.CandleList.Count > 0)
    //        {
    //            // Lock to avoid problems
    //            CryptoCandle candle;
    //            await position.Symbol.Data.CandleLock.WaitAsync();
    //            try
    //            {
    //                candle = symbolInterval.CandleList.Values.Last(); // todo, not working for emulator!
    //            }
    //            finally
    //            {
    //                position.Symbol.Data.CandleLock.Release();
    //            }


    //            try
    //            {
    //                if (candle.Low < position.PriceMin || position.PriceMin == 0)
    //                {
    //                    position.PriceMin = candle.Low;
    //                    position.PriceMinPerc = (float)(100 * (position.PriceMin / position.SignalPrice - 1));
    //                    return true;
    //                }

    //                if (candle.High > position.PriceMax || position.PriceMax == 0)
    //                {
    //                    position.PriceMax = candle.High;
    //                    position.PriceMaxPerc = (float)(100 * (position.PriceMax / position.SignalPrice - 1));
    //                    return true;
    //                }
    //            }
    //            catch
    //            {
    //                // ignore (sometimes low of high value not set, need locking?)
    //            }
    //        }
    //    }
    //    return false;
    //}



    private async Task PositionReadyCancelAllOrderAndMove(CryptoDatabase database, CryptoPosition position)
    {
        bool removePosition = true;
        CryptoOrderSide entryOrderSide = position.GetEntryOrderSide();
        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
        {
            foreach (CryptoPositionStep step in part.StepList.Values.ToList())
            {
                if (step.Status == CryptoOrderStatus.New && step.Side == entryOrderSide)
                {
                    string cancelReason = "cancel";
                    ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: {cancelReason}");
                    var (succes, tradeParams) = await TradeTools.CancelOrder(database, position, part, step,
                        GlobalData.Clock.UtcNow, CryptoOrderStatus.PositionClosed, cancelReason);
                    if (!succes)
                    {
                        // nog nooit gezien, maar kan geen kwaad
                        ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: {cancelReason} failed");
                        ExchangeBase.Dump(position, succes, tradeParams, "DCA ORDER ANNULEREN NIET GELUKT!!! (retry)");
                        position.ForceCheckPosition = true;
                        position.DelayUntil = GlobalData.Clock.UtcNow.AddSeconds(10);
                        await AddToQueue(position); // doe nog maar een keer... Endless loop?
                        removePosition = false;
                    }

                }
            }
        }

        // A closed position passes here twice: CalculatePositionResultsViaOrders queues it once more
        // (DelayUntil + 10s) at the moment it marks it Ready, while the same round already arrives
        // here. The first pass removes it from the position list; the second one found nothing to
        // remove, but it did send the Altrady close a second time (measured 27-09-2026: every close
        // went out twice, ten seconds apart). Only the pass that still finds it in the list acts.
        bool stillListed = PositionTools.IsListed(GlobalData.ActiveExchange!, position);

        if (removePosition && stillListed)
        {
            // The scanner owns the exit, Altrady only executes: the moment our own administration is
            // finished with the position - stop, target, trailing stop or timeout - their counterpart
            // has to go as well. Without this the delegated position lives on at Altrady under its own
            // stop and target, which is how the two administrations drifted apart (measured 26-09-2026:
            // 51 positions closed here and still open there).
            // Only when the position really reached Altrady: no id means the opening signal was refused
            // and there is nothing to close. Never from the emulator, which must not touch the network.
            // Not for a delisted symbol either: the exchange settled that position, Altrady would
            // only refuse the close (DelistedPositions). The status covers a restart in between,
            // when the in-memory flag is gone but the symbol is still on status 0.
            //if (!GlobalData.IsEmulatorMode
            //    && !position.Delisted
            //    && position.Symbol.Status != 0
            //    && !string.IsNullOrEmpty(position.AltradyPositionId)
            //    && (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.Altrady
            //     || GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.PaperTradingAndAltrady)
            //    && !ClosedOnTakeProfit(position, GlobalData.Clock.UtcNow))
            // 02-11-2026: the first five conditions moved to MustCloseAtAltrady, so the replacement of a
            // waiting position by a new signal (PositionMonitor) sends the same close
            if (MustCloseAtAltrady(position)
                && !ClosedOnTakeProfit(position, GlobalData.Clock.UtcNow))
            {
                await AltradyWebhook.DelegateControlToAltradyAsync(position, command: "close");
            }

            // Send the position to the closed positions ViewModel
            PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, true);
        }
    }



    /// <summary>
    /// True when the position has an Altrady counterpart that has to be closed together with ours:
    /// not in the emulator, not for a delisted symbol, only when the opening signal was accepted
    /// (AltradyPositionId) and only when the trades go via Altrady.
    /// </summary>
    internal static bool MustCloseAtAltrady(CryptoPosition position)
        => !GlobalData.IsEmulatorMode
            && !position.Delisted
            && position.Symbol.Status != 0
            && !string.IsNullOrEmpty(position.AltradyPositionId)
            && (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.Altrady
             || GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.PaperTradingAndAltrady);

    /// <summary>
    /// Whether the paper position left through its take profit: the last exit that filled was a
    /// take profit order filled on its own limit price, or on the take profit trail. Altrady then has
    /// its own take profit and closes by itself, so no close signal goes out. A close at the market
    /// sold Altrady's position wherever it stood: on 19-10-2026 INJUSDT closed here with +1% after a
    /// DCA that Altrady never got, and the close sold Altrady's single entry at -1.66%.
    /// <para>
    /// Not a take profit: a stop, a position past its maximum duration and an exit the strategy asked
    /// for. The last two leave through a repriced take profit order too, which is why they are
    /// checked first.
    /// </para>
    /// </summary>
    internal static bool ClosedOnTakeProfit(CryptoPosition position, DateTime now)
    {
        if (PositionMonitor.IsPastMaxDuration(position, now) || position.ExitRequested)
            return false;
        // A moving take profit only exists here: Altrady holds the safety net of the open, further away
        if (position.TakeProfitMoves || RegisterAlgorithms.GetAlgorithm(position.Side, position.Strategy)?.HasMovingTakeProfit == true)
            return false;

        CryptoOrderSide exitSide = position.GetTakeProfitOrderSide();
        CryptoPositionStep? lastExit = position.PartList.Values
            .Where(part => part.Purpose == CryptoPartPurpose.TakeProfit)
            .SelectMany(part => part.StepList.Values)
            // A paper fill is stored as PartiallyAndClosed (INJUSDT 19-10-2026), a real one as Filled
            .Where(step => step.Side == exitSide && step.CloseTime.HasValue
                && (step.Status == CryptoOrderStatus.Filled || step.Status == CryptoOrderStatus.PartiallyAndClosed)
                && step.QuantityFilled > 0)
            .OrderBy(step => step.CloseTime)
            .LastOrDefault();
        if (lastExit == null)
            return false;

        // Filled on its own limit price: the target (the same test as PaperTrading.IsStopFill)
        if (lastExit.AveragePrice == lastExit.Price)
            return true;

        // Filled on its stop while the take profit trail was armed: the trail, not the stop loss
        return lastExit.StopPrice.HasValue && position.TakeProfitTrailStopPrice > 0;
    }



    private static async Task PositionOpenAsUsual(CryptoPosition position, string? orderId)
    {
        // PositionMonitor aanroep code verplaatst vanuit kline-ticker thread naar hier
        CryptoCandle? lastCandle = null;
        uint duration = 1;

        // In emulator mode with a non-1m base interval, ProcessBaseCandleAsync only creates
        // candles in the base interval's CandleList (e.g. 5m) — the 1m list is never updated
        // and CleanCandleDataAsync eventually prunes the stale warmup data, leaving it empty.
        // Fall back to the first coarser interval that has candles so the entry order is
        // actually placed and the position does not stay Waiting forever.
        var symbolPeriod1m = position.Symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
        if (symbolPeriod1m.CandleList.Count > 0)
        {
            lastCandle = symbolPeriod1m.CandleList.LastCandle;
        }
        else
        {
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                if (interval.Duration <= 1)
                    continue;
                var si = position.Symbol.GetSymbolInterval(interval.IntervalPeriod);
                if (si.CandleList.Count > 0)
                {
                    lastCandle = si.CandleList.LastCandle;
                    duration = interval.Duration;
                    break;
                }
            }
        }

        if (lastCandle is CryptoCandle candle)
        {
            ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: {position.Symbol.Name} CheckThePosition {orderId}");
            using PositionMonitor positionMonitor = new(position.Symbol, candle, duration);
            await positionMonitor.CheckThePosition(position); // CancelOrdersIfClosedOrTimeoutOrReposition?

            // Bij nader inzien kan die status hier nooit ready zijn...
            //if (position.Status == CryptoPositionStatus.Ready)
            //{
            //    ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: {position.Symbol.Name} ready, nog een keer!");
            //    position.DelayUntil = GlobalData.GetCurrentDateTime().AddSeconds(10);
            //    await AddToQueue(position); // nog eens, en dan laten verplaatsen naar gesloten posities
            //}
        }
    }



    private async Task ProcessPosition(CryptoDatabase database, CryptoPosition position, string? orderId, CryptoOrderStatus? status)
    {
        //ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: Positie {position.Symbol.Name} pickup {position.Status} check={position.ForceCheckPosition} {reason}");

        // Profiling: ProcessPosition is the body AddToQueue runs synchronously in emulator mode, i.e.
        // the entire "positionCheck" bucket in PipelineProfiler. Splits it into the ForceCheckPosition
        // recalculation, the status==New short-circuit, and the two terminal branches (Ready/Timeout/
        // TakeOver cleanup vs. the normal Waiting/Trading check) so the gap between the positionCheck
        // total and the already-instrumented PositionResults/CheckThePosition sub-buckets is explained.
        // ppTotalStart/finally covers every exit path (early returns and the catch block included).
        long ppTotalStart = Stopwatch.GetTimestamp();
        long ppForceCheckTicks = 0;
        long ppStatusNewTicks = 0;
        long ppReadyTicks = 0;
        long ppOpenAsUsualTicks = 0;
        try
        {
            try
            {
                if (!GlobalData.IsEmulatorMode)
                    await position.ProcessPositionSemaphore.WaitAsync();
                try
                {
                    // Geef de exchange en de aansturende code de kans om de administratie af te ronden
                    // We wachten hier dus bewust voor de zekerheid een redelijk lange periode.
                    if (!GlobalData.IsEmulatorMode && position.DelayUntil.HasValue && position.DelayUntil.Value >= GlobalData.Clock.UtcNow)
                    {
                        //ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: Positie {position.Symbol.Name} delay {position.Status} check={position.ForceCheckPosition} {position.DelayUntil} {reason}");
                        await AddToQueue(position, orderId, status); // opnieuw, na een vertraging
                        await Task.Delay(500);
                        return;
                    }


                    //GlobalData.AddTextToLogTab($"ThreadCheckFinishedPosition: Positie {position.Symbol.Name} controleren! {position.Status} {position.DelayUntil}");
                    //ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: Positie {position.Symbol.Name} checking {position.Status} check={position.ForceCheckPosition} {orderId}");


                    // een extra orderid en een status erbij (nullable)

                    // OrderStatus:
                    // status = New                     -> de order ophalen
                    // status = PartiallyFilled         -> positie tenminste trading, verder geheel negeren
                    // status = Filled                  -> positie tenminste trading, order ophalen, trade(s) ophalen, status, herberekenen, eventueel closen
                    // status = PartiallyFilledClosed   -> positie tenminste trading, order ophalen, trade(s) ophalen, status, bijwerken step, herberekenen, eventueel closen
                    // status = Canceled                -> door trader of gebruiker?, eventueel closen als takeover.

                    // PositieStatus:
                    // Status = Ready                   -> orders ophalen, trades ophalen, herberekenen, indien geen wijzigingen verplaatsen naar closed


                    // het nieuwe idee
                    if (status.HasValue)
                    {
                        // De positie status aanpassen
                        switch (status)
                        {
                            //case CryptoOrderStatus.New: // only a takeprofit order
                            case CryptoOrderStatus.Filled:
                            case CryptoOrderStatus.PartiallyFilled:
                            case CryptoOrderStatus.PartiallyAndClosed:
                                if (position.Status == CryptoPositionStatus.Waiting)
                                {
                                    position.Status = CryptoPositionStatus.Trading;
                                    position.ForceCheckPosition = true;
                                }
                                break;
                        }
                    }


                    // Controleer orders, trades en herbereken de quantity, commissie etc
                    if (position.ForceCheckPosition)
                    {
                        position.ForceCheckPosition = false;
                        position.TriggerPriceTop = null;
                        position.TriggerPriceBottom = null;
                        long forceCheckStart = Stopwatch.GetTimestamp();
                        await TradeTools.CalculatePositionResultsViaOrders(database, position, forceCalculation: true);
                        ppForceCheckTicks = Stopwatch.GetTimestamp() - forceCheckStart;
                    }


                    // With status new it is enoughh to Calculate the position (fetch and check orders), there is nothing that will change..
                    if (status.HasValue && status == CryptoOrderStatus.New)
                    {
                        long statusNewStart = Stopwatch.GetTimestamp();
                        //ScannerLog.Logger.Trace($"ThreadCheckFinishedPosition.Execute: Positie {position.Symbol.Name} checking {position.Status} check={position.ForceCheckPosition} {orderId} status ==CryptoOrderStatus.New");
                        ppStatusNewTicks = Stopwatch.GetTimestamp() - statusNewStart;
                        return;
                    }

                    if (position.Status >= CryptoPositionStatus.Ready) // (Ready, Timeout and TakeOver)
                    {
                        long readyStart = Stopwatch.GetTimestamp();
                        await PositionReadyCancelAllOrderAndMove(database, position);
                        ppReadyTicks = Stopwatch.GetTimestamp() - readyStart;
                    }
                    else
                    {
                        long openAsUsualStart = Stopwatch.GetTimestamp();
                        await PositionOpenAsUsual(position, orderId); // Waiting and Trading
                        ppOpenAsUsualTicks = Stopwatch.GetTimestamp() - openAsUsualStart;
                    }
                }
                finally
                {
                    if (!GlobalData.IsEmulatorMode)
                        position.ProcessPositionSemaphore.Release();
                }

            }
            catch (Exception error)
            {
                ScannerLog.Logger.Error(error, "");
                GlobalData.AddErrorToLogTab($"{position.Symbol.Name} ERROR position ThreadCheckFinishedPosition thread {error.Message}");
            }
        }
        finally
        {
            PipelineProfiler.RecordProcessPosition(
                total: Stopwatch.GetTimestamp() - ppTotalStart,
                forceCheck: ppForceCheckTicks,
                statusNew: ppStatusNewTicks,
                ready: ppReadyTicks,
                openAsUsual: ppOpenAsUsualTicks);
        }
    }




    /// <summary>
    /// The key of the first queued position that is due: no DelayUntil, or a DelayUntil that has passed
    /// (the same test as the delay check in ProcessPosition, which requeues while DelayUntil >= now).
    /// Returns null when every queued position is still waiting.
    /// </summary>
    public static string? NextDueKey(IEnumerable<KeyValuePair<string, (CryptoPosition position, string? orderId, CryptoOrderStatus? status)>> queue, DateTime now)
    {
        foreach (var entry in queue)
        {
            DateTime? delayUntil = entry.Value.position.DelayUntil;
            if (!delayUntil.HasValue || delayUntil.Value < now)
                return entry.Key;
        }
        return null;
    }


    public async Task ExecuteAsync()
    {
        //GlobalData.AddTextToLogTab("ThreadCheckFinishedPosition thread start");

        cancellationToken.TryReset();
        using CryptoDatabase database = new();
        database.Open();

        while (!cancellationToken.Token.IsCancellationRequested)
        {
            if (Queue.Count == 0)
            {
                // Cancellation-aware wait so shutdown is not delayed by a blocking sleep
                try
                {
                    await Task.Delay(100, cancellationToken.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            (CryptoPosition position, string? orderId, CryptoOrderStatus? status)? item = null;
            await QueueSemaphore.WaitAsync();
            try
            {
                if (Queue.Count > 0)
                {
                    // Take the first position that is due. A position waiting for its DelayUntil (10s after
                    // a fill) stays in the queue without blocking the others; taking Queue.First() made the
                    // thread spin on that one position for the whole delay, so new entries behind it waited
                    // about 10 seconds per position in front of them (05-11-2026: 12 entries over 2 minutes).
                    string? dueKey = NextDueKey(Queue, GlobalData.Clock.UtcNow);
                    if (dueKey != null)
                    {
                        item = Queue[dueKey];
                        Queue.Remove(dueKey);
                    }
                }
            }
            finally
            {
                QueueSemaphore.Release();
            }

            if (item != null)
                await ProcessPosition(database, item.Value.position, item.Value.orderId, item.Value.status);
            else
            {
                // Every queued position is still waiting for its DelayUntil
                try
                {
                    await Task.Delay(100, cancellationToken.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        //GlobalData.AddTextToLogTab("ThreadCheckFinishedPosition thread exit");
    }
}
