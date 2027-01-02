using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Json;
using CryptoScanner.Core.Model;

using System.Text.Json;

namespace CryptoScanner.Core.Exchange;

public class CandleBase(ExchangeBase api)
{
    private static readonly SemaphoreSlim GetCandlesSemaphore = new(1);

    private ExchangeBase Api { get; set; } = api;

    /// <summary>
    /// How often a candle request is repeated after the exchange refused it for rate limiting, and
    /// how long is waited in between. Bounded on purpose: an address that stays blocked must not
    /// keep a fetch thread here forever.
    /// </summary>
    private const int MaximumRateLimitAttempts = 5;

    /// <summary>
    /// Waited after the first refusal; the wait grows with the attempt (5, 10, 15, 20, 25 seconds),
    /// so a short throttle costs five seconds and a longer block still gets 75 seconds in total
    /// before the interval is left to the next refresh cycle.
    /// </summary>
    private static readonly TimeSpan RateLimitAttemptDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often a failed history page (not a rate limit) is asked again in FetchFrom, and the pause
    /// before each next attempt (times the attempt). Three more attempts over 30 seconds cover a
    /// dropped connection; an exchange that stays down leaves the rest to the next sync.
    /// </summary>
    private const int FetchFailureAttempts = 3;
    private static readonly TimeSpan FetchFailureDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The download archive is only used when the api would need more than this many klines calls for
    /// the missing stretch. Below that the api is as quick or quicker (see FetchFrom).
    /// </summary>
    private const int ArchiveMinimumCalls = 5;

    /// <summary>From how many api calls on the start of the history is looked up first (see FirstWeekWithCandlesAsync)</summary>
    private const int HistoryStartMinimumCalls = 5;

    /// <summary>
    /// Answers whether the caller should ask again after a refused request, and does the waiting.
    ///
    /// <para>
    /// Every exchange needs this and each one used to carry its own copy - eight of the twenty-one
    /// had it, the rest simply gave up on the first refusal. Giving up returns the same fetchFrom to
    /// the caller, which stops the loop over that symbol and interval and leaves a hole in the
    /// history until the next refresh cycle. The exchange-specific part is only the typed api call
    /// itself, so the policy lives here and the call sites all read the same.
    /// </para>
    ///
    /// <para>
    /// The client-side limiters (LimitRate per exchange, plus the one inside the library) are what
    /// keep us under the published limits; this is for the refusals that happen anyway. Those are
    /// real: an exchange counts per IP address while a limiter counts per process, the published
    /// limit is not always the whole story (Bybit refused three requests on 19/20-08-2026 while we
    /// sat eleven times below its documented 600 per 5 seconds, every one of them during the
    /// maximum-size history backfill of a freshly listed symbol), and a limiter cannot see the
    /// traffic of other applications on the same address.
    /// </para>
    /// </summary>
    /// <param name="error">The error the exchange returned; anything but a rate limit is left alone.</param>
    /// <param name="prefix">Exchange, symbol and interval, for the log line.</param>
    /// <param name="attempt">Which attempt this would be, counting from 1.</param>
    protected internal static async Task<bool> RetryAfterRateLimitAsync(CryptoExchange.Net.Objects.Error? error,
        string prefix, int attempt)
    {
        // Not every exchange lands in ErrorType.RateLimitRequest. Mexc answers 429 when the weight of
        // an endpoint is exceeded and 418 once it decided to ban the address for ten minutes, and
        // those arrive as a plain http code - which is why the Mexc, Kucoin, Okx and BloFin fetches
        // each carried a second, near identical block for it.
        // Kucoin puts its own string in ErrorCode ("429000: Too Many Requests", seen 13-07-2023).
        bool rateLimited = error != null
            && (error.ErrorType == CryptoExchange.Net.Objects.Errors.ErrorType.RateLimitRequest
                || error.Code == 429
                || error.Code == 418
                || error.ErrorCode == "429000");
        if (!rateLimited)
            return false;
        if (attempt > MaximumRateLimitAttempts)
        {
            GlobalData.AddTextToLogTab($"{prefix} still rate limited after {MaximumRateLimitAttempts} attempts, leaving it to the next round");
            return false;
        }

        GlobalData.AddTextToLogTab($"{prefix} delay needed because of rate limits (attempt {attempt})");
        await Task.Delay(RateLimitAttemptDelay * attempt);

        // Stopping (exchange switch, standby, shutdown) beats another attempt.
        return !ExchangeBase.CancellationToken.IsCancellationRequested;
    }

    internal static void SaveCandleInfo(object exchangeInfo, string name)
    {
        // Save for debug
        try
        {
            // Straight into the data folder, next to symbols.json and tickers.json. The subfolder
            // named after the market is gone: a data folder serves one market anyway.
            string filename = Path.Combine(GlobalData.AppDataFolder, name);

            string text = JsonSerializer.Serialize(exchangeInfo, JsonTools.JsonSerializerIndented);
            File.WriteAllText(filename, text);
        }
        catch
        {
            // ignore
        }

    }

    public async Task GetCandlesForAllIntervalsAsync(CryptoSymbol symbol)
    {
        if (!symbol.QuoteData.FetchCandles || symbol.Status == 0 || symbol.IsBarometerSymbol())
            return;

        using IDisposable client = Api.GetClient();
        bool gapWasFilled = false;
        foreach (CryptoInterval interval in GlobalData.IntervalList)
        {
            // The session was stopped (exchange switch, standby, shutdown). One symbol means one round
            // per interval, and on a cold start each of those catches up months of history, so waiting
            // for the symbol to finish is not an option. The cleanup below still runs: it only trims
            // candles that fall outside the fetch window, which is correct however far we got.
            if (ExchangeBase.CancellationToken.IsCancellationRequested)
                break;

            // LastCandleSynchronized only moves when this fetch actually brought candles in. While the
            // socket keeps up it is already at "now" and the loop inside returns without fetching, so
            // a move means the socket missed that stretch - a dead stream, a standby, a restart.
            //
            // A gap was filled when the pointer moved over a stretch that had no candles at all (the
            // final-event exchanges), or when a candle the ticker invented was replaced by a real one
            // (the cached tickers). The second half is what the move alone cannot see: on a cached
            // ticker the pointer waited at SynthesizedFrom and moves on every catch-up, whether the
            // exchange confirmed the invented prices or not. A thin coin whose invented minutes turn
            // out to be right gets neither, and so no reset.
            CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
            CandleTime? synchronizedBefore = symbolInterval.LastCandleSynchronized;
            bool hadSynthesized = symbolInterval.SynthesizedFrom.HasValue;
            int replacedBefore = symbolInterval.SynthesizedReplaced;

            await Api.Candle.GetCandlesForIntervalAsync(client, symbol, interval);

            if ((symbolInterval.LastCandleSynchronized != synchronizedBefore && !hadSynthesized)
                || symbolInterval.SynthesizedReplaced != replacedBefore)
                gapWasFilled = true;
        }

        if (gapWasFilled)
            await ResetDerivedStateAfterGapAsync(symbol);

        // Remove the candles we needed because of the not supported intervals & bulk calculation
        await CandleTools.CleanCandleDataAsync(symbol, null);
    }


    /// <summary>
    /// Throw away everything that was DERIVED from candles while a stretch of them was missing.
    /// <para>
    /// The candles themselves are healed by the catch-up above: CandleTools.CreateCandle overwrites
    /// an existing entry with the real one and clears IsFilled, and BulkCalculateCandles rebuilds the
    /// higher intervals from the corrected minutes. That only works because the catch-up still asks
    /// for those minutes, and until 26-09-2026 it did not: the flat candles of a cached ticker kept
    /// the list contiguous, LastCandleSynchronized walked over them to "now" and there was nothing
    /// left to fetch, so the flat minutes of 19-09-2026 08:34-08:36 UTC (95 coins on HyperLiquid
    /// Perpetual) were still in the database a week later and this reset never fired. The pointer now
    /// waits at CryptoSymbolInterval.SynthesizedFrom until the exchange has been asked. What does not
    /// heal by itself is anything built ON them while
    /// they were wrong. During an outage the flush timer keeps synthesising flat candles at the
    /// last known price and feeding them through the analysis, so the ZigZag has absorbed pivots
    /// that were decided on prices which never traded - and since CryptoCandle is a struct, each
    /// pivot holds its own COPY, so correcting the candle list does not reach them. Refreshing
    /// those values would not be enough either: which points became pivots at all was decided on
    /// the flat candles.
    /// </para>
    /// <para>
    /// So the ZigZag is dropped and rebuilt, the zone cursors go back to "never run" so the next
    /// calculation is a full rescan on the corrected history, and DlzAdmin is cleared so that
    /// rescan is actually queued. Guarded on a gap having been filled: this is the expensive kind
    /// of reset, and while the socket keeps up it must never run.
    /// </para>
    /// </summary>
    private static async Task ResetDerivedStateAfterGapAsync(CryptoSymbol symbol)
    {
        // Same lock the candle (re)load paths take before calling this - the analysis threads share
        // these objects, and the trend caches are rebuilt from the candle lists right after.
        await symbol.Data.CandleLock.WaitAsync();
        try
        {
            symbol.Data.ResetTrendDataAndCaches();
            symbol.Data.ResetZoneCalculationCursors();
        }
        finally
        {
            symbol.Data.CandleLock.Release();
        }

        // Only worth a line once the scanner is up. During startup every symbol legitimately fills
        // a gap - the scanner was off - and reporting that per symbol is three hundred lines saying
        // "we just started". The reset itself does run then, and costs nothing on an empty cache.
        if (GlobalData.ApplicationStatus == Enums.CryptoApplicationStatus.Running)
            GlobalData.AddTextToLogTab($"{symbol.Name} candle gap filled, recalculating trend and zones");
    }


    /// <summary>
    /// Derive the price decimals and the display formats of every symbol from the tick sizes the
    /// refresh just assigned. Call it once per refresh cycle, right after GetSymbolsAsync and before
    /// anything writes a candle.
    /// <para>
    /// A candle keeps the number of decimals it was written with, taken from symbol.PriceDecimals,
    /// and that field was computed in GlobalData.AddSymbol only - when a symbol is loaded or first
    /// inserted. The refresh assigns a new PriceTickSize straight to the symbol that is already in
    /// memory (every exchange does that in its own Symbol.cs), so a corrected tick size did not reach
    /// the decimals until the next start of the scanner. It cost the Bitvavo history once and a night
    /// of HyperLiquid Spot on 18/19-08-2026: 23.027 impossible candles, 16 of the 39 coins stored as
    /// nothing but zeros, because the decimals stayed 0 while the tick size was already right. The
    /// rule that came with it - after a tick repair, start twice before emptying the candle database -
    /// is what this method replaces.
    /// </para>
    /// <para>
    /// It repairs what is written from here on, not what is already there, and nothing needs
    /// recalculating: a candle carries its own decimals and reads back as what it was stored as. A
    /// candle that was rounded to whole units at the time stays that way, so only a refetch brings
    /// those digits back - which is worth doing where the rounding step is large next to the price
    /// (HYPEUSDC at 59 loses 1,7% per unit, UBTCUSDC at 64258 loses 0,0016%) and not elsewhere.
    /// </para>
    /// <para>
    /// Every symbol, and not the subset UpdateVolumeDecisions walks: a coin below the volume threshold
    /// still gets candles written for it elsewhere, and wrong decimals there are just as permanent.
    /// Two are skipped for a reason. A barometer symbol holds a percentage and its decimals are set by
    /// hand (BarometerTools), it has no tick size to derive them from. And a tick size of zero means
    /// the exchange told us nothing, not that this coin trades in whole units - deriving from it would
    /// round every price to a whole number, which is the damage this method exists to prevent.
    /// </para>
    /// </summary>
    public static void UpdateSymbolPrecision()
    {
        if (!GlobalData.ExchangeListName.TryGetValue(ExchangeBase.ExchangeOptions.ExchangeName, out Model.CryptoExchange? exchange))
            return;

        _ = UpdateSymbolPrecision(exchange);
    }


    /// <summary>
    /// The work behind <see cref="UpdateSymbolPrecision()"/>, on the exchange it is handed rather
    /// than on the active one, so a test can run it without an exchange api behind it. Returns the
    /// symbols whose decimals actually changed, as "name old->new".
    /// </summary>
    internal static (List<string> Changed, int Coarser) UpdateSymbolPrecision(Model.CryptoExchange exchange)
    {
        List<string> changed = [];
        int coarser = 0;
        foreach (var symbol in exchange.SymbolListName.Values)
        {
            if (symbol.IsBarometerSymbol() || symbol.PriceTickSize <= 0)
                continue;

            byte before = symbol.PriceDecimals;
            symbol.DeriveDecimalsFromTickSizes();
            if (symbol.PriceDecimals == before)
                continue;

            changed.Add($"{symbol.Name} {before}->{symbol.PriceDecimals}");
            if (before < symbol.PriceDecimals)
                coarser++;
        }

        if (changed.Count > 0)
        {
            GlobalData.AddTextToLogTab($"{exchange.Name}: price decimals changed for {changed.Count} symbol(s) — " +
                string.Join(", ", changed.Take(20)) + (changed.Count > 20 ? ", ..." : ""));

            // Only this half is a problem, and only for the candles that are already stored. Nothing
            // has to be recalculated: a candle keeps the decimals it was written with (TickDecimals,
            // per candle) and its getters divide by its OWN tick size, so every candle still reads
            // back as what it was. What it cannot do is read back finer than it was stored. A symbol
            // that stood on 0 decimals kept UBTCUSDC as 64258 and PURRUSDC (0,16) as 0, and that
            // rounding happened at the moment of writing - refetching is the only way to get those
            // digits, and only worth it where the step is large next to the price. The other
            // direction (a coarser tick size now) costs nothing: those candles are simply more
            // precise than they need to be.
            // Correction 02-01-2027: it did cost something, because a candle that is built or fetched again
            // got the decimals of the symbol. FitTickDecimals keeps the decimals of the price now.
            if (coarser > 0)
            {
                GlobalData.AddTextToLogTab($"{exchange.Name}: {coarser} of them now hold MORE decimals than before — " +
                    "candles already in the database keep the precision they were stored with, only new ones are finer");
            }
        }

        return (changed, coarser);
    }


    /// <summary>
    /// Re-evaluate the "enough volume" decision for every symbol of the active exchange. Call it once
    /// per refresh cycle, right after GetSymbolsAsync refreshed the 24 hour volumes and before anything
    /// that reads EnoughVolume() - the subscription synchronisation and the candle fetch below have to
    /// agree on who qualifies, otherwise one of them works on the answer of the previous cycle.
    /// Calling it twice in the same cycle is harmless, the same volume gives the same answer.
    /// </summary>
    public static void UpdateVolumeDecisions()
    {
        if (!GlobalData.ExchangeListName.TryGetValue(ExchangeBase.ExchangeOptions.ExchangeName, out Model.CryptoExchange? exchange))
            return;

        foreach (var symbol in exchange.SymbolListName.Values)
        {
            if (symbol.Status == 0 || symbol.IsBarometerSymbol() || !symbol.QuoteData.FetchCandles)
                continue;
            symbol.UpdateEnoughVolume();
        }
    }


    public virtual async Task GetCandlesForAllSymbolsAndIntervalsAsync()
    {
        if (GlobalData.ExchangeListName.TryGetValue(ExchangeBase.ExchangeOptions.ExchangeName, out Model.CryptoExchange? exchange))
        {
            GlobalData.AddTextToLogTab("");
            GlobalData.AddTextToLogTab($"Fetching {exchange.Name} information");
            try
            {
                await GetCandlesSemaphore.WaitAsync();
                try
                {
                    // The semaphore above already prevents a second fetch from running halfway through this
                    // one, so there is no need to disable the timer as well. Switching the timer off and on
                    // restarted its countdown at the end of every run, which pushed the effective refresh
                    // period well past the configured interval.
                    //GlobalData.SetCandleTimerEnable(false);
                    //GlobalData.AddTextToLogTab("");
                    //GlobalData.AddTextToLogTab("Ophalen " + exchange.Name);

                    // Bij het opstarten is deze (vanuit de LoadData) reeds uitgevoerd
                    // Every caller (the hourly timer in ScannerSession and both refresh commands) already
                    // calls GetSymbolsAsync itself right before this method, and during startup ThreadLoadData
                    // does the same. Calling it again here fetched the ticker and instrument definitions of the
                    // exchange a second time per cycle, which also made every error appear twice in the log.
                    //if (GlobalData.ApplicationStatus != CryptoApplicationStatus.Initializing)
                    //    await Api.Symbol.GetSymbolsAsync();

                    // TODO: Niet alle symbols zijn actief
                    GlobalData.AddTextToLogTab($"{exchange.Name} symbols={exchange.SymbolListName.Values.Count}");


                    // Safety net for callers that did not do this themselves (startup). Harmless when it
                    // already ran: the same volume gives the same answer a second time, and the same
                    // tick size the same decimals.
                    UpdateSymbolPrecision();
                    UpdateVolumeDecisions();

                    Queue<CryptoSymbol> queue = new();
                    foreach (var symbol in exchange.SymbolListName.Values)
                    {
                        if (symbol.Status == 0 || symbol.IsBarometerSymbol() || !symbol.QuoteData.FetchCandles)
                            continue;

                        // The not so interesting coins (saves a lot of memory)
                        if (!symbol.EnoughVolume() && !symbol.IsTrading())
                            continue;

                        //if (symbol.Name.Equals("BTCUSDT") || symbol.Name.Equals("ETHUSDT") || symbol.Name.Equals("ADABTC") || symbol.Name.Equals("LEVERBTC"))
                        queue.Enqueue(symbol);
                    }

                    int symbolTotal = queue.Count;
                    int symbolsDone = 0;

                    // En dan door x tasks de queue leeg laten trekken
                    List<Task> taskList = [];
                    while (taskList.Count < 5)
                    {
                        Task task = Task.Run(async () =>
                        {
                            try
                            {
                                while (true)
                                {
                                    CryptoSymbol symbol;

                                    Monitor.Enter(queue);
                                    try
                                    {
                                        if (queue.Count > 0)
                                            symbol = queue.Dequeue();
                                        else
                                            break;
                                    }
                                    finally
                                    {
                                        Monitor.Exit(queue);
                                    }

                                    // The session was stopped (exchange switch, standby, shutdown). Without this
                                    // the remainder of the queue was still fetched, which kept the previous
                                    // exchange busy for minutes after the user had already chosen another one.
                                    if (ExchangeBase.CancellationToken.IsCancellationRequested)
                                        break;

                                    // Er is niet geswitched van exchange (omdat het ophalen zo lang duurt)
                                    if (symbol.ExchangeId == GlobalData.ActiveExchange!.Id)
                                    {
                                        int done = Interlocked.Increment(ref symbolsDone);
                                        GlobalData.CandleProgressText = $"{done} / {symbolTotal}  ({symbol.Name})";

                                        // Haal de candles op en zorg dat deze overlapt met de candles van de socket stream(s)
                                        // De datum en tijd tot na het activeren van beide streams (overlap)
                                        CandleTools.DetermineFetchStartDate(symbol);
                                        await GetCandlesForAllIntervalsAsync(symbol);
                                    }
                                }
                            }
                            catch (Exception error)
                            {
                                ScannerLog.Logger.Error(error, "");
                                GlobalData.AddErrorToLogTab("error getting candles " + error.ToString()); // symbol.Text + " " +
                            }
                        });
                        taskList.Add(task);
                    }
                    await Task.WhenAll(taskList).ConfigureAwait(false);
                    GlobalData.CandleProgressText = "";

                    //GlobalData.AddTextToLogTab("Candles ophalen klaar");
                }
                finally
                {
                    // Enabled analysing
                    //GlobalData.SetCandleTimerEnable(true);

                    GetCandlesSemaphore.Release();
                }
            }
            catch (Exception error)
            {
                ScannerLog.Logger.Error(error, "");
                GlobalData.AddErrorToLogTab("error get prices " + error.ToString());
            }
        }
    }


    public async Task GetCandlesForIntervalAsync(IDisposable client, CryptoSymbol symbol, CryptoInterval interval)
    {
        if (symbol.Status == 0 || symbol.IsBarometerSymbol() || !symbol.QuoteData!.FetchCandles)
            return;

        CandleTime currentTime = CandleTime.AlignFromDateTime(DateTimeOffset.UtcNow.UtcDateTime, 1);
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);

        bool intervalSupported = symbol.Exchange.IsIntervalSupported(interval.IntervalPeriod);
        if (intervalSupported)
        {
            // Fetch the candles (we have coins starting and stopping, be aware for endless loops)
            while (symbolInterval.LastCandleSynchronized < currentTime)
            {
                if (symbolInterval.LastCandleSynchronized + interval.Duration > currentTime)
                    break;

                // LastCandleSynchronized alway's has a value (minimum period start or last synched)
                CandleTime fetchFrom = symbolInterval.LastCandleSynchronized.Value;
                //var (_, _, fetchedUpTo) = await Api.Candle.GetCandlesForInterval(client, symbol, interval, fetchFrom);
                var (success, count, fetchedUpTo) = await Api.Candle.GetCandlesForInterval(client, symbol, interval, fetchFrom);
                symbolInterval.LastCandleSynchronized = fetchedUpTo;

                //await symbol.Data.CandleLock.WaitAsync();
                //try
                //{
                //    CandleTools.UpdateCandleFetched(symbol, interval);
                //}
                //finally
                //{
                //    symbol.Data.CandleLock.Release();
                //}

                //if (symbolInterval.LastCandleSynchronized == fetchFrom) // not moving forward
                //    break;
                //if (symbolInterval.LastCandleSynchronized == fetchFrom) // not moving forward
                // Since 04-12-2026 also a step back: a window further inside a halt is answered with the page
                // before the halt, fetchedUpTo then lies before fetchFrom, and the loop jumped between the
                // two windows forever (Bybit GRAMUSDT spot, CandleSync of 04-12-2026). Never back.
                if (symbolInterval.LastCandleSynchronized <= fetchFrom) // not moving forward
                {
                    symbolInterval.LastCandleSynchronized = fetchFrom;
                    // Since 03-12-2026: a window the exchange has nothing in is stepped over (see NextAfterEmptyWindow)
                    CandleTime? next = NextAfterEmptyWindow(symbolInterval, interval, fetchFrom, success, count,
                        ExchangeBase.ExchangeOptions.CandleLimit, currentTime);
                    if (next == null)
                        break;
                    GlobalData.AddTextToLogTab($"{symbol.Exchange.Name} {symbol.Name} {interval.Name} no candles from {fetchFrom.ToDateTime()} " +
                        $"up to {next.Value.ToDateTime()} (a full page before that window), the fetch goes on from there");
                    symbolInterval.LastCandleSynchronized = next;
                }

                // The session was stopped. Leaving the loop (instead of returning) on purpose: the
                // administration below has to run for the part that was fetched, exactly like it does
                // for the two breaks above. LastCandleSynchronized only moved up to what really
                // arrived, so the next start simply continues from there.
                if (ExchangeBase.CancellationToken.IsCancellationRequested)
                    break;

                currentTime = CandleTime.AlignFromDateTime(DateTimeOffset.UtcNow.UtcDateTime, 1);
            }
        }


        await symbol.Data.CandleLock.WaitAsync();
        try
        {
            // The exchange has been asked for the invented stretch (or, for an interval it does not
            // serve, the stretch was rebuilt from the interval below by the previous round of
            // BulkCalculateCandles): from here on the pointer may walk again. As long as the fetch
            // brought nothing at all the pointer stays where it is and the next catch-up asks again.
            if (symbolInterval.SynthesizedFrom.HasValue
                && (!intervalSupported || symbolInterval.LastCandleSynchronized > symbolInterval.SynthesizedFrom))
                symbolInterval.SynthesizedFrom = null;

            // once
            CandleTools.UpdateCandleFetched(symbol, interval);

            // Add missing candles (the only place we know it can be done safely)
            CandleTools.BulkAddMissingCandles(symbol, interval);

            // Bulk calculate the higher interval candles
            if (interval.IntervalPeriod < Enum.GetValues(typeof(CryptoIntervalPeriod)).Cast<CryptoIntervalPeriod>().Last())
            {
                CryptoInterval targetInterval = GlobalData.IntervalListPeriod[interval.IntervalPeriod + 1];
                CryptoInterval sourceInterval = targetInterval.ConstructFrom!;
                CandleTools.BulkCalculateCandles(symbol, sourceInterval, targetInterval, currentTime);
            }

            //// Adjust the administration for the not supported interval's
            //if (!intervalSupported)
            //{
            //    CandleTools.UpdateCandleFetched(symbol, interval);
            //}
            // twice
            CandleTools.UpdateCandleFetched(symbol, interval);
        }
        finally
        {
            symbol.Data.CandleLock.Release();
        }
    }


    /// <summary>
    /// Where a fetch loop goes on after a page that brought no progress, or null to stop as before.
    /// <para>
    /// Since 03-12-2026. Bybit answers a window without any candle (a market halted for longer than one
    /// page, GRAMUSDT spot from 16-06 08:04 up to 22-06-2026) with the full page of candles before that
    /// window. Its Candle.cs then reports the start of the window as fetched up to, the loop saw no
    /// progress and stopped, and every next round asked the same window again: LastCandleSynchronized
    /// stayed at the start of the halt and the history after it was never fetched.
    /// </para>
    /// <para>
    /// Only a successful and full page (<paramref name="candleLimit"/> candles) with not a single candle
    /// inside the window it was asked for counts as such an answer. The window is then stepped over, up to
    /// the minute after it but never past <paramref name="limit"/>; what lies in it is filled flat by
    /// BulkAddMissingCandles like every other minute without a trade. A failed request, a page that was
    /// not full, or a window that holds any candle keeps the old behaviour: stop, the next round asks again.
    /// </para>
    /// </summary>
    public static CandleTime? NextAfterEmptyWindow(CryptoSymbolInterval symbolInterval, CryptoInterval interval,
        CandleTime fetchFrom, bool success, int count, int candleLimit, CandleTime limit)
    {
        if (!success || candleLimit <= 0 || count < candleLimit)
            return null;

        CandleTime windowEnd = fetchFrom + (candleLimit - 1) * interval.Duration;
        for (CandleTime time = fetchFrom; time <= windowEnd; time += interval.Duration)
        {
            if (symbolInterval.CandleList.ContainsKey(time))
                return null;
        }

        CandleTime next = windowEnd + interval.Duration;
        if (next > limit)
            next = limit;
        if (next <= fetchFrom)
            return null;
        return next;
    }


    /// <summary>
    /// Up to which minute (inclusive) one page proves the exchange had no candle the series lacks, for the
    /// window <paramref name="from"/>..<paramref name="pageEnd"/> that was asked; below
    /// <paramref name="from"/> when it proves nothing of that window.
    /// <para>
    /// A page that was not full proves the whole window (up to the last complete minute), except its last
    /// minute: Okx took the end of the window as exclusive (02-12-2026). A full page proves nothing beyond
    /// its newest candle inside the window.
    /// </para>
    /// <para>
    /// Since 04-12-2026: a full page without a candle in the window but with candles before it proves the
    /// whole window as well. Such an answer only comes from an exchange that counts back from the end of the
    /// window: Bybit answers a window inside a halt with the newest candles up to the end of that window, the
    /// newest of them the last trade before the halt (GRAMUSDT, asked 21-06-2026 04:44, newest candle
    /// 16-06-2026 08:03). So nothing traded between that candle and the end of the window. An exchange that
    /// counts from the start of the window never returns a candle before it, so nothing changes there.
    /// </para>
    /// <para>
    /// Since 31-12-2026: <paramref name="pageStartsAtWindow"/> (see <see cref="PageStartsAtWindow"/>) makes a
    /// full page with only candles after the window prove it empty as well.
    /// </para>
    /// </summary>
    public static long PageAnsweredUpTo(long from, long pageEnd, int count, int pageSize,
        long? newestInWindow, bool candlesBeforeWindow, long lastCompleteMinute, bool pageStartsAtWindow = false)
    {
        long newest = newestInWindow ?? from - 1;
        //if (count < pageSize || (newestInWindow == null && candlesBeforeWindow))
        if (count < pageSize || (newestInWindow == null && (candlesBeforeWindow || pageStartsAtWindow)))
            return Math.Min(Math.Max(newest, pageEnd - 1), lastCompleteMinute);
        return newest;
    }


    /// <summary>
    /// The oldest candle of this interval the exchange still serves; null (the default) when its history
    /// reaches back far enough. Overridden by the exchanges that keep only a limited window.
    /// </summary>
    public virtual CandleTime? OldestAvailable(CryptoInterval interval)
    {
        return null;
    }


    /// <summary>
    /// True when the exchange answers with the first candles at or after the start of the window and keeps the
    /// whole 1m history: only then does a page with nothing but candles after the window prove that nothing
    /// traded in it. False (the default) when that is not known.
    /// </summary>
    public virtual bool PageStartsAtWindow => false;


    public async Task<(bool anythingAdded, CandleTime askedFrom, CandleTime askedUpTo)> FetchFrom(CryptoSymbol symbol, CryptoInterval interval, CandleTime unixLoop, CandleTime unixMax)
    {
        // The part the exchange no longer keeps is not asked at all. Asking it gave nothing, or the newest
        // window instead (Kraken Spot), and the caller then took the whole stretch for asked and answered:
        // CandleSync's gap recheck filled 111,836 minutes of Kraken Spot BTCUSD flat after one such
        // request on 29-11-2026, weeks in which BTC traded every minute.
        CandleTime? oldest = OldestAvailable(interval);
        if (oldest.HasValue && unixLoop < oldest.Value)
        {
            CandleTime start = IntervalTools.StartOfIntervalCandle(oldest.Value, interval.Duration);
            if (start < oldest.Value)
                start += interval.Duration;
            unixLoop = start;
        }
        CandleTime askedFrom = unixLoop;

        // Fetch the candles (we have coins starting and stopping, be aware for endless loops)
        // Kind of the same as the CandleBase.GetCandlesForIntervalAsync, but also different because
        // of the symbolInterval.LastCandleSynchronized and calculation of higher interval candles

        //if (GlobalData.Settings.General.DebugZoneCandles && (GlobalData.Settings.General.DebugSymbol == symbol.Name || GlobalData.Settings.General.DebugSymbol == ""))
        //    GlobalData.AddTextToLogTab($"Fetch historical data FetchFrom({symbol.Name}, {interval!.Name}, " +
        //        $"{CandleTools.GetUnixDate(unixLoop).ToLocalTime()}, {CandleTools.GetUnixDate(unixMax).ToLocalTime()})");

        int totalFetched = 0;
        // Everything below this point has been requested by the time the loop ends. Kept separately
        // because unixLoop is also moved forward over candles that were already present, and because
        // the loop can break out early - then only the part up to here was really asked for.
        CandleTime askedUpTo = unixLoop;

        // The part before the first candle of the symbol, looked up with one request for its weeks. Okx Spot
        // got 58% of its 1m requests back empty on 31-12-2026, all of them from before the listing. The weeks
        // are the exchange's own answer about that part, so it counts as asked (askedUpTo).
        if (GlobalData.IsEmulatorMode && unixLoop < unixMax
            && (unixMax - unixLoop) / interval.Duration > (long)HistoryStartMinimumCalls * ExchangeBase.ExchangeOptions.CandleLimit)
        {
            CandleTime? firstWeek = await FirstWeekWithCandlesAsync(symbol, unixLoop - MinutesPerWeek);
            CandleTime start = StartOfHistory(firstWeek, unixLoop, unixMax, interval.Duration);
            if (start > unixLoop)
            {
                GlobalData.AddTextToLogTab($"{symbol.Exchange.Name} {symbol.Name} {interval.Name} has no candles before the week of " +
                    $"{firstWeek!.Value.ToDateTime():yyyy-MM-dd}, {unixLoop.ToDateTime():yyyy-MM-dd} up to there is skipped");
                unixLoop = start;
                askedUpTo = start;
            }
        }

        // The bulk of a long history from the exchange's download archive first, when it has one.
        // The api loop below then only asks for what the archive does not hold yet (today, and the
        // days the archive has not published). Emulator only: the scanner asks for short windows,
        // where a whole archive file per request would cost more than the api call it replaces.
        //
        // Only for a stretch the api would need several calls for. A call of 1000 1m candles took about
        // 0.5 s, a daily archive file 0.56 s and a monthly one 1.8 s (Binance, measured 11-10-2026), so a
        // few missing candles are quicker through the api than through a whole archive file.
        //
        // Counted on the candles that are really missing, not on the length of the stretch: the walk
        // that hands this over stops at the first missing candle, and for 3m up to 1h that is the
        // warm-up just before the part that was already built from 1m. Measured on the span, those
        // 500-1500 candles went to the archive one small file at a time, about 1 s per interval, where
        // the api skips the present candles and needs one or two calls (ZKUSDT, 11-10-2026).
        long archiveMinimumCandles = (long)ArchiveMinimumCalls * ExchangeBase.ExchangeOptions.CandleLimit;
        if (GlobalData.IsEmulatorMode && unixLoop < unixMax
            && (unixMax - unixLoop) / interval.Duration > archiveMinimumCandles
            && MoreMissingThan(symbol.GetSymbolInterval(interval.IntervalPeriod).CandleList, interval.Duration,
                unixLoop, unixMax, archiveMinimumCandles))
        {
            CryptoSymbolInterval archiveInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
            int countBefore = archiveInterval.CandleList.Count;
            CandleTime archiveUpTo = await FetchFromArchiveAsync(symbol, interval, unixLoop, unixMax);
            totalFetched += archiveInterval.CandleList.Count - countBefore;
            if (archiveUpTo > unixLoop)
            {
                unixLoop = archiveUpTo;
                askedUpTo = archiveUpTo;
            }
        }

        if (unixLoop < unixMax)
        {
            var api = symbol.Exchange.GetApiInstance();
            using IDisposable client = api.GetClient();
            CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);

            while (unixLoop < unixMax)
            {
                if (unixLoop + interval.Duration > unixMax)
                    break;

                CandleTime minTime = unixLoop;
                CandleTime maxTime = unixLoop + (ExchangeBase.ExchangeOptions.CandleLimit - 1) * interval.Duration;

                CandleTime lastDate = minTime;
                int countBefore = symbolInterval.CandleList.Count;
                var result = await symbol.Exchange.GetApiInstance().Candle.GetCandlesForInterval(client, symbol, interval, minTime);

                // A page that failed (a network error, an exchange that did not answer) used to end the
                // fetch of this symbol right here: the loop below sees no progress and breaks, and
                // nothing ever asks for the rest of the window again. Kraken Perpetual EURUSD stopped on
                // 18-04-2026 that way, DEXEUSD on 08-07-2026, and both kept a hole of months up to the
                // start of a later sync window (found 28-11-2026 with the check of CandleSync). The rate
                // limits are already retried inside GetCandlesForInterval; this is for everything else.
                for (int attempt = 1; !result.succes && attempt <= FetchFailureAttempts
                    && !ExchangeBase.CancellationToken.IsCancellationRequested; attempt++)
                {
                    GlobalData.AddTextToLogTab($"{symbol.Exchange.Name} {symbol.Name} {interval.Name} fetch from {minTime.ToDateTime()} failed, attempt {attempt + 1} of {FetchFailureAttempts + 1}");
                    await Task.Delay(FetchFailureDelay * attempt);
                    result = await symbol.Exchange.GetApiInstance().Candle.GetCandlesForInterval(client, symbol, interval, minTime);
                }
                if (!result.succes)
                    GlobalData.AddTextToLogTab($"{symbol.Exchange.Name} {symbol.Name} {interval.Name} fetch from {minTime.ToDateTime()} FAILED after {FetchFailureAttempts + 1} attempts, the rest of the window is not fetched");
                unixLoop = result.fetchedUpTo;

                int added = symbolInterval.CandleList.Count - countBefore;
                totalFetched += added;

                bool debug = GlobalData.Settings.General.DebugZoneCandles && (GlobalData.Settings.General.DebugSymbol == symbol.Name || GlobalData.Settings.General.DebugSymbol == "");
                if (debug)
                    ScannerLog.Logger.Info($"Core.Exchange.FetchFrom({symbol.Name}, {interval!.Name}, " +
                        $"{minTime.ToDateTime()} .. {maxTime.ToDateTime()} limit={ExchangeBase.ExchangeOptions.CandleLimit} added={added}");


                //string text3 = $"{text} retrieved={added} total={candleList.Count}";
                //ScannerLog.Logger.Info(text3);
                //GlobalData.AddTextToLogTab(text3);CandleTime

                while (symbolInterval.CandleList!.ContainsKey(unixLoop))
                    unixLoop += interval.Duration;

                //if (unixLoop == minTime) // not moving forward
                //    break;
                //if (unixLoop == minTime) // not moving forward
                // Since 04-12-2026 also a step back (see the loop in GetCandlesForIntervalAsync). Never back.
                if (unixLoop <= minTime) // not moving forward
                {
                    unixLoop = minTime;
                    // Since 03-12-2026: a window the exchange has nothing in is stepped over (see NextAfterEmptyWindow)
                    CandleTime? next = NextAfterEmptyWindow(symbolInterval, interval, minTime, result.succes, result.count,
                        ExchangeBase.ExchangeOptions.CandleLimit, unixMax);
                    if (next == null)
                        break;
                    GlobalData.AddTextToLogTab($"{symbol.Exchange.Name} {symbol.Name} {interval.Name} no candles from {minTime.ToDateTime()} " +
                        $"up to {next.Value.ToDateTime()} (a full page before that window), the fetch goes on from there");
                    unixLoop = next.Value;
                }

                askedUpTo = unixLoop;
            }
        }


        //if (GlobalData.Settings.General.DebugZoneCandles && (GlobalData.Settings.General.DebugSymbol == symbol.Name || GlobalData.Settings.General.DebugSymbol == ""))
        //    GlobalData.AddTextToLogTab($"Fetch historical data FetchFrom({symbol.Name}, {interval!.Name}, " +
        //        $"{CandleTools.GetUnixDate(unixLoop).ToLocalTime()}, {CandleTools.GetUnixDate(unixMax).ToLocalTime()}) fetched {totalFetched}");

        return (totalFetched > 0, askedFrom, askedUpTo);
    }


    private const uint MinutesPerWeek = 7 * 24 * 60;


    /// <summary>
    /// The open time of the first week since <paramref name="from"/> in which the exchange has candles of
    /// this symbol, for the exchanges where a request before the listing comes back empty and the fetch
    /// would walk through that part page by page. The weeks themselves are not stored. Null (the default)
    /// when the exchange does not need it, did not answer, or the answer does not settle it: the fetch
    /// then simply starts where it was asked to.
    /// </summary>
    protected virtual Task<CandleTime?> FirstWeekWithCandlesAsync(CryptoSymbol symbol, CandleTime from)
    {
        return Task.FromResult<CandleTime?>(null);
    }


    /// <summary>
    /// Where a fetch of [<paramref name="from"/>, <paramref name="until"/>) has to start, given the first
    /// week with candles: never before <paramref name="from"/>, never past <paramref name="until"/>, and on
    /// the grid of the interval.
    /// </summary>
    internal static CandleTime StartOfHistory(CandleTime? firstWeek, CandleTime from, CandleTime until, uint duration)
    {
        if (firstWeek == null || firstWeek.Value <= from)
            return from;
        CandleTime start = IntervalTools.StartOfIntervalCandle(firstWeek.Value, duration);
        if (start <= from)
            return from;
        if (start > until)
            return until;
        return start;
    }


    /// <summary>
    /// True when more than <paramref name="limit"/> candles of [<paramref name="from"/>, <paramref name="until"/>)
    /// are not in the list. Stops counting as soon as the answer is known.
    /// </summary>
    internal static bool MoreMissingThan(CryptoCandleList candles, uint duration, CandleTime from, CandleTime until, long limit)
    {
        long missing = 0;
        for (CandleTime time = from; time < until; time += duration)
        {
            if (!candles.ContainsKey(time))
            {
                missing++;
                if (missing > limit)
                    return true;
            }
        }
        return false;
    }


    /// <summary>
    /// Bulk history from a download archive of the exchange, for the exchanges that publish one
    /// (Binance: data.binance.vision). Adds the candles of [<paramref name="from"/>, <paramref name="until"/>)
    /// it can find there and returns how far that uninterrupted coverage reaches; everything from
    /// there on is left to the api. The default has no archive and returns <paramref name="from"/>.
    /// </summary>
    protected virtual Task<CandleTime> FetchFromArchiveAsync(CryptoSymbol symbol, CryptoInterval interval,
        CandleTime from, CandleTime until)
    {
        return Task.FromResult(from);
    }


    internal static bool CheckFutureCandleReceived(DateTime openTime, CryptoSymbol symbol, CryptoInterval interval,
        decimal closePrice)
    {
        // A kline without a time (DateTime.MinValue) cannot be stored and made the conversion to
        // CandleTime throw, which aborted the whole fetch of that symbol and interval. Kraken Spot
        // sends such a kline for some stablecoin pairs (USDPTUSDC, USDPTUSDT, EUROPUSDC, seen in the
        // nightly candle sync of 14/15-11-2026). Skip the one kline, keep the rest of the batch.
        if (openTime < CandleTime.Epoch)
        {
            ScannerLog.Logger.Debug($"Debug: candle without a valid open time {symbol.Name} {interval.Name} {openTime:yyyy-MM-dd HH:mm}");
            return true;
        }

        CandleTime candleTime = CandleTime.AlignFromDateTime(openTime, interval.Duration);
        CandleTime currentTime = CandleTime.AlignFromDateTime(DateTimeOffset.UtcNow.UtcDateTime, interval.Duration);
        if (candleTime + interval.Duration > currentTime)
        {
            // Report the values the condition above actually compares (the candle's close time
            // against the current candle), not openTime/candleTime - those are the same aligned
            // moment and printed a meaningless "15:55 > 15:55".
            ScannerLog.Logger.Debug($"Debug: future candle {symbol.Name} {interval.Name} " +
                $"close={(candleTime + interval.Duration).ToLocalTime()} > now={currentTime.ToLocalTime()}");
            return true;
        }

        if (closePrice <= 0)
        {
            ScannerLog.Logger.Debug($"Debug: candle with close price 0 {symbol.Name} {interval.Name} {openTime.ToLocalTime()} > {candleTime.ToLocalTime()}");
            return true;
        }
        return false;
    }
}
