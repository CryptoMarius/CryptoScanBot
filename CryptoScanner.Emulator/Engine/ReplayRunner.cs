using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;
using CryptoScanner.Core.Zones;

using Dapper;

using System.Diagnostics;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Progress payload emitted by <see cref="ReplayRunner"/> after each replayed candle.
/// </summary>
public readonly record struct ReplayProgress(int Percent);


/// <summary>
/// Drives the emulator replay. Multi-symbol time-merged feed: the loop walks the replay window one
/// base interval at a time and, for every symbol that has a candle at that step, processes its tick
/// before the clock advances. This matches what a real exchange does — symbols don't run on
/// independent timelines — and is what lets cross-symbol strategies (barometer, trend filters that
/// read other symbols) behave the same way in the emulator as they do live.
///
/// Candles are HANDED OVER, not rebuilt. The fetch already computed and stored every interval, so
/// each chunk loads all of them per symbol (<see cref="SymbolReplay"/>) and the replay passes each
/// candle to the engine at the moment it closes. That keeps the intervals below the base interval
/// up to date as well — synthesis could only ever build upwards — and removes a second candle
/// implementation that can drift from what is stored.
///
/// Two rhythms: the analysis runs once per base candle, the order handling drops to minute
/// resolution as soon as an open position can be moved by that candle. See ProcessComputeAsync.
/// </summary>
public sealed class ReplayRunner
{
    public IProgress<ReplayProgress>? Progress { get; init; }

    /// <summary>
    /// When true, the symbols of each replay minute are processed in parallel (their per-symbol state
    /// is independent). The shared DB flush + zone drain still run serially after the parallel phase,
    /// per minute, so the outcome is deterministic. Set to false for a single-threaded baseline (to
    /// confirm parallel and serial produce the same signals/positions).
    /// <para>
    /// Correction 31-10-2026: since <see cref="SerialTradeHalf"/> is always on, only the COMPUTE half
    /// (phase A: indicators, order fills, signals) runs in parallel when this is true. The trade half
    /// (phase A2) always runs one symbol at a time in symbol order, and the branch that ran the whole
    /// pipeline in parallel (ProcessPerMinuteAsync inside Parallel.ForEachAsync) is never taken - the
    /// serial trade half is the only path in use. False makes phase A serial as well.
    /// </para>
    /// </summary>
    public bool RunParallel { get; init; } = true;

    /// <summary>
    /// Number of days per chunk for the chunked replay loop. When the replay window exceeds this
    /// duration, candles are loaded and replayed one chunk at a time, keeping memory bounded for
    /// runs with many symbols. Set to 0 to disable chunking (load everything up front — original
    /// behaviour). Default is 7 days.
    /// </summary>
    public int ChunkDays { get; init; } = 7;

    /// <summary>
    /// The stored state the run goes on from (an extension, or a resume after a crash); null for a new
    /// run. The replay then starts at the moment of the state instead of at the start of the run, with
    /// the balances, positions, pauses, cooldowns and signals of the state instead of the start capital
    /// (12-12-2026, see RunStateRestore).
    /// </summary>
    internal RunStateRestore? Resume { get; init; }

    /// <summary>
    /// Every so many months of the replayed period (on the first of the month, counted from January) the
    /// run stores an interim state, so a crash costs at most that period (EmulatorDb.SaveCheckpoint).
    /// 0 switches it off.
    /// </summary>
    //public int CheckpointMonths { get; init; } = 2;
    // Every month since 12-12-2026: an interim state costs 4-7 s with the ZigZag in it, eight a run
    public int CheckpointMonths { get; init; } = 1;

    // ───── Per-phase profiling accumulators ─────────────────────────────────────────
    // Raw Stopwatch ticks spent in each hot-loop phase, summed across every processed tick.
    // GetTimestamp() is a static QueryPerformanceCounter read (no allocation), so accumulating
    // per tick is negligible against the engine work it measures. Converted to wall-time and
    // logged once at the end of RunAsync, so a run tells you where its time actually went —
    // candle synthesis, the signal/trade pipeline, zone calculation, or DB flushing — instead
    // of having to guess before optimising.
    private long elapsedProcess1m;
    private long elapsedPipeline;
    private long elapsedZoneDrain;
    private long elapsedFlush;
    private long elapsedBarometer;

    // Wall-clock of the whole RunAsync, and the up-front warmup (PrepareSymbol per symbol). These let
    // the Timing line reconcile against the real run time: the four per-tick buckets above only cover
    // the instrumented phases, so wall − (buckets + warmup) is the "unaccounted" remainder (loop
    // overhead, logging, the per-tick debug block, etc.).
    private readonly Stopwatch runWall = new();
    private long elapsedWarmup;

    // Coarse outer-loop timer: measures the full body of each non-empty iteration (from after the
    // ticksThisMinute.Count == 0 guard to the end of the iteration). The difference between this
    // and the sum of the measured sub-phases (process1m + pipeline + zones + flush) is the overhead
    // that lives inside the loop but outside the fine-grained stopwatches — Parallel.ForEachAsync
    // scheduling, NLog writes, etc. Whatever remains after subtracting outerLoop from wall-warmup
    // is overhead that lives entirely outside the loop (startup/shutdown bookkeeping, etc.).
    private long elapsedOuterLoop;

    // Wall-clock of phase A2, the serial trade half of every minute (see the replay loop). Part of
    // the pipeline bucket; logged on its own so the price of running it serially stays visible.
    private long elapsedSerialTrade;

    // Wall-clock of phase A (the parallel per-symbol compute), of loading the chunks and of booking
    // the funding. Together with the ones above they give a tree of the run in wall-clock seconds:
    // the pipeline bucket adds up the time of all phase A threads, so it is larger than the time on
    // the clock and could not be set next to the serial parts (run 2550: 7129s "measured" in a run of
    // 3648s).
    private long elapsedPhaseA;
    private long elapsedChunkLoad;
    private long elapsedFunding;

    // Whether the trade half of every minute runs one symbol at a time. Always on since 26-10-2026, so
    // every run is repeatable; it was a switch of the run configuration (EmulatorRunConfig.SerialTradeHalf)
    // and the parallel branch below is kept for measuring what it costs. Not const, or the compiler
    // calls that branch unreachable.
    private static readonly bool SerialTradeHalf = true;

    // The interim aggregates of the run, written to its row between two minutes so the Results grid
    // shows live numbers (EmulatorDb.SaveRunningStats). The replay waits while they are computed, so
    // the pause between two saves grows with what one costs: at least RunningStatsMinimumInterval, and
    // at least RunningStatsCostFactor times the previous save - about 5% of the run at most. On a run
    // of 121 coins and 2.6 million signals one save takes seconds, on a small run milliseconds.
    // 05-12-2026: 15 s and 20x cost 149 s (4,3%) in stobb.band run 2530 with 33.000 positions; now at
    // least 2 minutes and 50x the previous save, so at most about 2% of the run. The final numbers are
    // written by FinishRun either way, only the live Results grid updates less often.
    //private static readonly TimeSpan RunningStatsMinimumInterval = TimeSpan.FromSeconds(15);
    //private const int RunningStatsCostFactor = 20;
    private static readonly TimeSpan RunningStatsMinimumInterval = TimeSpan.FromSeconds(120);
    private const int RunningStatsCostFactor = 50;
    private long nextRunningStats;
    private long elapsedRunningStats;
    private int runningStatsCount;

    // Per-decile (0-9% .. 90-99%) wall-clock buckets to pinpoint where the run slows down.
    private readonly long[] decileWallTicks = new long[10];
    private int lastDecile = -1;
    private long decileStart;

    // Snapshot of every accumulator at the end of the previous chunk. The end-of-run report tells you
    // how the TOTAL time was divided, but not which part of it grows as the replay walks forward —
    // that is what the per-chunk delta below answers: every chunk logs the wall time it took plus the
    // increase of each bucket since the previous chunk, so a phase with quadratic behaviour shows up
    // as a steadily rising column instead of being averaged away over the whole run.
    private ProfileSnapshot lastChunkSnapshot;
    private long lastChunkWallTicks;

    // The resolved base interval for this run (set at the start of RunAsync).
    private CryptoInterval activeBaseInterval = null!;

    // The 1m interval, resolved once. Only used when the base interval is coarser than 1m, to keep
    // the 1m CandleList filled for the engine parts that read it directly.
    private CryptoInterval oneMinuteInterval = null!;

    // The market barometer of this run, or null when it is switched off (or when the run replays too
    // few coins to measure one). See BarometerReplay.
    private BarometerReplay? barometer;

    // The funding settlements of the run, booked on the open positions as the clock passes them.
    // Null for an exchange without funding history. See FundingReplay.
    private FundingReplay? funding;

    // The market state at every whole hour, stored with the run for the capital tab. See MarketStateRecorder.
    private MarketStateRecorder? marketStateRecorder;

    // Which coins have their candles in memory. See CoinParticipation.
    private CoinParticipation participation = null!;
    private long elapsedJoin;

    // The barometer of the replay that has ended, also after a Stop, for SaveBarometerCandles
    private BarometerReplay? finishedBarometer;


    /// <summary>
    /// Per-symbol replay data for one chunk: the already-stored candles of EVERY interval, plus a
    /// cursor per interval saying how far they have been handed to the engine.
    ///
    /// <see cref="AdvanceTo"/> copies the candles that have CLOSED at the given clock time into the
    /// symbol's CandleList. No synthesis: the fetch already computed and stored every interval, so
    /// rebuilding them from a lower one during the replay is work that has been done before — and a
    /// second implementation that can drift away from the stored candles. It also means intervals
    /// below the base interval (2m..10m on a 15m run) simply keep up, which synthesis could not do
    /// because it only ever builds upwards.
    /// </summary>
    internal sealed class SymbolReplay
    {
        public required CryptoSymbol Symbol { get; init; }
        public required Dictionary<CryptoIntervalPeriod, CryptoCandleList> Candles { get; init; }

        /// <summary>
        /// Whether the coin takes part (CoinParticipation). When it does not, <see cref="Candles"/> only
        /// holds the 1h candles its volume is counted from, and it is not analysed.
        /// </summary>
        public bool Active { get; set; }

        private readonly Dictionary<CryptoIntervalPeriod, CandleTime> cursor = [];

        public void ResetCursors(CandleTime windowFrom)
        {
            cursor.Clear();
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                // Start at the first boundary of this interval at or after the window start.
                uint aligned = windowFrom.Minutes - (windowFrom.Minutes % interval.Duration);
                cursor[interval.IntervalPeriod] = new CandleTime(aligned);
            }
        }

        /// <summary>
        /// The coin joins at <paramref name="closeTime"/>, the end of the base candle that opened at
        /// <paramref name="openTime"/>: the history of every interval but the 1h one (which it already
        /// has) into the candle lists, the rest of the chunk up to <paramref name="loadTo"/> into
        /// <see cref="Candles"/>. The same depth as the warmup of a run. The base candle that just closed
        /// goes into both, because this minute is still analysed for the coin.
        /// </summary>
        /// <para>
        /// A coin that was parked (<paramref name="parkedSince"/>, the moment it left) only gets the candles
        /// it missed: from the chunk when it left in this same chunk, otherwise from the database. An interval
        /// that missed more than the warmup depth starts again (CoinParticipation.MissedTooMuch).
        /// </para>
        public void Join(CandleTime openTime, CandleTime closeTime, CandleTime loadTo, CryptoInterval baseInterval, CandleTime? parkedSince = null)
        {
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                CryptoSymbolInterval symbolInterval = Symbol.GetSymbolInterval(interval.IntervalPeriod);
                bool startsAgain = parkedSince is not CandleTime leftAt || CoinParticipation.MissedTooMuch(interval, leftAt, closeTime);
                if (parkedSince != null && startsAgain)
                    CoinParticipation.ReleaseTrend(symbolInterval);

                if (interval.IntervalPeriod == CoinParticipation.KeptInterval)
                    continue;
                // Still there from before it left; AdvanceTo below hands over what it missed
                if (parkedSince != null && Candles.ContainsKey(interval.IntervalPeriod))
                    continue;

                CryptoCandleList history = symbolInterval.CandleList;
                CryptoCandleList ahead = [];
                CandleTime from = new(closeTime.Minutes - (uint)IndicatorWarmup.WarmupDepth(interval) * interval.Duration);
                if (!startsAgain)
                    from = parkedSince!.Value.AlignToIntervalMinutes(interval.Duration);
                else if (parkedSince != null)
                {
                    // What is left from before it was parked ends before the history that is loaded here
                    history.Clear();
                    symbolInterval.SynthesizedFrom = null;
                }
                foreach (CryptoCandle candle in CandleSource.Load(Symbol, interval, from, loadTo))
                {
                    bool closed = candle.OpenTime + interval.Duration <= closeTime;
                    if (closed)
                        history.TryAdd(candle.OpenTime, candle);
                    if (!closed || (interval.IntervalPeriod == baseInterval.IntervalPeriod && candle.OpenTime >= openTime))
                        ahead.TryAdd(candle.OpenTime, candle);
                }
                Candles[interval.IntervalPeriod] = ahead;
                cursor[interval.IntervalPeriod] = closeTime.AlignToIntervalMinutes(interval.Duration);
            }
            Active = true;
            if (parkedSince != null)
                AdvanceTo(closeTime);
        }


        /// <summary>
        /// The coin leaves and is parked: the candles ahead stay for the rest of the chunk, but only the 1h
        /// ones are still handed over.
        /// </summary>
        public void Park() => Active = false;


        /// <summary>The coin leaves: the candles ahead go, except the 1h ones.</summary>
        public void Leave()
        {
            foreach (CryptoIntervalPeriod period in Candles.Keys.ToList())
            {
                if (period != CoinParticipation.KeptInterval)
                    Candles.Remove(period);
            }
            Active = false;
        }


        /// <summary>
        /// Hands over every candle that is complete at <paramref name="clockTime"/>. A candle counts
        /// as complete when its close time has been reached — handing it over earlier would let the
        /// analysis read a bar that is still forming.
        /// </summary>
        public void AdvanceTo(CandleTime clockTime)
        {
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                if (!Candles.TryGetValue(interval.IntervalPeriod, out CryptoCandleList? source))
                    continue;
                // A parked coin stands still, but for the candles its volume is counted from
                if (!Active && interval.IntervalPeriod != CoinParticipation.KeptInterval)
                    continue;

                CryptoSymbolInterval symbolInterval = Symbol.GetSymbolInterval(interval.IntervalPeriod);
                //bool isDaily = interval.IntervalPeriod == CryptoIntervalPeriod.interval1d;
                bool isHourly = interval.IntervalPeriod == CryptoIntervalPeriod.interval1h;
                CandleTime at = cursor[interval.IntervalPeriod];
                while (at + interval.Duration <= clockTime)
                {
                    if (source.TryGetValue(at, out CryptoCandle candle))
                    {
                        symbolInterval.CandleList.TryAdd(at, candle);

                        // The symbol's 24 hour volume, taken from the day being replayed instead of
                        // from the last "fetch symbols". See EmulatorVolume for why.
                        //if (isDaily)
                        //    EmulatorVolume.ApplyDailyVolume(Symbol, candle);
                        // Rolling over the last 24 closed hours since 06-12-2026, as the ticker of the
                        // live scanner, instead of yesterday's daily candle (EmulatorVolume.ApplyRollingVolume).
                        if (isHourly)
                            EmulatorVolume.ApplyRollingVolume(Symbol, at);
                    }
                    at += interval.Duration;
                }
                cursor[interval.IntervalPeriod] = at;
            }
        }
    }


    private static void ReceivedCreatedSignals(CryptoSignal signal)
    {
        //GlobalData.CreatedSignalCount++;
        string text = "Signal " + signal.Symbol.Name + " " + signal.Interval.Name + " " + signal.SideText + " " + signal.StrategyText + " " + signal.EventText;
        GlobalData.AddTextToLogTab(text);
    }

    public async Task RunAsync(EmulatorRunConfig config, CancellationToken ct)
    {
        var exchange = GlobalData.ActiveExchange!;
        GlobalData.AnalyzeSignalCreated = ReceivedCreatedSignals;

        // The replay always runs on the active exchange; config.ExchangeName does not choose it. When
        // the two differ (after an exchange switch in Setup, or a run configuration copied from
        // another session) the run row and its checksum named an exchange that was never replayed.
        // Say so, and put the exchange that is replayed on the run row (31-10-2026).
        if (!string.IsNullOrEmpty(config.ExchangeName) && !string.Equals(config.ExchangeName, exchange.Name, StringComparison.Ordinal))
        {
            GlobalData.AddErrorToLogTab($"Run configuration names exchange \"{config.ExchangeName}\", but the replay runs on the active " +
                $"exchange \"{exchange.Name}\"; the run is stored with \"{exchange.Name}\"");
            EmulatorDb.CorrectRunExchangeName(exchange.Name);
        }

        // Enable the per-candle pipeline profiler for this run (off in the live scanner). It breaks
        // NewCandleArrivedAsync down into indicators / algorithms / trade handling / position check,
        // so the LogPhaseTimings summary can show where the dominant "pipeline" time actually goes.
        PipelineProfiler.Reset();
        // Same reason: a second run in the same queue has to report its own candle gaps, not stay
        // quiet because the previous run already mentioned that symbol.
        ZoneCandleGaps.Reset();
        PipelineProfiler.Enabled = true;
        // The writes of the trader go to the save queue and are written in phase B at the end of
        // every minute (TradeWrites); nothing reads those rows back during the run. Off again after
        // the final flush below, so whatever happens after the run writes directly as before.
        if (GlobalData.ThreadSaveObjects != null)
        {
            GlobalData.ThreadSaveObjects.DeferTradeWrites = true;
            // Every row of the run stays in memory (RunStore): signals, zones, positions, orders,
            // trades, balances and the capital line. The Ids continue above the rows in the tables.
            if (GlobalData.CurrentEmulatorRunId is int storeRunId)
            {
                using CryptoDatabase idDatabase = new();
                idDatabase.Open();
                StepTiming.Measure("start of the run store", () => RunStore.Start(idDatabase, storeRunId));
            }
        }
        runWall.Restart();
        try
        {
            // Resolve the base interval from the run config (default "1m" for full precision).
            string baseIntervalName = config.BaseInterval ?? "1m";
            if (!GlobalData.IntervalListPeriodName.TryGetValue(baseIntervalName, out CryptoInterval? baseInterval))
                throw new InvalidOperationException($"Base interval '{baseIntervalName}' not registered in GlobalData.IntervalListPeriodName.");
            activeBaseInterval = baseInterval;

            if (!GlobalData.IntervalListPeriodName.TryGetValue("1m", out CryptoInterval? interval1m))
                throw new InvalidOperationException("1m interval not registered in GlobalData.IntervalListPeriodName.");
            oneMinuteInterval = interval1m;

            //CandleTime replayFrom = CandleTime.AlignFromDateTime(config.FromDate, baseInterval.Duration);
            // A run that goes on from a stored state replays from the moment of that state
            CandleTime replayFrom = CandleTime.AlignFromDateTime(Resume?.Time ?? config.FromDate, baseInterval.Duration);
            CandleTime replayTo = CandleTime.AlignFromDateTime(config.ToDate, baseInterval.Duration);
            // The end is exclusive (see EmulatorRunConfig.ToDate): the last base candle closes at
            // replayTo, so the day ToDate itself is not replayed. Said once, because the run label
            // ("from..to") reads as if that day were included.
            GlobalData.AddTextToLogTab($"Replay window: {replayFrom.ToDateTime():yyyy-MM-dd HH:mm} up to {replayTo.ToDateTime():yyyy-MM-dd HH:mm} UTC " +
                $"(the end is exclusive, {replayTo.ToDateTime():yyyy-MM-dd} itself is not replayed)");

            // Advance the emulator clock to the END of the replay window before loading candles.
            // LoadCandlesInRange applies an "OpenTime <= Clock.UtcNow" filter when
            // CurrentEmulatorRunId is set (which StartRun already did). Without this, a stale
            // clock left over from a cancelled previous run (or a fresh app start) would clip the
            // warmup and replay candle loads to whatever date the clock happened to be frozen at.
            // The replay loop resets the clock minute-by-minute anyway once it starts.
            if (GlobalData.Clock is EmulatorClock preClock)
                preClock.UtcNow = replayTo.ToDateTime();
            // From here on the clock belongs to this run, and so does the time of the log lines
            ScannerLog.ReplayActive = true;

            // ───── Resolve symbols ──────────────────────────────────────────────────
            // Always the whole exchange (29-12-2026): there is no coin list any more. The minimum volume
            // decides during the run which coins trade. A coin without candles in the period is left out:
            // it cannot do anything, and it would count as a coin of the barometer.
            ct.ThrowIfCancellationRequested();
            List<CryptoSymbol> exchangeSymbols = RunSymbols.WholeExchange(exchange);
            List<CryptoSymbol> symbols = StepTiming.Measure("coins with candles",
                () => RunSymbols.WithCandles(exchange, exchangeSymbols, replayFrom, replayTo - 1u));
            if (symbols.Count == 0)
                throw new InvalidOperationException($"None of the {exchangeSymbols.Count} coins of {exchange.Name} has candles between " +
                    $"{replayFrom.ToDateTime():yyyy-MM-dd} and {replayTo.ToDateTime():yyyy-MM-dd}. Fetch the candles first.");
            GlobalData.AddTextToLogTab($"Coins: {symbols.Count} of the {exchangeSymbols.Count} active coins of {exchange.Name} have candles in this period");

            // A run that goes on needs the coins it still has a position in, also one that has been
            // delisted since the state was stored (RunStateRestore.RestoreTrading refuses without them).
            if (Resume != null)
            {
                foreach (string name in Resume.PositionSymbols())
                {
                    // Not found: RestoreTrading says so, by name
                    if (exchange.TryGetSymbolByPair(name, out CryptoSymbol? held) && !symbols.Contains(held))
                        symbols.Add(held);
                }
            }

            // Sorted by name so the processing order does not depend on how the symbols happen to be
            // ordered in the run config — reordering that list must not change the outcome of a run.
            // Ordinal, not culture-aware, so the order is the same on every machine.
            symbols.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));


            // ───── Reset all transient state from any previous run ────────────────
            //ResetRunState(exchange, symbols);
            StepTiming.Measure("reset of the run state", () => ResetRunState(exchange, symbols));
            AssertCleanState(exchange, symbols);

            // ───── Hand out the paper-trading start capital ─────────────────────────
            // After the clean-state assert on purpose: the assert wants an empty asset list, and the
            // seeding is what fills it. Every run therefore starts with exactly the same amount of
            // money, so two runs over the same period stay comparable.
            //decimal startCapital = config.StartCapital > 0 ? config.StartCapital : PaperAssets.DefaultStartCapital;
            // The default paper assets of the settings are passed as an empty list: they are the start
            // of a paper account in the scanner, not of a run. Letting a filled list win here put every
            // HyperLiquid run of Session1 on 2.000 USDC while the run row and the label said 100.000
            // (26-10-2026). The run row stores this amount, so it is the amount the run started with.
            //PaperAssets.ResetAssets(exchange, startCapital, []);
            // Later on 26-10-2026 the other way round: the run configuration has no start capital any
            // more and the Default column of Paper assets (Settings.Trading.PaperAssetDefaults, of this
            // session, after the TradingOverrides of a queue entry) IS the start, the same list the
            // scanner resets with. One place, so the amount on screen cannot differ from the amount
            // the run got. No fallback: an empty list starts the run with nothing and says so.
            //PaperAssets.ResetAssets(exchange, 0m);
            //StepTiming.Measure("start capital (reset of the paper assets)", () => PaperAssets.ResetAssets(exchange, 0m));
            // A run that goes on gets the balances it had, not the start capital
            if (Resume != null)
            {
                Resume.RestoreAssets(exchange);
                GlobalData.AddTextToLogTab($"Balances of the stored state: {exchange.Data.AssetList.Count} asset(s), no start capital handed out");
            }
            else
                StepTiming.Measure("start capital (reset of the paper assets)", () => PaperAssets.ResetAssets(exchange, 0m));
            // A filled default asset list is the starting point of the run, and then this amount is
            // not used at all - worth saying, because the run label still carries it.
            //int assetDefaults = GlobalData.Settings.Trading.PaperAssetDefaults.Count;
            //if (assetDefaults > 0)
            //    GlobalData.AddTextToLogTab($"Start capital: the {assetDefaults} default asset(s) of the settings");
            //else
            //GlobalData.AddTextToLogTab($"Start capital: {startCapital:N2} per quote coin");
            List<CryptoPaperAssetDefault> startBalances = EmulatorStartCapital.Normalise(GlobalData.Settings.Trading.PaperAssetDefaults);
            if (startBalances.Count > 0)
                GlobalData.AddTextToLogTab("Start capital (Trading.PaperAssetDefaults, settings or queue entry): " +
                    string.Join(", ", startBalances.Select(d => $"{d.Name} {d.Total:N2}")));
            else
                GlobalData.AddErrorToLogTab("Start capital: nothing - Trading.PaperAssetDefaults is empty in the settings and the queue " +
                    "entry gives none in TradingOverrides, so this run cannot open a position that needs money");

            // The first point of the capital line: the start capital, stamped with the first day of
            // the run. The date is handed in because the clock is parked on the END of the replay
            // window at this moment (see the preClock above), and a snapshot stamped there would put
            // the start capital behind the result of the run.
            //AssetSnapshotTools.Capture(exchange, replayFrom.ToDateTime());
            // Moved below the warmup on 31-10-2026 (CaptureStartCapital): here every LastPrice had just
            // been reset, so a default in another coin than the reference coin ("0,1 BTC") counted as 0
            // on the first day of the capital line.

            // ───── Warmup all symbols up-front ──────────────────────────────────────
            long warmupStart = Stopwatch.GetTimestamp();
            EmulatorVolume.ResetDiagnostics();
            // Since 30-12-2026 the whole history only for the coins that take part; the others get their 1h
            // candles, for the volume (CoinParticipation)
            participation = new CoinParticipation(exchange, symbols);
            HashSet<string>? storedCoins = Resume?.ActiveCoins();
            HashSet<string> positionCoins = [.. Resume?.PositionSymbols() ?? []];
            Dictionary<string, CryptoSymbol> parkedCoins = [];
            Dictionary<string, CandleTime> storedParked = Resume?.ParkedCoins().ToDictionary(p => p.Key, p => new CandleTime(p.Value)) ?? [];
            foreach (var symbol in symbols)
            {
                ct.ThrowIfCancellationRequested();
                //IndicatorWarmup.WarmupSymbol(symbol, replayFrom);
                IndicatorWarmup.WarmupVolume(symbol, replayFrom);
                if (participation.TakesPartAtStart(symbol, Resume != null, storedCoins, positionCoins))
                {
                    participation.AddAtStart(symbol);
                    IndicatorWarmup.WarmupOtherIntervals(symbol, replayFrom);
                }
                else if (storedParked.TryGetValue(symbol.Name, out CandleTime leftAt))
                {
                    // Its candles as they were when it left, the rest follows when it comes back
                    IndicatorWarmup.WarmupOtherIntervals(symbol, leftAt);
                    parkedCoins[symbol.Name] = symbol;
                }
            }
            // In the order they left, which decides which one goes first
            foreach (var (name, _) in Resume?.ParkedCoins() ?? [])
            {
                if (parkedCoins.TryGetValue(name, out CryptoSymbol? parkedSymbol))
                    participation.ParkAtStart(parkedSymbol, storedParked[name]);
            }
            elapsedWarmup = Stopwatch.GetTimestamp() - warmupStart;
            GlobalData.AddTextToLogTab($"Coins with their candles in memory at the start: {participation.ActiveCount} of {symbols.Count}, " +
                $"the others join above {CryptoSymbol.VolumeThresholdEnterFactor:0.##} x the minimum volume");
            GlobalData.AddTextToLogTab($"Warmup ({symbols.Count} symbol(s)): " +
                $"{(double)elapsedWarmup / Stopwatch.Frequency:F1}s " +
                $"[base interval: {baseInterval.Name}]");

            // The first point of the capital line, after the warmup since 31-10-2026 (see above)
            //CaptureStartCapital(exchange, symbols, replayFrom);
            // A run that goes on continues its capital line, and gets its positions, pauses, cooldowns
            // and waiting signals back now that the warmup has loaded their candles
            if (Resume != null)
            {
                StepTiming.Measure("state of the run put back", () => RestoreState(exchange, symbols));
                // A state from before 30-12-2026 holds the trend of every coin, also of one that does not take part
                // (since 31-12-2026 a coin can be parked, and then it does keep it)
                foreach (var symbol in symbols.Where(s => !participation.IsActive(s) && participation.ParkedSince(s) == null))
                    CoinParticipation.Release(symbol);
            }
            else
                CaptureStartCapital(exchange, symbols, replayFrom);

            // The volume follows the replayed day from here on, so say so - the minimum-volume check
            // is the symbol selection in practice, and a silent switch of what feeds it would make
            // this run incomparable with every earlier one without a trace in the log.
            //GlobalData.AddTextToLogTab($"Volume: taken from the daily candle being replayed" +
            // Rolling over the last 24 closed hours since 06-12-2026 (EmulatorVolume.ApplyRollingVolume)
            GlobalData.AddTextToLogTab($"Volume: rolling 24 hours from the replayed 1h candles" +
                (EmulatorVolume.SymbolsWithoutDailyVolume > 0
                    ? $" ({EmulatorVolume.SymbolsWithoutDailyVolume} symbol(s) start at zero, no daily candle in the warmup)"
                    : ""));


            // ───── Filters that read BTC ────────────────────────────────────────────
            // The same rule as the barometer below (31-10-2026). Only the coins of the run get candles,
            // so a BTC filter (BtcMove, the BTC part of the market state, the market exit on BTC) on a
            // run without BTC of that quote coin reads nothing, and a missing value lets everything
            // through without a word. Refuse to start instead. A quote coin whose BTC pair does not
            // exist on the exchange at all is left alone: the live scanner has no value there either.
            // Before the barometer on purpose: a run that stops here must not touch the stored series.
            List<string> btcConditions = ActiveBtcConditions();
            if (btcConditions.Count > 0)
            {
                List<string> missingBtc = MissingBtcSymbols(exchange, symbols);
                if (missingBtc.Count > 0)
                    throw new InvalidOperationException(
                        $"This run does not replay {string.Join(", ", missingBtc)} while {btcConditions.Count} condition(s) read BTC: " +
                        $"{string.Join(", ", btcConditions)}. Without its candles those conditions let everything through. " +
                        "Fetch the candles of the BTC pair, or switch the conditions off.");
            }


            // ───── Market barometer ─────────────────────────────────────────────────
            // A replay used to run without one: the live calculation walks the full symbol pool on a
            // timer and that timer does not run here. The result was not that barometer conditions
            // were skipped but that they passed against a value that was never calculated, and that
            // every position of every run carried a barometer of zero. Both are fixed here, and a
            // condition that cannot be measured now stops the run instead of quietly deciding it.
            List<string> barometerConditions = BarometerReplay.ActiveConditions();
            if (config.CalculateBarometer)
            {
                barometer = new BarometerReplay(exchange, symbols);
                if (!barometer.HasEnoughSymbols)
                {
                    if (barometerConditions.Count > 0)
                        throw new InvalidOperationException(
                            $"This run replays too few coins for a barometer ({barometer.SymbolCountText}) while " +
                            $"{barometerConditions.Count} barometer condition(s) are set: {string.Join(", ", barometerConditions)}. " +
                            $"A barometer needs at least {BarometerReplay.MinimumSymbols} coins per quote coin.");

                    GlobalData.AddTextToLogTab($"Barometer: too few coins to measure one ({barometer.SymbolCountText}), " +
                        "so it stays empty for this run");
                    barometer = null;
                }
                else
                {
                    GlobalData.AddTextToLogTab($"Barometer: {barometer.SymbolCountText} coin(s), intervals {barometer.IntervalText}" +
                        (barometerConditions.Count > 0 ? $", conditions: {string.Join(", ", barometerConditions)}" : ", no conditions"));

                    // Only now that the barometer is kept: the marker of a series this run overwrites
                    // goes, and the quote coins with too few coins are marked neutral (31-10-2026).
                    // Not later than the present: a coin listed after today is no reason to measure again
                    CandleTime barometerUntil = CandleTime.AlignFromDateTime(DateTime.UtcNow, 1);
                    if (replayTo - 1u < barometerUntil)
                        barometerUntil = replayTo - 1u;
                    StepTiming.Measure("check of the barometer series",
                        () => barometer.BeginRun(replayFrom, barometerUntil, exchangeSymbols));

                    // A barometer for the first replayed minute as well. The loop measures after each
                    // minute, so the first one had none, and since 31-10-2026 a missing barometer
                    // refuses (BarometerHelper) - in the trader it even removes the signal and pauses
                    // the side for five minutes. Measured over the warmup, at the minute before the start.
                    barometer.MeasureBeforeStart(replayFrom - 1u);
                }
            }
            else if (barometerConditions.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The barometer is switched off for this run while {barometerConditions.Count} barometer condition(s) are set: " +
                    $"{string.Join(", ", barometerConditions)}. Those would be tested against a value that is never calculated, " +
                    "which lets everything through or refuses everything without saying so.");
            }
            else
            {
                GlobalData.AddTextToLogTab("Barometer: switched off for this run");
            }

            // ───── Funding ──────────────────────────────────────────────────────────
            // The settlements of the perpetuals, booked on the open positions (FundingReplay).
            // Only when the run asks for it: off by default, see EmulatorRunConfig.BookFunding
            if (config.BookFunding)
                funding = FundingReplay.Create(exchange, symbols, replayFrom, replayTo);
            else
            {
                funding = null;
                GlobalData.AddTextToLogTab("Funding: switched off for this run");
            }

            // ───── Market state per hour, for the capital tab ───────────────────────
            marketStateRecorder = MarketStateRecorder.Create(symbols);
            // The hours of the period before, from the run row
            if (Resume != null && GlobalData.CurrentEmulatorRunId is int seedRunId)
                marketStateRecorder?.Seed(ReadRunColumn(seedRunId, "MarketStateJson"), replayFrom);

            // The next interim state: the first of a month counted from January, after the start
            DateTime? nextCheckpoint = NextCheckpoint(replayFrom.ToDateTime());
            // The close of the last minute that was traded completely: where a Stop saves the run
            CandleTime? lastTradedClose = null;

            // ───── Determine chunks ─────────────────────────────────────────────────
            uint chunkMinutes = ChunkDays > 0 ? (uint)ChunkDays * 24 * 60 : 0;
            //bool useChunks = chunkMinutes > 0 && (replayTo.Minutes - replayFrom.Minutes) > chunkMinutes;
            // Counted from the start of the run, also when it goes on from a stored state: the chunk
            // boundaries are where the memory is pruned, the ZigZag lists of the trend included, so a
            // run that goes on has to prune on the same moments as the run in one go (see ReplayChunk.Resolve)
            CandleTime chunkOrigin = CandleTime.AlignFromDateTime(config.FromDate, baseInterval.Duration);
            if (chunkOrigin > replayFrom)
                chunkOrigin = replayFrom;
            bool useChunks = chunkMinutes > 0 && (replayTo.Minutes - chunkOrigin.Minutes) > chunkMinutes;

            // A run that goes on from a chunk boundary: the state was taken at the end of that chunk,
            // before the run in one go pruned its memory there, so prune now with the same boundary.
            if (Resume != null && useChunks && replayFrom > chunkOrigin && (replayFrom.Minutes - chunkOrigin.Minutes) % chunkMinutes == 0)
            {
                int prunedAtStart = 0;
                foreach (var symbol in symbols)
                    prunedAtStart += await CandleTools.CleanCandleDataAsync(symbol, null, interval => ChunkCutoff(replayFrom, interval));
                GlobalData.AddTextToLogTab($"Chunk boundary {replayFrom.ToDateTime():yyyy-MM-dd HH:mm}: pruned {prunedAtStart} old candles from memory, as the run in one go did here");
            }

            // Every ZigZag built on the warmup, on the same moment for every coin (13-12-2026). Until then
            // a coin built its ZigZag on its first signal, over whatever the memory held at that moment;
            // see FeedAllZigZags for why they are now fed on fixed moments. A run that goes on has them
            // back from the stored state, and this only feeds what is missing there.
            await FeedAllZigZagsAsync(ActiveSymbols(symbols), "start");

            EmulatorClock? emulatorClock = GlobalData.Clock as EmulatorClock;
            long processedBars = 0;
            int lastReportedPercent = -1;
            var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };

            // Estimate total bars for progress: replay steps × symbols
            //int totalBars = (int)((replayTo.Minutes - replayFrom.Minutes) / baseInterval.Duration) * symbols.Count;
            // The replayed minutes since 30-12-2026: how many coins take part changes during the run
            long totalMinutes = replayTo.Minutes - replayFrom.Minutes;

            // ───── Chunk loop (or single pass when chunking is off) ──────────────────
            int chunkIndex = 0;
            CandleTime windowFrom = replayFrom;
            while (windowFrom < replayTo)
            {
                if (ct.IsCancellationRequested)
                    break;

                // See ReplayChunk for what From / LastBaseOpen / End mean and why they differ.
                //ReplayChunk chunk = ReplayChunk.Resolve(windowFrom, replayTo, chunkMinutes, baseInterval.Duration);
                ReplayChunk chunk = ReplayChunk.Resolve(windowFrom, replayTo, chunkMinutes, baseInterval.Duration, chunkOrigin);
                CandleTime windowTo = chunk.LastBaseOpen;

                // Advance the clock to the end of this chunk BEFORE loading its candles.
                // LoadCandlesInRange clips every read to "OpenTime <= Clock.UtcNow" while a run is
                // active, and after the previous chunk the clock is parked at that chunk's last
                // replayed minute — which would clip the entire new chunk to (almost) nothing and
                // starve the replay from chunk 2 onwards. The replay loop below resets the clock
                // minute-by-minute anyway once it starts.
                //
                // chunk.End, not windowTo: windowTo is the OPEN time of the last base candle, and
                // this clip is applied to the loading below. Parking the clock there silently undid
                // the wider load window (chunk.LoadTo) — the 1m candles of the last base candle were
                // requested but clipped away again, so the newest 1m candle stayed a base interval
                // stale and orders derived from it were stamped into the past.
                if (emulatorClock != null)
                    emulatorClock.UtcNow = chunk.End.ToDateTime();

                // Load the stored candles of EVERY interval for this chunk. The replay hands them to
                // the engine as they close (SymbolReplay.AdvanceTo) instead of rebuilding the higher
                // timeframes from a lower one — the fetch computed them once and wrote them away, so
                // recomputing them here is duplicated work AND a second implementation that can drift
                // from what is stored.
                //
                // Loaded in parallel: one symbol on one thread took 5.5s per chunk on 121 coins (214s of
                // a 2415s run, 11-10-2026) while the other cores sat idle. Every load opens its own
                // read connection, and the result array keeps the symbol order, so the replay is the same.
                var loadedReplays = new SymbolReplay[symbols.Count];
                int chunkBars = 0;
                long loadStart = Stopwatch.GetTimestamp();
                Parallel.For(0, symbols.Count, parallelOptions, index =>
                {
                    var symbol = symbols[index];
                    Dictionary<CryptoIntervalPeriod, CryptoCandleList> perInterval = [];
                    bool active = participation.IsActive(symbol);
                    foreach (CryptoInterval interval in GlobalData.IntervalList)
                    {
                        // A coin that does not take part only needs the candles its volume is counted from
                        if (!active && interval.IntervalPeriod != CoinParticipation.KeptInterval)
                            continue;
                        CryptoCandleList list = IndicatorWarmup.LoadReplayCandles(
                            symbol, chunk.LoadFrom(interval.Duration), chunk.LoadTo, interval);
                        perInterval[interval.IntervalPeriod] = list;
                        if (interval.IntervalPeriod == baseInterval.IntervalPeriod)
                            Interlocked.Add(ref chunkBars, list.Count);
                    }
                    var replay = new SymbolReplay { Symbol = symbol, Candles = perInterval, Active = active };
                    replay.ResetCursors(windowFrom);
                    loadedReplays[index] = replay;
                });
                var replays = new List<SymbolReplay>(loadedReplays);
                // The stored barometer series of this chunk, so a reused series is really read back
                // (see BarometerReplay.LoadStoredSeries for what happened without this).
                barometer?.LoadStoredSeries(windowFrom, chunk.End);
                long loadElapsed = Stopwatch.GetTimestamp() - loadStart;
                elapsedChunkLoad += loadElapsed;

                if (useChunks)
                {
                    chunkIndex++;
                    GlobalData.AddTextToLogTab(
                        $"Chunk {chunkIndex}: {windowFrom.ToDateTime():yyyy-MM-dd} → {windowTo.ToDateTime():yyyy-MM-dd}, " +
                        $"{chunkBars} bars loaded in {(double)loadElapsed / Stopwatch.Frequency:F1}s, " +
                        $"{participation.ActiveCount} of {symbols.Count} coins take part");
                }

                // ───── Time-merged replay loop for this chunk ────────────────────────
                for (CandleTime openTime = windowFrom; openTime <= windowTo; openTime += baseInterval.Duration)
                {
                    if (ct.IsCancellationRequested)
                        break;

                    CandleTime closeTime = openTime + baseInterval.Duration;
                    if (emulatorClock != null)
                        emulatorClock.UtcNow = closeTime.ToDateTime();

                    // The funding settled up to the end of this minute, before phase A: a position
                    // closed on this minute still pays it, one opened on it does not (FundingReplay).
                    // Before the "no ticks" skip, so a quiet minute cannot move a settlement later.
                    if (funding != null)
                    {
                        long fundingStart = Stopwatch.GetTimestamp();
                        funding.BookUpTo(closeTime);
                        elapsedFunding += Stopwatch.GetTimestamp() - fundingStart;
                    }

                    // The coins that reached the volume limit with the hour that has just closed, before
                    // the minute is analysed, so it is analysed for them as well
                    if (closeTime % HourMinutes == 0)
                        await JoinCoinsAsync(replays, openTime, closeTime, chunk, parallelOptions);

                    List<(SymbolReplay Replay, CryptoCandle Candle)> ticksThisMinute = [];
                    foreach (var replay in replays)
                    {
                        if (!replay.Active)
                            continue;
                        if (replay.Candles[activeBaseInterval.IntervalPeriod].TryGetValue(openTime, out CryptoCandle candle))
                            ticksThisMinute.Add((replay, candle));
                    }
                    if (ticksThisMinute.Count == 0)
                        continue;

                    long iterStart = Stopwatch.GetTimestamp();

                    if (!SerialTradeHalf && RunParallel && ticksThisMinute.Count > 1)
                    {
                        // ── Phase A, unsplit: the whole pipeline of every symbol in parallel ─────
                        // The behaviour before 13-10-2026, by choice (EmulatorRunConfig.SerialTradeHalf).
                        // Repeatable only while neither the money nor the slots run out.
                        await Parallel.ForEachAsync(ticksThisMinute, parallelOptions,
                            async (item, _) => await ProcessPerMinuteAsync(item.Replay, item.Candle, openTime, closeTime));
                    }
                    else
                    {
                        // ── Phase A: per-symbol compute (indicators, order fills, signals) ────────
                        // Only what touches the symbol itself. The decisions that read the free balance
                        // and the slots wait for phase A2: run in parallel, whichever thread came first
                        // got the last slot or the last money, and the same run gave a different result
                        // every time (Session2 runs 49 and 71, 13-10-2026).
                        var monitors = new PositionMonitor?[ticksThisMinute.Count];
                        long phaseAStart = Stopwatch.GetTimestamp();

                        // Hand every symbol its closed candles (and, at midnight, its new 24 hour
                        // volume) BEFORE any symbol starts computing. Phase A also reads OTHER symbols:
                        // the market exit averages the 1h candles of every coin with enough volume
                        // (MarketMove.Since). With the hand-over inside each symbol's own thread, which
                        // coins had their new candle and volume at that moment depended on which thread
                        // came first, and the first answer is cached for the hour. Run 2558 (repeat of
                        // 2550) missed the market exit of 29-06-2026 00:00 on four positions that way:
                        // -3.02% in 2550, just short of 3% in 2558. Each symbol only writes itself
                        // here, so the hand-over itself may still run in parallel.
                        var computes = new bool[ticksThisMinute.Count];
                        if (RunParallel && ticksThisMinute.Count > 1)
                            Parallel.For(0, ticksThisMinute.Count, parallelOptions,
                                index => computes[index] = AdvanceForCompute(ticksThisMinute[index].Replay, ticksThisMinute[index].Candle, closeTime));
                        else
                        {
                            for (int index = 0; index < ticksThisMinute.Count; index++)
                                computes[index] = AdvanceForCompute(ticksThisMinute[index].Replay, ticksThisMinute[index].Candle, closeTime);
                        }

                        if (RunParallel && ticksThisMinute.Count > 1)
                        {
                            await Parallel.ForEachAsync(Enumerable.Range(0, ticksThisMinute.Count), parallelOptions,
                                async (index, _) => monitors[index] = computes[index] ? await ProcessComputeAsync(
                                    ticksThisMinute[index].Replay, ticksThisMinute[index].Candle, openTime, closeTime) : null);
                        }
                        else
                        {
                            for (int index = 0; index < ticksThisMinute.Count; index++)
                                monitors[index] = computes[index] ? await ProcessComputeAsync(
                                    ticksThisMinute[index].Replay, ticksThisMinute[index].Candle, openTime, closeTime) : null;
                        }
                        elapsedPhaseA += Stopwatch.GetTimestamp() - phaseAStart;

                        // ── Phase A2: the trade half, one symbol at a time in symbol order ──────────
                        long serialStart = Stopwatch.GetTimestamp();
                        for (int index = 0; index < ticksThisMinute.Count; index++)
                        {
                            using PositionMonitor? monitor = monitors[index];
                            if (monitor == null)
                                await ProcessPerMinuteAsync(ticksThisMinute[index].Replay, ticksThisMinute[index].Candle, openTime, closeTime);
                            else
                            {
                                long tradeStart = Stopwatch.GetTimestamp();
                                await monitor.TradeCandleAsync();
                                elapsedPipeline += Stopwatch.GetTimestamp() - tradeStart;
                            }
                        }
                        elapsedSerialTrade += Stopwatch.GetTimestamp() - serialStart;
                    }

                    // ── Phase B: persist + zones (serial, deterministic order) ────────────────
                    await PersistAndCalculateZonesAsync();

                    // The capital of this replayed day, once per day. Deliberately here in the
                    // serial part: it walks the position list, and in phase A every symbol thread is
                    // busy changing its own position. Costs a comparison of two dates per minute.
                    AssetSnapshotTools.CaptureIfDue(exchange);

                    // The barometer over the minute that has just closed, plus the rows the positions
                    // of this minute queued. Also in the serial part on purpose: it reads the candle
                    // lists of every symbol of the run, which phase A was busy filling.
                    if (barometer != null)
                    {
                        long barometerStart = Stopwatch.GetTimestamp();
                        barometer.Execute(closeTime - 1u);
                        elapsedBarometer += Stopwatch.GetTimestamp() - barometerStart;
                    }

                    // The market state of the whole hour, for the capital tab. After the trade half on
                    // purpose: the trader asked for this hour first, so this cannot change its answer.
                    marketStateRecorder?.RecordIfDue(closeTime);

                    // The coins that dropped below the lower limit. After everything that reads the candles
                    // of this minute, and before an interim state is stored.
                    if (closeTime % HourMinutes == 0)
                        await LeaveCoinsAsync(replays, closeTime);

                    // The interim numbers for the Results grid. Here, after phase B: this minute is on
                    // disk, and nothing else writes the run row while the loop is going.
                    SaveRunningStatsIfDue();

                    // An interim state every CheckpointMonths of the replayed period, so a crash does not
                    // cost the whole run. Here, after phase B and the capital of the day.
                    if (nextCheckpoint is DateTime checkpointAt && closeTime.ToDateTime() >= checkpointAt)
                    {
                        if (closeTime < replayTo)
                            SaveCheckpoint(exchange, symbols, config.ToDate);
                        nextCheckpoint = NextCheckpoint(closeTime.ToDateTime());
                    }
                    lastTradedClose = closeTime;

                    processedBars += ticksThisMinute.Count;
                    // In long: 100 x processedBars passes int.MaxValue from 21,5 million bars on, which
                    // a run of 121 coins over 273 days (47,6 million) reaches at 45% - the percentage
                    // went negative and the progress bar stayed empty for the rest of the run.
                    //int percent = totalBars > 0 ? (int)Math.Min(100L, 100L * processedBars / totalBars) : 0;
                    int percent = totalMinutes > 0 ? (int)Math.Min(100L, 100L * (closeTime.Minutes - replayFrom.Minutes) / totalMinutes) : 0;
                    if (percent != lastReportedPercent)
                    {
                        lastReportedPercent = percent;
                        Progress?.Report(new ReplayProgress(percent));
                    }

                    int decile = Math.Min(percent / 10, 9);
                    if (decile != lastDecile)
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (lastDecile >= 0)
                            decileWallTicks[lastDecile] += now - decileStart;
                        lastDecile = decile;
                        decileStart = now;
                    }

                    elapsedOuterLoop += Stopwatch.GetTimestamp() - iterStart;
                }

                // ───── Between chunks: prune old candles to keep memory bounded ──────
                // Not after a Stop: this exists to let the NEXT chunk start with bounded memory, and
                // after a Stop there is no next chunk. It was the one piece of work between pressing
                // Stop and the run being written away that had no cancellation check - 618.775
                // candles plus their indicator data and pivots on the run it was measured on.
                if (useChunks && windowTo < replayTo && !ct.IsCancellationRequested)
                {
                    // The boundary, per interval. Count back from chunk.End, NOT from windowTo
                    // (= chunk.LastBaseOpen). LastBaseOpen is the OPEN time of the last base candle,
                    // so it sits one base interval before the chunk boundary and therefore moves with
                    // the base interval: 1 minute earlier on a 1m run, 15 on a 15m run. chunk.End is
                    // the boundary itself and is identical for every base interval.
                    //
                    // Aligning the cutoff on the interval below only hides that for intervals COARSER
                    // than the difference. For 1m/2m/3m/5m/10m it does not, so those kept a different
                    // number of candles per base interval — and that is exactly the set whose trend
                    // drifted apart, with the differences piling up in the hours around a chunk
                    // boundary.
                    CandleTime CutoffFor(CryptoInterval interval)
                    {
                        int keepDepth = IndicatorWarmup.WarmupDepth(interval);
                        uint cutoffMinutes = chunk.End.Minutes - (uint)keepDepth * interval.Duration;
                        return new CandleTime(cutoffMinutes - cutoffMinutes % interval.Duration);
                    }

                    // The scanner's own routine, with our deeper boundary handed in. This used to be
                    // a loop here that removed candles and nothing else, which meant a replay never
                    // pruned the indicator data and never trimmed the ZigZag pivots - the two other
                    // things CleanCandleDataAsync does against the same boundary. Measured on run 220:
                    // 8.8 million indicator-data entries and 14 GB in one process, while a live
                    // scanner that does run this sits at 600-900 MB. The pivot lists mattered just as
                    // much for speed: ZoneDlz walks the whole list on every recalculation, and in a
                    // seven-month replay that list only ever grew.
                    // First every ZigZag the candles of this chunk, while they are all still here
                    // (13-12-2026): the prune below would otherwise take the candles of a quiet coin
                    // away before its trend was ever asked for.
                    await FeedAllZigZagsAsync(ActiveSymbols(symbols), $"chunk {chunkIndex}");

                    int pruned = 0;
                    foreach (var symbol in symbols)
                        pruned += await CandleTools.CleanCandleDataAsync(symbol, null, CutoffFor);
                    GlobalData.AddTextToLogTab($"Chunk {chunkIndex}: pruned {pruned} old candles from memory");

                    // The $BMP/$BMX candles a measuring barometer wrote in this chunk: to disk, and out
                    // of memory (31-10-2026, see BarometerReplay.SaveMeasured).
                    barometer?.SaveMeasured(chunk.End);
                }

                // Per-chunk delta report — the "where does it slow down" measurement.
                LogChunkTimings(chunkIndex, exchange, symbols);

                // Advance to next chunk
                windowFrom = useChunks ? chunk.NextFrom : replayTo;
            }

            // A Stop saves the run as it is, as an interim state, so the next start of the queue goes on
            // from here instead of from the last interim state (12-12-2026). The loop only breaks
            // between two minutes, so the state is whole. Before the capital of the end below: that one
            // would overwrite the capital of this day, which a run that goes on takes at the start of the day.
            // Whether that interim state was written. FinishRun then keeps it and ignores the state of the
            // end, so building that one as well only doubled the wait after a Stop (14-12-2026: 10 s each).
            bool stopStateSaved = false;
            if (ct.IsCancellationRequested && lastTradedClose is CandleTime stoppedAt && stoppedAt < replayTo
                && GlobalData.CurrentEmulatorRunId != null)
            {
                // A Stop during the loading of a chunk leaves the clock on the end of that chunk
                if (emulatorClock != null)
                    emulatorClock.UtcNow = stoppedAt.ToDateTime();
                //SaveCheckpoint(exchange, symbols, config.ToDate);
                stopStateSaved = SaveCheckpoint(exchange, symbols, config.ToDate);
            }

            // The last point of the capital line: the balances as the run leaves them. The clock is
            // still on the last replayed minute here - FinishRun puts it back on real time - so this
            // overwrites the snapshot of that day with the end result of the run.
            AssetSnapshotTools.Capture(exchange, GlobalData.Clock.UtcNow);

            // The state the run ends with, so it can be extended later (RunStateSnapshot). Only read
            // here, after the last minute was traded; a failure is logged and never stops the run.
            try
            {
                //if (GlobalData.CurrentEmulatorRunId is int runStateRunId)
                //    StepTiming.Measure("run state at the end", () => RunStateSnapshot.Save(runStateRunId,
                //        RunStateSnapshot.Build(exchange, symbols, GlobalData.Clock.UtcNow, ct.IsCancellationRequested)));
                // Since 12-12-2026 with what the run store holds, and written by FinishRun together with
                // the run row, in one transaction
                // The ZigZags up to the last minute first, as every stored state (see FeedAllZigZags)
                // Not after a Stop whose interim state was saved: that state is the one the run keeps.
                if (GlobalData.CurrentEmulatorRunId != null && !stopStateSaved)
                    await FeedAllZigZagsAsync(ActiveSymbols(symbols), "end");
                if (GlobalData.CurrentEmulatorRunId != null && !stopStateSaved)
                    EmulatorDb.PendingRunState = StepTiming.Measure("run state at the end", () => RunStateSnapshot.Build(exchange, symbols,
                        GlobalData.Clock.UtcNow, ct.IsCancellationRequested, RunStore.CaptureState(), target: null, participation.ActiveNames(), participation.ParkedNames()));
            }
            catch (Exception ex)
            {
                GlobalData.AddErrorToLogTab($"Run state at the end not saved: {ex.Message}");
            }

            Progress?.Report(new ReplayProgress(100));

            if (lastDecile >= 0)
                decileWallTicks[lastDecile] += Stopwatch.GetTimestamp() - decileStart;
        }
        finally
        {
            // First, so nothing below can keep the log on the simulated time after the run
            ScannerLog.ReplayActive = false;
            GlobalData.AnalyzeSignalCreated = null;
            barometer?.LogMeasuredAgain();
            finishedBarometer = barometer;
            barometer = null;
            if (funding != null)
                GlobalData.AddTextToLogTab(funding.SummaryText);
            funding = null;
            // The market state per hour on the run row, also after a Stop (as far as it got). Before
            // FinishRun, which reads the row fresh and so keeps this column.
            try
            {
                //if (GlobalData.CurrentEmulatorRunId is int marketStateRunId)
                //    StepTiming.Measure("market state per hour", () => marketStateRecorder?.Save(marketStateRunId));
                // Written by FinishRun together with the run row since 12-12-2026
                if (GlobalData.CurrentEmulatorRunId != null)
                    EmulatorDb.PendingMarketState = StepTiming.Measure("market state per hour", () => marketStateRecorder?.ToJson());
            }
            catch (Exception ex)
            {
                GlobalData.AddErrorToLogTab($"Market state per hour not saved: {ex.Message}");
            }
            marketStateRecorder = null;
            // What the trader queued after the last phase B (a stop, funding on a quiet last minute)
            // still has to reach the database before the digest of the run is read from it.
            // Since 11-12-2026 the rows stay in memory (RunStore): the flush gives them their Ids, and
            // Close reduces the positions still open; FinishRun reads the result from there.
            if (GlobalData.ThreadSaveObjects != null)
            {
                StepTiming.Measure("last flush", GlobalData.ThreadSaveObjects.Flush);
                GlobalData.ThreadSaveObjects.DeferTradeWrites = false;
            }
            StepTiming.Measure("close of the run store", RunStore.Close);
            LogPhaseTimings();
            PipelineProfiler.Enabled = false;
        }
    }


    /// <summary>
    /// Put the stored state back after the warmup (see <see cref="Resume"/>): the positions and the rest
    /// of the trading state, then the run store with the tally of the closed positions, the capital line
    /// and the digest rows from the run row.
    /// </summary>
    private void RestoreState(CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols)
    {
        RunStateRestore resume = Resume!;
        int runId = GlobalData.CurrentEmulatorRunId ?? throw new InvalidOperationException("No run to go on with");
        List<CryptoPosition> positions = resume.RestoreTrading(exchange, symbols);
        List<string> digestRows = RunStateRestore.DigestRowsOfClosedPositions(ReadRunColumn(runId, "PositionDigestJson"), positions);
        // Before the run store, so the Ids of the zones count in its counters as well
        string memory = resume.RestoreMemory(symbols, runId);
        RunStore.Resume(resume.Store, digestRows, positions, resume.HighestIds);
        //GlobalData.AddTextToLogTab($"State of {resume.Time:yyyy-MM-dd HH:mm} put back: {positions.Count} position(s), " +
        //    $"{resume.Store.Tally.Count} closed position(s) counted before, {resume.Store.Snapshots.Count} capital line row(s). " +
        //    "Indicators, trend, zones, barometer and market state start from the warmup; what a strategy keeps of its own starts empty");
        //GlobalData.AddTextToLogTab($"State of {resume.Time:yyyy-MM-dd HH:mm} put back: {positions.Count} position(s), " +
        //    $"{resume.Store.Tally.Count} closed position(s) counted before, {resume.Store.Snapshots.Count} capital line row(s); {memory}. " +
        //    "Indicators, trend and their pivots, barometer and market state start from the warmup");
        GlobalData.AddTextToLogTab($"State of {resume.Time:yyyy-MM-dd HH:mm} put back: {positions.Count} position(s), " +
            $"{resume.Store.Tally.Count} closed position(s) counted before, {resume.Store.Snapshots.Count} capital line row(s); {memory}. " +
            "Indicators, barometer and market state start from the warmup");
    }


    private static string? ReadRunColumn(int runId, string column)
    {
        using CryptoDatabase database = new();
        database.Open();
        return database.Connection.QueryFirstOrDefault<string?>($"select {column} from EmulatorRun where Id = @runId", new { runId });
    }


    /// <summary>
    /// The prune boundary of <paramref name="interval"/> for a chunk that ends on <paramref name="end"/>:
    /// the same arithmetic as CutoffFor in the chunk loop, for the prune at the start of a run that goes on.
    /// </summary>
    private static CandleTime ChunkCutoff(CandleTime end, CryptoInterval interval)
    {
        int keepDepth = IndicatorWarmup.WarmupDepth(interval);
        uint cutoffMinutes = end.Minutes - (uint)keepDepth * interval.Duration;
        return new CandleTime(cutoffMinutes - cutoffMinutes % interval.Duration);
    }


    /// <summary>
    /// Bring every ZigZag of every coin up to the newest candle it holds (13-12-2026).
    /// <para>
    /// The live scanner feeds the ZigZag of every coin every thirty seconds, because the barometer measures
    /// the market trend over all of them. The emulator reads that market trend back from the stored
    /// barometer series instead (BarometerReplay), so a coin was only fed when it gave a signal. At a chunk
    /// boundary the memory is pruned to the warmup depth, and the candles of a coin that stayed quiet longer
    /// than that were gone before its ZigZag had seen them: its ZigZag jumped over them, which live never
    /// does, and a run that goes on from a stored state could not rebuild it (run 2838, 237 of 3.565
    /// indicators refused). Fed here at the start, before every prune and before every stored state, the
    /// ZigZag sees every candle. Feeding in more pieces gives the same indicator as feeding in one go
    /// (ZigZagIndicatorStateTests), so the extra moments change nothing else.
    /// </para>
    /// </summary>
    private static async Task FeedAllZigZagsAsync(List<CryptoSymbol> symbols, string moment)
    {
        long start = Stopwatch.GetTimestamp();
        int fed = 0;
        // Every coin on its own: a ZigZag only reads the candles of its own coin
        await Parallel.ForEachAsync(symbols, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            async (symbol, _) => Interlocked.Add(ref fed, await Core.Trend.SymbolTrend.FeedAllZigZagsAsync(symbol)));
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        GlobalData.AddTextToLogTab($"ZigZags fed ({moment}): {fed} indicators in {seconds:F1}s");
    }


    /// <summary>The first of a month after <paramref name="after"/> on which an interim state is due; null when switched off.</summary>
    private DateTime? NextCheckpoint(DateTime after) => NextCheckpoint(after, CheckpointMonths);


    /// <summary>The first of a month after <paramref name="after"/>, every <paramref name="months"/> counted from January.</summary>
    internal static DateTime? NextCheckpoint(DateTime after, int months)
    {
        if (months <= 0)
            return null;
        DateTime month = new(after.Year, after.Month, 1, 0, 0, 0, after.Kind);
        do
            month = month.AddMonths(1);
        while ((month.Month - 1) % months != 0);
        return month;
    }


    /// <summary>
    /// The interim state of right now, with the run row, in one transaction (EmulatorDb.SaveCheckpoint).
    /// Returns whether it was written.
    /// </summary>
    private bool SaveCheckpoint(CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols, DateTime target)
    {
        try
        {
            // The ZigZags up to this minute first, so the stored state holds every candle they have to
            // have seen and a run that goes on from here needs none of the candles that leave memory
            FeedAllZigZagsAsync(ActiveSymbols(symbols), "interim state").GetAwaiter().GetResult();

            return StepTiming.Measure("interim state", () =>
            {
                DateTime at = GlobalData.Clock.UtcNow;
                string state = RunStateSnapshot.Build(exchange, symbols, at, stopped: false, RunStore.CaptureState(), target, participation.ActiveNames(), participation.ParkedNames())
                    ?? throw new InvalidOperationException("the state is empty");
                return EmulatorDb.SaveCheckpoint(at, state, marketStateRecorder?.ToJson());
            });
        }
        catch (Exception ex)
        {
            // An interim state is insurance; the run goes on without it
            GlobalData.AddErrorToLogTab($"Interim state not saved: {ex.Message}");
            return false;
        }
    }


    /// <summary>
    /// Write the barometer candles ($BMP/$BMX) a run leaves in memory to the candle store: the last chunk
    /// it measured (BarometerReplay.SaveMeasured writes the others between two chunks) and a chunk that
    /// could not be written between two chunks. Also after a Stop: every stored minute counts for the next
    /// run (29-12-2026, see BarometerSeriesMarker).
    /// <para>
    /// Replaces the save of every candle in memory after each run (14-12-2026). That took 16 to 27
    /// seconds on 238 symbols and wrote nothing new: during a run no candle is fetched from the exchange
    /// (ZoneCandleEngine.FetchFrom returns before it, and zones only read the candle store), and the
    /// candles of the coins were read from that same store. Fetching is "Fetch candles", which saves itself.
    /// </para>
    /// </summary>
    public void SaveBarometerCandles()
    {
        BarometerReplay? measured = finishedBarometer;
        finishedBarometer = null;
        if (measured == null)
            return;

        long start = Stopwatch.GetTimestamp();
        measured.SaveMeasured(null);
        GlobalData.AddTextToLogTab($"Barometer candles saved in {Stopwatch.GetElapsedTime(start).TotalSeconds:F1}s");
    }


    /// <summary>
    /// Point-in-time copy of every accumulator the per-chunk report compares. Only the counters that
    /// can plausibly grow with the replay position are captured — the end-of-run report keeps covering
    /// the full breakdown.
    /// </summary>
    private readonly record struct ProfileSnapshot(
        long Process1m, long Pipeline, long ZoneDrain, long Flush,
        long Prepare, long Execute, long Trade, long PositionCheck,
        long SeStrategy, long SeEvaluations, long SeSignals,
        long Trend, long TrendCalls, long FvgInline, long SmcInline,
        long DbFlush, long DbFlushItems, long CandleArrivals,
        long DlzInline, long DlzInlineCalls, long DlzFeed, long DlzJudge, long DlzMerge,
        long DlzBroken, long DlzFullRuns, long DlzIncrementalRuns,
        long TrendLockWait, long TrendCalcBoth, long TrendCalcBothCalls, long TrendIngest, long TrendIngestCandles,
        long TrendDow, long TrendBos)
    {
        public static ProfileSnapshot Capture(ReplayRunner runner) => new(
            runner.elapsedProcess1m, runner.elapsedPipeline, runner.elapsedZoneDrain, runner.elapsedFlush,
            PipelineProfiler.PrepareTicks, PipelineProfiler.ExecuteTicks, PipelineProfiler.TradeTicks,
            PipelineProfiler.PositionCheckTicks,
            PipelineProfiler.SeStrategyTicks, PipelineProfiler.SeEvaluations, PipelineProfiler.SeSignals,
            PipelineProfiler.TrendTicks, PipelineProfiler.TrendCalls,
            PipelineProfiler.FvgInlineTicks, PipelineProfiler.SmcInlineTicks,
            PipelineProfiler.DbFlushOpenTicks + PipelineProfiler.DbFlushWriteTicks + PipelineProfiler.DbFlushCommitTicks,
            PipelineProfiler.DbFlushItems, PipelineProfiler.CandleArrivals,
            PipelineProfiler.DlzInlineTicks, PipelineProfiler.DlzInlineCalls,
            PipelineProfiler.DlzFeedTicks, PipelineProfiler.DlzJudgeTicks,
            PipelineProfiler.DlzMergeTicks, PipelineProfiler.DlzBrokenTicks,
            PipelineProfiler.DlzFullRuns, PipelineProfiler.DlzIncrementalRuns,
            PipelineProfiler.TrendLockWaitTicks, PipelineProfiler.TrendCalcBothTicks, PipelineProfiler.TrendCalcBothCalls,
            PipelineProfiler.TrendIngestTicks, PipelineProfiler.TrendIngestCandles,
            PipelineProfiler.TrendDowTicks, PipelineProfiler.TrendBosTicks);
    }


    /// <summary>
    /// Logs what this chunk cost compared to the previous one. The end-of-run "Timing"/"Decile" lines
    /// say how the total was divided and that the run slows down; this says WHICH phase is responsible,
    /// while the run is still going. Two blocks per chunk:
    /// <list type="bullet">
    ///   <item>the wall time of the chunk plus the increase of every timing bucket since the previous
    ///         chunk (a phase with quadratic behaviour keeps rising chunk after chunk, a constant-cost
    ///         phase stays flat);</item>
    ///   <item>the size of the state that could be causing it — in-memory candles, cached indicator
    ///         data, zones, open positions — so a rising bucket can be tied to the structure that grows
    ///         along with it.</item>
    /// </list>
    /// </summary>
    private void LogChunkTimings(int chunkIndex, CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols)
    {
        static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;

        ProfileSnapshot now = ProfileSnapshot.Capture(this);
        ProfileSnapshot prev = lastChunkSnapshot;
        long wallNow = runWall.ElapsedTicks;
        double chunkWall = Seconds(wallNow - lastChunkWallTicks);
        lastChunkSnapshot = now;
        lastChunkWallTicks = wallNow;

        GlobalData.AddTextToLogTab(
            $"Chunk {chunkIndex} timing — wall {chunkWall:F1}s | " +
            $"candles {Seconds(now.Process1m - prev.Process1m):F1}s, " +
            $"pipeline {Seconds(now.Pipeline - prev.Pipeline):F1}s, " +
            $"zones {Seconds(now.ZoneDrain - prev.ZoneDrain):F1}s, " +
            $"flush {Seconds(now.Flush - prev.Flush):F1}s " +
            $"|| indicators {Seconds(now.Prepare - prev.Prepare):F1}s, " +
            $"algorithms {Seconds(now.Execute - prev.Execute):F1}s " +
            $"(strategy {Seconds(now.SeStrategy - prev.SeStrategy):F1}s over {now.SeEvaluations - prev.SeEvaluations} eval, " +
            $"{now.SeSignals - prev.SeSignals} signal), " +
            $"trade {Seconds(now.Trade - prev.Trade):F1}s, " +
            $"positionCheck {Seconds(now.PositionCheck - prev.PositionCheck):F1}s " +
            $"|| trend {Seconds(now.Trend - prev.Trend):F1}s over {now.TrendCalls - prev.TrendCalls} call(s), " +
            $"fvgInline {Seconds(now.FvgInline - prev.FvgInline):F1}s, " +
            $"smcInline {Seconds(now.SmcInline - prev.SmcInline):F1}s, " +
            $"db {Seconds(now.DbFlush - prev.DbFlush):F1}s over {now.DbFlushItems - prev.DbFlushItems} item(s) " +
            $"|| candles processed {now.CandleArrivals - prev.CandleArrivals}");

        // DLZ on its own line, because in the emulator it runs inline in SignalPrepare and therefore
        // disappears into the "indicators" bucket above - which was routinely 99% of the pipeline,
        // leaving DLZ and the indicator hub indistinguishable. The "zones" bucket is no help: it
        // measures the queue drain the emulator never uses and prints 0.0 every chunk.
        //
        // Only printed when there is something to report, so a run without zone intervals does not
        // get a line of zeroes on every chunk.
        long dlzCalls = now.DlzInlineCalls - prev.DlzInlineCalls;
        if (dlzCalls > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Chunk {chunkIndex} dlz — inline {Seconds(now.DlzInline - prev.DlzInline):F1}s " +
                $"over {dlzCalls} recalc " +
                $"({now.DlzFullRuns - prev.DlzFullRuns} full / " +
                $"{now.DlzIncrementalRuns - prev.DlzIncrementalRuns} incr) | " +
                $"feed {Seconds(now.DlzFeed - prev.DlzFeed):F1}s, " +
                $"judge {Seconds(now.DlzJudge - prev.DlzJudge):F1}s, " +
                $"merge {Seconds(now.DlzMerge - prev.DlzMerge):F1}s, " +
                $"broken {Seconds(now.DlzBroken - prev.DlzBroken):F1}s");
        }

        // The trend calculation on its own line, for the same reason: in a choch run it is nearly all
        // of the strategy time, and the "trend" bucket above does not say which part. These counters
        // were collected all along but never printed. The rest of "trend" (not in calcBoth or the lock
        // wait) is the stale check and the loop over the intervals in SymbolTrend.
        long calcBothCalls = now.TrendCalcBothCalls - prev.TrendCalcBothCalls;
        if (calcBothCalls > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Chunk {chunkIndex} trend — lock wait {Seconds(now.TrendLockWait - prev.TrendLockWait):F1}s | " +
                $"calcBoth {Seconds(now.TrendCalcBoth - prev.TrendCalcBoth):F1}s over {calcBothCalls} interval(s) " +
                $"(ingest {Seconds(now.TrendIngest - prev.TrendIngest):F1}s over {now.TrendIngestCandles - prev.TrendIngestCandles} candle(s), " +
                $"dow {Seconds(now.TrendDow - prev.TrendDow):F1}s, " +
                $"bos {Seconds(now.TrendBos - prev.TrendBos):F1}s)");
        }

        // State that survives the chunk boundary. A bucket above that keeps rising while one of these
        // keeps rising too is the pair to look at: the phase re-walks a structure that never stops
        // growing. Counted per chunk over all replayed symbols, so the cost is negligible.
        long candleCount = 0;
        long dataCount = 0;
        long zonesOpen = 0;
        long zonesClosed = 0;
        long signalCount = 0;
        foreach (var symbol in symbols)
        {
            foreach (var symbolInterval in symbol.Data.SymbolIntervalList)
            {
                candleCount += symbolInterval.CandleList.Count;
                dataCount += symbolInterval.Data.Count;
                signalCount += symbolInterval.SignalList.Count;
                // SMC keeps a single flat list, DLZ/FVG split theirs into open and closed lists.
                zonesOpen += symbolInterval.Dlz.Zones.LongOpen.Count + symbolInterval.Dlz.Zones.ShortOpen.Count
                    + symbolInterval.Fvg.Zones.LongOpen.Count + symbolInterval.Fvg.Zones.ShortOpen.Count
                    + symbolInterval.Smc.Zones.Count;
                zonesClosed += symbolInterval.Dlz.Zones.LongClosed.Count + symbolInterval.Dlz.Zones.ShortClosed.Count
                    + symbolInterval.Fvg.Zones.LongClosed.Count + symbolInterval.Fvg.Zones.ShortClosed.Count;
            }
        }

        GlobalData.AddTextToLogTab(
            $"Chunk {chunkIndex} state — candles in memory {candleCount}, indicator data {dataCount}, " +
            $"signals {signalCount}, zones open {zonesOpen} / closed {zonesClosed}, " +
            $"positions {exchange.Data.PositionList.Count}, " +
            $"managed memory {GC.GetTotalMemory(false) / (1024 * 1024)} MB, " +
            $"GC gen0/1/2 {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
    }


    /// <summary>
    /// Writes the interim aggregates of the run when the pause since the previous save has passed
    /// (see RunningStatsMinimumInterval). A failure is logged and does not stop the run: the numbers
    /// are only for the Results grid, FinishRun writes the real ones.
    /// </summary>
    private void SaveRunningStatsIfDue()
    {
        long now = Stopwatch.GetTimestamp();
        long minimumTicks = (long)(RunningStatsMinimumInterval.TotalSeconds * Stopwatch.Frequency);
        if (nextRunningStats == 0)
        {
            nextRunningStats = now + minimumTicks;
            return;
        }
        if (now < nextRunningStats)
            return;

        try
        {
            EmulatorDb.SaveRunningStats();
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"Running stats could not be saved: {ex.Message}");
        }

        long done = Stopwatch.GetTimestamp();
        long cost = done - now;
        elapsedRunningStats += cost;
        runningStatsCount++;
        nextRunningStats = done + Math.Max(minimumTicks, RunningStatsCostFactor * cost);
    }


    /// <summary>
    /// Writes the per-phase profiling totals (candle synthesis / signal+trade pipeline / zone
    /// calculation / DB flush) collected during the run to the log, so a run reveals where its
    /// time actually went before any optimisation is attempted. Raw Stopwatch ticks are converted
    /// to seconds via <see cref="Stopwatch.Frequency"/>.
    /// </summary>
    private void LogPhaseTimings()
    {
        static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;

        double process1m = Seconds(elapsedProcess1m);
        double pipeline = Seconds(elapsedPipeline);
        double zoneDrain = Seconds(elapsedZoneDrain);
        double flush = Seconds(elapsedFlush);
        double barometerTime = Seconds(elapsedBarometer);
        double total = process1m + pipeline + zoneDrain + flush + barometerTime;
        if (total <= 0)
            return;

        // Wall-clock of the whole run and the up-front warmup, so the buckets reconcile with the real
        // duration. The outer-loop timer covers each non-empty iteration in full; its overhead-in-loop
        // slice (outerLoop − measured sub-phases) is what lives inside the loop but outside the fine
        // stopwatches (Parallel.ForEachAsync scheduling, NLog writes, etc.). The remainder after
        // subtracting outerLoop from wall−warmup is overhead outside the loop entirely.
        double wall = runWall.Elapsed.TotalSeconds;
        double warmup = Seconds(elapsedWarmup);
        double outerLoop = Seconds(elapsedOuterLoop);
        double overheadInLoop = outerLoop - total;
        double overheadOutsideLoop = wall - warmup - outerLoop;
        double unaccounted = wall - total - warmup;
        GlobalData.AddTextToLogTab(
            $"Wall-clock — run {wall:F1}s | warmup {warmup:F1}s, measured phases {total:F1}s, " +
            $"unaccounted {unaccounted:F1}s ({(wall > 0 ? unaccounted / wall : 0):P0})");
        GlobalData.AddTextToLogTab(
            $"Unaccounted split — outer loop {outerLoop:F1}s total | " +
            $"overhead-in-loop {overheadInLoop:F1}s (Parallel/NLog/etc), " +
            $"overhead-outside-loop {overheadOutsideLoop:F1}s (startup/shutdown/bookkeeping)");

        GlobalData.AddTextToLogTab(
            $"Timing — measured {total:F1}s | " +
            $"candles {process1m:F1}s ({process1m / total:P0}), " +
            $"pipeline {pipeline:F1}s ({pipeline / total:P0}), " +
            $"zones {zoneDrain:F1}s ({zoneDrain / total:P0}), " +
            $"flush {flush:F1}s ({flush / total:P0}), " +
            $"barometer {barometerTime:F1}s ({barometerTime / total:P0})");
        GlobalData.AddTextToLogTab(
            $"Coins — {participation.JoinedCount} time(s) a coin joined ({participation.ReturnedCount} still parked) and {participation.LeftCount} time(s) one left, " +
            $"{participation.ParkedCount} parked at the end (at most {CoinParticipation.MaxParkedCoins}), " +
            $"{Seconds(elapsedJoin):F1}s wall-clock (inside the run, outside the minute loop)");
        GlobalData.AddTextToLogTab(
            $"Serial trade (phase A2, part of pipeline) — {Seconds(elapsedSerialTrade):F1}s wall-clock");
        GlobalData.AddTextToLogTab(
            $"Running stats (Results grid) — {runningStatsCount} save(s), {Seconds(elapsedRunningStats):F1}s wall-clock " +
            $"({(wall > 0 ? Seconds(elapsedRunningStats) / wall : 0):P1} of the run)");

        // The same run as a tree in wall-clock seconds only, so every branch adds up to its parent.
        // Phase A is the parallel part; the per-thread buckets below (pipeline, indicators, trade)
        // are thread time and belong under it, divided over the threads that ran at the same time.
        double phaseA = Seconds(elapsedPhaseA);
        double serialTrade = Seconds(elapsedSerialTrade);
        double runningStats = Seconds(elapsedRunningStats);
        double chunkLoad = Seconds(elapsedChunkLoad);
        double fundingTime = Seconds(elapsedFunding);
        double loopRest = outerLoop - phaseA - serialTrade - flush - zoneDrain - barometerTime - runningStats;
        double outsideRest = overheadOutsideLoop - chunkLoad - fundingTime;
        GlobalData.AddTextToLogTab(
            $"Wall-clock tree — run {wall:F1}s = warmup {warmup:F1}s + minute loop {outerLoop:F1}s + outside the loop {overheadOutsideLoop:F1}s");
        GlobalData.AddTextToLogTab(
            $"Wall-clock tree — minute loop {outerLoop:F1}s = phase A (parallel) {phaseA:F1}s + phase A2 (serial trade) {serialTrade:F1}s + " +
            $"flush {flush:F1}s + zones {zoneDrain:F1}s + barometer {barometerTime:F1}s + running stats {runningStats:F1}s + rest {loopRest:F1}s");
        GlobalData.AddTextToLogTab(
            $"Wall-clock tree — outside the loop {overheadOutsideLoop:F1}s = chunk load {chunkLoad:F1}s + funding {fundingTime:F1}s + rest {outsideRest:F1}s");
        double phaseAThreads = process1m + pipeline - serialTrade;
        if (phaseA > 0)
            GlobalData.AddTextToLogTab(
                $"Wall-clock tree — phase A: {phaseAThreads:F1}s thread time in {phaseA:F1}s wall-clock, " +
                $"{phaseAThreads / phaseA:F1} threads busy on average");

        // Sub-breakdown of the "pipeline" phase from the PipelineProfiler (NewCandleArrivedAsync).
        // Percentages are of the pipeline total so they line up with the line above. Only emitted
        // when the profiler actually accumulated something this run.
        double prepare = Seconds(PipelineProfiler.PrepareTicks);
        double execute = Seconds(PipelineProfiler.ExecuteTicks);
        double trade = Seconds(PipelineProfiler.TradeTicks);
        double posCheck = Seconds(PipelineProfiler.PositionCheckTicks);
        double pipelineMeasured = prepare + execute + trade + posCheck;
        if (pipelineMeasured > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Pipeline — measured {pipelineMeasured:F1}s over {PipelineProfiler.CandleArrivals} candle(s) | " +
                $"indicators(SignalPrepare) {prepare:F1}s ({prepare / pipelineMeasured:P0}), " +
                $"algorithms(SignalExecute) {execute:F1}s ({execute / pipelineMeasured:P0}), " +
                $"trade+rules+position {trade:F1}s ({trade / pipelineMeasured:P0}), " +
                $"positionCheck {posCheck:F1}s ({posCheck / pipelineMeasured:P0})");
        }

        // Sub-breakdown of the indicator (SignalPrepare) bucket. Two parts now that the batch path
        // is gone: building the history window for a warm-up, and the per-candle incremental work.
        // The incremental part is split further in the "Hub incremental" line below.
        double collect = Seconds(PipelineProfiler.PrepCollectTicks);
        double incremental = Seconds(PipelineProfiler.HubAddTicks + PipelineProfiler.HubBuildTicks
            + PipelineProfiler.HubDataInsertTicks + PipelineProfiler.HubApplyLuxTicks);
        double prepMeasured = collect + incremental;
        if (prepMeasured > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Indicators — measured {prepMeasured:F1}s | " +
                $"collectCandles(warmup) {collect:F1}s ({collect / prepMeasured:P0}), " +
                $"hubIncremental {incremental:F1}s ({incremental / prepMeasured:P0})");
        }

        // The warm-up branch as a whole, which the line above only covered the first step of. The
        // ratio between warmups and incremental calls is the number to read first: a hub that is
        // rebuilt on every candle pays a full history rebuild per candle, and the reason column says
        // whether that is a startup effect or something structural.
        double warmupTotal = Seconds(PipelineProfiler.PrepWarmupTicks);
        double hubFeed = Seconds(PipelineProfiler.PrepHubFeedTicks);
        long prepCalls = PipelineProfiler.PrepCalls;
        long warmupCalls = PipelineProfiler.PrepWarmupCalls;
        if (prepCalls > 0)
        {
            double perWarmup = warmupCalls > 0 ? 1000.0 * warmupTotal / warmupCalls : 0;
            double candlesPerWarmup = warmupCalls > 0 ? (double)PipelineProfiler.PrepHubFeedCandles / warmupCalls : 0;
            GlobalData.AddTextToLogTab(
                $"PrepareIndicators — {prepCalls} call(s) | " +
                $"alreadyPresent {PipelineProfiler.PrepAlreadyPresent}, " +
                $"warmup {warmupCalls}, incremental {PipelineProfiler.HubIncrementalCalls}, " +
                $"notEnoughHistory {PipelineProfiler.PrepNotEnoughHistory}");
            GlobalData.AddTextToLogTab(
                $"Warmup — {warmupTotal:F1}s over {warmupCalls} call(s) ({perWarmup:F1} ms each, " +
                $"{candlesPerWarmup:F0} candles each) | " +
                $"collect {collect:F1}s, hubFeed {hubFeed:F1}s");
            GlobalData.AddTextToLogTab(
                $"Warmup reason — hubNull {PipelineProfiler.PrepWarmupHubNull}, " +
                $"gap {PipelineProfiler.PrepWarmupGap} (of which after a skipped symbol {PipelineProfiler.PrepWarmupAfterSkip}), " +
                $"explicitWindow {PipelineProfiler.PrepWarmupExplicit}, " +
                $"configChanged {PipelineProfiler.PrepWarmupConfig}");
        }

        // Sub-breakdown of the algorithms (SignalExecute) bucket: normal-strategy evaluation vs.
        // zone-touch (FVG/DLZ/SMC) vs. the rest (barometer + loop overhead, derived from the total).
        // The total is SignalExecute.ExecuteAsync alone since 26-09-2026 (open point 87); a run from
        // before that date carries the strategy exit and the paper-trade order check in "other".
        // The eval/signal counters reveal whether the cost scales with evaluations or with signals.
        double seStrategy = Seconds(PipelineProfiler.SeStrategyTicks);
        double seZoneTouch = Seconds(PipelineProfiler.SeZoneTouchTicks);
        double seOther = execute - seStrategy - seZoneTouch;
        if (seOther < 0)
            seOther = 0;
        if (execute > 0)
        {
            GlobalData.AddTextToLogTab(
                $"SignalExecute — {execute:F1}s over {PipelineProfiler.SeEvaluations} eval(s), {PipelineProfiler.SeSignals} signal(s) | " +
                $"strategy {seStrategy:F1}s ({seStrategy / execute:P0}), " +
                $"zoneTouch {seZoneTouch:F1}s ({seZoneTouch / execute:P0}), " +
                $"other(barometer+loop) {seOther:F1}s ({seOther / execute:P0})");
        }

        // Carve-outs — these OVERLAP the buckets above (not additive to the total). They isolate
        // pieces that are otherwise hidden: trend (inside the strategy bucket) and the inline FVG/SMC
        // scans (inside the indicators bucket).
        double trend = Seconds(PipelineProfiler.TrendTicks);
        double fvgInline = Seconds(PipelineProfiler.FvgInlineTicks);
        double smcInline = Seconds(PipelineProfiler.SmcInlineTicks);
        if (trend + fvgInline + smcInline > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Carve-outs (overlap above) — " +
                $"trend {trend:F1}s over {PipelineProfiler.TrendCalls} call(s), " +
                $"fvgInline {fvgInline:F1}s, " +
                $"smcInline {smcInline:F1}s");
        }

        // Sub-breakdown of the trend carve-out: where inside CalculateSymbolTrendAsync the time goes —
        // the per-symbol lock wait, CalculateBothAsync (one call per stale interval), and inside that,
        // the candle-ingest loop (+ how many candles it actually processed, confirming the emulator
        // window clamp) versus the Dow/BOS interpretation passes.
        double trendLockWait = Seconds(PipelineProfiler.TrendLockWaitTicks);
        double trendCalcBoth = Seconds(PipelineProfiler.TrendCalcBothTicks);
        double trendIngest = Seconds(PipelineProfiler.TrendIngestTicks);
        double trendDow = Seconds(PipelineProfiler.TrendDowTicks);
        double trendBos = Seconds(PipelineProfiler.TrendBosTicks);
        if (trendCalcBoth > 0)
        {
            long ingestCandles = PipelineProfiler.TrendIngestCandles;
            double avgCandlesPerCall = PipelineProfiler.TrendCalcBothCalls > 0
                ? (double)ingestCandles / PipelineProfiler.TrendCalcBothCalls : 0;
            GlobalData.AddTextToLogTab(
                $"Trend internals — {trend:F1}s over {PipelineProfiler.TrendCalls} call(s) | " +
                $"lockWait {trendLockWait:F1}s ({trendLockWait / trend:P0}), " +
                $"calculateBoth {trendCalcBoth:F1}s ({trendCalcBoth / trend:P0}) over {PipelineProfiler.TrendCalcBothCalls} call(s) | " +
                $"ingest {trendIngest:F1}s ({trendIngest / trendCalcBoth:P0}) over {ingestCandles} candle(s) ({avgCandlesPerCall:F0}/call), " +
                $"dow {trendDow:F1}s ({trendDow / trendCalcBoth:P0}), " +
                $"bos {trendBos:F1}s ({trendBos / trendCalcBoth:P0})");
        }

        // Sub-breakdown of the DLZ judge phase (CalculateDlzAsync): whether the cost is the NUMBER of
        // pivots that get a verdict or what one verdict costs. Walked counts every pivot the sliding
        // window steps over, skipped the ones whose verdict is settled and already committed, judged
        // the ones that actually went through the zoom.
        double dlzZoom = Seconds(PipelineProfiler.DlzZoomTicks);
        double dlzGrade = Seconds(PipelineProfiler.DlzGradeTicks);
        double dlzJudgeTotal = Seconds(PipelineProfiler.DlzJudgeTicks);
        if (PipelineProfiler.DlzPivotsWalked > 0)
        {
            long judgedPivots = PipelineProfiler.DlzPivotsJudged;
            double perJudged = judgedPivots > 0 ? 1000.0 * dlzZoom / judgedPivots : 0;
            double stepsPerZoom = judgedPivots > 0 ? (double)PipelineProfiler.DlzZoomSteps / judgedPivots : 0;
            double walkedPerCall = PipelineProfiler.DlzInlineCalls > 0
                ? (double)PipelineProfiler.DlzPivotsWalked / PipelineProfiler.DlzInlineCalls : 0;
            GlobalData.AddTextToLogTab(
                $"Dlz judge — {dlzJudgeTotal:F1}s | pivots walked {PipelineProfiler.DlzPivotsWalked} " +
                $"({walkedPerCall:F0}/recalc), skipped {PipelineProfiler.DlzPivotsSkipped}, judged {judgedPivots} | " +
                $"zoom {dlzZoom:F1}s ({perJudged:F1} ms each, {stepsPerZoom:F1} interval(s) down), " +
                $"gradeIntro {dlzGrade:F1}s, " +
                $"other(walk+bookkeeping) {dlzJudgeTotal - dlzZoom - dlzGrade:F1}s");
        }

        // Where ApplyLux got its number. A "computed" is a full 260-candle recalculation of the Lux
        // over the 5m candles; the other two are lookups. On a base interval finer than 5m the vast
        // majority should be cache hits - if it is not, the cache key is wrong.
        long luxTotal = PipelineProfiler.LuxFromCache + PipelineProfiler.LuxFrom5mData + PipelineProfiler.LuxComputed;
        if (luxTotal > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Lux — {luxTotal} call(s) | from cache {PipelineProfiler.LuxFromCache} " +
                $"({(double)PipelineProfiler.LuxFromCache / luxTotal:P0}), from 5m data " +
                $"{PipelineProfiler.LuxFrom5mData}, recalculated {PipelineProfiler.LuxComputed}");
        }

        // Candles the zone walks expected and did not find. Until 24-08-2026 a missing candle fell
        // through the if and read as "nothing happened", so a run could produce a different zone set
        // without a single line saying why. Interrupted is the subset longer than
        // ZoneCandleGaps.ToleratedGap - those are the ones that can change which zones survive, and
        // a run with any of them has not measured the strategy but the holes in its candle history.
        if (PipelineProfiler.ZoneGapWalks > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Zone candle gaps — {PipelineProfiler.ZoneGapWalks} walk(s) found " +
                $"{PipelineProfiler.ZoneGapCandles} missing candle(s), longest run " +
                $"{PipelineProfiler.ZoneGapWorst} | interruptions (> {ZoneCandleGaps.ToleratedGap} " +
                $"in a row) {PipelineProfiler.ZoneGapInterrupted} | read back in " +
                $"{PipelineProfiler.ZoneGapRefetches} time(s) over " +
                $"{PipelineProfiler.ZoneGapRefetchCandles} candle(s)");
        }

        // Every read of candles out of candles.db. Rows per call is the number the bounded read was
        // built for: it used to be the complete series for the interval whatever window was asked.
        double candleRead = Seconds(PipelineProfiler.CandleReadTicks);
        if (PipelineProfiler.CandleReadCalls > 0)
        {
            double rowsPerCall = (double)PipelineProfiler.CandleReadRows / PipelineProfiler.CandleReadCalls;
            GlobalData.AddTextToLogTab(
                $"Candle reads (candles.db) — {candleRead:F1}s over {PipelineProfiler.CandleReadCalls} call(s), " +
                $"{PipelineProfiler.CandleReadRows} row(s) ({rowsPerCall:F0}/call)");
        }

        // Sub-breakdown of the positionCheck bucket: where inside CalculatePositionResultsViaOrders
        // the time goes — the DB load of orders/trades, the per-order processing loop, the
        // profit/break-even recalculation, or the final persist transaction.
        double posLoad = Seconds(PipelineProfiler.PosLoadOrdersTicks);
        double posLoop = Seconds(PipelineProfiler.PosOrderLoopTicks);
        double posCalc = Seconds(PipelineProfiler.PosCalcProfitTicks);
        double posPersist = Seconds(PipelineProfiler.PosPersistTicks);
        double posMeasured = posLoad + posLoop + posCalc + posPersist;
        if (posMeasured > 0)
        {
            GlobalData.AddTextToLogTab(
                $"PositionResults — measured {posMeasured:F1}s over {PipelineProfiler.PosCalls} call(s) | " +
                $"loadOrders {posLoad:F1}s ({posLoad / posMeasured:P0}), " +
                $"orderLoop {posLoop:F1}s ({posLoop / posMeasured:P0}), " +
                $"calcProfit {posCalc:F1}s ({posCalc / posMeasured:P0}), " +
                $"persist {posPersist:F1}s ({posPersist / posMeasured:P0})");
            // Inside the order loop (05-12-2026)
            double loopMsg = Seconds(PipelineProfiler.PosLoopMsgTicks);
            double loopFee = Seconds(PipelineProfiler.PosLoopFeeTicks);
            double loopPaper = Seconds(PipelineProfiler.PosLoopPaperTicks);
            GlobalData.AddTextToLogTab(
                $"PositionResults orderLoop — {PipelineProfiler.PosLoopOrders} order(s) visited, {PipelineProfiler.PosLoopChanged} changed | " +
                $"message {loopMsg:F1}s, fee {loopFee:F1}s, paperAssets+stepUpdate {loopPaper:F1}s, " +
                $"rest {Math.Max(0, posLoop - loopMsg - loopFee - loopPaper):F1}s");
        }

        // Sub-breakdown of PositionMonitor.HandlePosition (05-12-2026). The entry/DCA part includes a
        // nested HandlePosition after a market fill, so the parts can add up to more than the calls.
        double hpEntryDca = Seconds(PipelineProfiler.HpEntryDcaTicks);
        double hpTpCompute = Seconds(PipelineProfiler.HpTpComputeTicks);
        double hpTpReplace = Seconds(PipelineProfiler.HpTpReplaceTicks);
        double hpTriggers = Seconds(PipelineProfiler.HpTriggersTicks);
        if (PipelineProfiler.HpCalls > 0)
        {
            GlobalData.AddTextToLogTab(
                $"HandlePosition — {PipelineProfiler.HpCalls} call(s), take profit replaced {PipelineProfiler.HpTpReplaceCount} time(s) | " +
                $"entry/dca {hpEntryDca:F1}s, tp compute {hpTpCompute:F1}s, tp cancel+place {hpTpReplace:F1}s, triggers {hpTriggers:F1}s");
        }

        // Sub-breakdown of the positionCheck bucket's OTHER path: PositionMonitor.CheckThePosition,
        // run via ThreadCheckFinishedPosition.ProcessPosition -> PositionOpenAsUsual on every candle
        // that has an open position (not gated behind ForceCheckPosition like the PositionResults
        // breakdown above). Cancel = stale/timeout/reposition order cleanup, dca = the fixed-percentage
        // DCA check, handle = placing/modifying the live buy/sell orders (+ optional LockProfits).
        double checkCancel = Seconds(PipelineProfiler.CheckPosCancelTicks);
        double checkDca = Seconds(PipelineProfiler.CheckPosDcaTicks);
        double checkHandle = Seconds(PipelineProfiler.CheckPosHandleTicks);
        double checkMeasured = checkCancel + checkDca + checkHandle;
        if (checkMeasured > 0)
        {
            GlobalData.AddTextToLogTab(
                $"CheckThePosition — measured {checkMeasured:F1}s over {PipelineProfiler.CheckPosCalls} call(s) | " +
                $"cancel {checkCancel:F1}s ({checkCancel / checkMeasured:P0}), " +
                $"dca {checkDca:F1}s ({checkDca / checkMeasured:P0}), " +
                $"handle {checkHandle:F1}s ({checkHandle / checkMeasured:P0})");
        }

        // Cross-check of the positionCheck bucket itself: a dedicated wrap of the exact same statement
        // (PositionMonitor.NewCandleArrivedAsync's AddToQueue call) that positionCheck above derives via
        // subtraction. The two totals should match closely; a gap here would mean the diff-based
        // timestamps are off. cleanCandle is the method's tail (CleanCandleDataAsync), gated behind
        // !IsEmulatorMode so it stays ~0s in emulator runs.
        double addToQueue = Seconds(PipelineProfiler.PcAddToQueueTicks);
        double cleanCandle = Seconds(PipelineProfiler.PcCleanCandleTicks);
        if (addToQueue > 0 || cleanCandle > 0)
        {
            GlobalData.AddTextToLogTab(
                $"PositionCheck cross-check — addToQueue {addToQueue:F1}s (vs. positionCheck bucket {posCheck:F1}s), " +
                $"cleanCandle {cleanCandle:F1}s (live scanner only)");
        }

        // Sub-breakdown of ThreadCheckFinishedPosition.ProcessPosition — the body AddToQueue runs
        // synchronously in emulator mode, i.e. what addToQueue/positionCheck above actually measures.
        // forceCheck and PositionResults should track each other (same call site); ready was never
        // instrumented before, so this is what should explain the gap between positionCheck and
        // PositionResults + CheckThePosition.
        double ppTotal = Seconds(PipelineProfiler.PpTotalTicks);
        double ppForceCheck = Seconds(PipelineProfiler.PpForceCheckTicks);
        double ppStatusNew = Seconds(PipelineProfiler.PpStatusNewTicks);
        double ppReady = Seconds(PipelineProfiler.PpReadyTicks);
        double ppOpenAsUsual = Seconds(PipelineProfiler.PpOpenAsUsualTicks);
        if (ppTotal > 0)
        {
            GlobalData.AddTextToLogTab(
                $"ProcessPosition — measured {ppTotal:F1}s over {PipelineProfiler.PpCalls} call(s) | " +
                $"forceCheck {ppForceCheck:F1}s ({ppForceCheck / ppTotal:P0}), " +
                $"statusNew {ppStatusNew:F1}s ({ppStatusNew / ppTotal:P0}), " +
                $"ready {ppReady:F1}s ({ppReady / ppTotal:P0}) over {PipelineProfiler.PpReadyCalls} call(s), " +
                $"openAsUsual {ppOpenAsUsual:F1}s ({ppOpenAsUsual / ppTotal:P0}) over {PipelineProfiler.PpOpenAsUsualCalls} call(s)");
        }

        // Real database activity, consolidated from every instrumented call site regardless of which
        // pipeline bucket it is nested in: the per-tick Flush() (signals/positions/zones), the order+
        // trade load on ForceCheckPosition, and the final position-result persist transaction.
        double dbOpen = Seconds(PipelineProfiler.DbFlushOpenTicks);
        double dbWrite = Seconds(PipelineProfiler.DbFlushWriteTicks);
        double dbCommit = Seconds(PipelineProfiler.DbFlushCommitTicks);
        double dbFlushMeasured = dbOpen + dbWrite + dbCommit;
        if (dbFlushMeasured > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Flush (DB) — {dbFlushMeasured:F1}s over {PipelineProfiler.DbFlushCalls} flush(es), {PipelineProfiler.DbFlushItems} item(s) | " +
                $"open {dbOpen:F1}s ({dbOpen / dbFlushMeasured:P0}), " +
                $"write {dbWrite:F1}s ({dbWrite / dbFlushMeasured:P0}), " +
                $"commit {dbCommit:F1}s ({dbCommit / dbFlushMeasured:P0})");
        }

        double dbTotal = dbFlushMeasured + posLoad + posPersist;
        if (dbTotal > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Database total — {dbTotal:F1}s across the run | " +
                $"flush {dbFlushMeasured:F1}s, loadOrders {posLoad:F1}s, persist {posPersist:F1}s");
        }

        // Hub incremental sub-breakdown (the part of SignalPrepare that runs every candle in hub mode)
        double hubAdd = Seconds(PipelineProfiler.HubAddTicks);
        double hubBuild = Seconds(PipelineProfiler.HubBuildTicks);
        double hubDataInsert = Seconds(PipelineProfiler.HubDataInsertTicks);
        double hubApplyLux = Seconds(PipelineProfiler.HubApplyLuxTicks);
        double hubTotal = hubAdd + hubBuild + hubDataInsert + hubApplyLux;
        if (hubTotal > 0)
        {
            GlobalData.AddTextToLogTab(
                $"Hub incremental — {hubTotal:F1}s over {PipelineProfiler.HubIncrementalCalls} call(s) | " +
                $"hubAdd {hubAdd:F1}s ({hubAdd / hubTotal:P0}), " +
                $"buildCurrent {hubBuild:F1}s ({hubBuild / hubTotal:P0}), " +
                $"dataInsert {hubDataInsert:F1}s ({hubDataInsert / hubTotal:P0}), " +
                $"applyLux {hubApplyLux:F1}s ({hubApplyLux / hubTotal:P0})");
        }

        // Trigger-price skip diagnostic
        GlobalData.AddTextToLogTab(
            $"TriggerSkip — hasPosition {PipelineProfiler.SkipHasPosition}, " +
            $"triggersNull {PipelineProfiler.SkipTriggersNull}, " +
            $"forceCheck {PipelineProfiler.SkipForceCheck}, " +
            $"priceOutside {PipelineProfiler.SkipPriceOutside}, " +
            $"skipped {PipelineProfiler.SkipSuccess}");

        // Per-decile wall-clock breakdown — shows where the run slows down
        var decileParts = new string[10];
        for (int i = 0; i < 10; i++)
            decileParts[i] = $"{i * 10}-{i * 10 + 9}%:{Seconds(decileWallTicks[i]):F1}s";
        GlobalData.AddTextToLogTab($"Decile wall-clock — {string.Join(", ", decileParts)}");
    }


    private const uint HourMinutes = 60;


    /// <summary>The coins that take part, in the order of <paramref name="symbols"/>.</summary>
    private List<CryptoSymbol> ActiveSymbols(List<CryptoSymbol> symbols) => [.. symbols.Where(participation.IsActive)];


    /// <summary>
    /// Hands the coins that do not take part the hour that has just closed, which moves their volume, and
    /// lets the ones join that reached the limit. Serial for the decisions, parallel for the loading: a
    /// join only touches its own coin.
    /// </summary>
    private async Task JoinCoinsAsync(List<SymbolReplay> replays, CandleTime openTime, CandleTime closeTime, ReplayChunk chunk, ParallelOptions options)
    {
        long start = Stopwatch.GetTimestamp();
        List<SymbolReplay> joining = [];
        foreach (SymbolReplay replay in replays)
        {
            if (replay.Active)
                continue;
            replay.AdvanceTo(closeTime);
            if (participation.ShouldJoin(replay.Symbol))
                joining.Add(replay);
        }

        if (joining.Count > 0)
        {
            await Parallel.ForEachAsync(joining, options, async (replay, _) =>
            {
                // Reads are cut off at the clock during a run, and the rest of the chunk lies ahead of it.
                // What lies ahead only goes into the replay, never into the candle lists.
                using (EmulatorClock.Scoped(chunk.End.ToDateTime()))
                    replay.Join(openTime, closeTime, chunk.LoadTo, activeBaseInterval, participation.ParkedSince(replay.Symbol));
                // On a fixed moment, as at the start of a run (see FeedAllZigZagsAsync)
                await Core.Trend.SymbolTrend.FeedAllZigZagsAsync(replay.Symbol);
            });
            foreach (SymbolReplay replay in joining)
                participation.Join(replay.Symbol);
        }
        elapsedJoin += Stopwatch.GetTimestamp() - start;
    }


    /// <summary>
    /// Parks the coins that no longer take part, see CoinParticipation.ShouldLeave, and lets go of the ones
    /// that no longer fit.
    /// </summary>
    private async Task LeaveCoinsAsync(List<SymbolReplay> replays, CandleTime closeTime)
    {
        long start = Stopwatch.GetTimestamp();
        foreach (SymbolReplay replay in replays)
        {
            if (!replay.Active || !participation.ShouldLeave(replay.Symbol))
                continue;
            // While its candles are all still here: the prune between two chunks does not feed a parked coin
            await Core.Trend.SymbolTrend.FeedAllZigZagsAsync(replay.Symbol);
            CryptoSymbol? released = participation.Leave(replay.Symbol, closeTime);
            replay.Park();
            if (released != null)
                replays.Find(r => ReferenceEquals(r.Symbol, released))?.Leave();
        }
        elapsedJoin += Stopwatch.GetTimestamp() - start;
    }


    /// <summary>
    /// Before phase A: hand the symbol the candles that have closed at <paramref name="closeTime"/>
    /// (and with a daily candle its 24 hour volume, see <see cref="EmulatorVolume"/>), unless this
    /// base candle can move an open position and has to be handled per minute in phase A2 - then
    /// nothing is handed over here and false comes back, as ProcessComputeAsync returned null before.
    /// Only writes this symbol, so it may run in parallel; what matters is that every symbol is done
    /// before phase A reads across symbols.
    /// </summary>
    private bool AdvanceForCompute(SymbolReplay replay, CryptoCandle candle, CandleTime closeTime)
    {
        long t0 = Stopwatch.GetTimestamp();
        CryptoSymbol symbol = replay.Symbol;

        var exchange = GlobalData.ActiveExchange!;
        bool descend = activeBaseInterval.Duration > 1
            && PositionTools.PositionsOf(exchange, symbol).Any(position => PositionMonitor.CandleCanMovePosition(position, candle, closeTime));
        if (!descend)
            replay.AdvanceTo(closeTime);

        Interlocked.Add(ref elapsedProcess1m, Stopwatch.GetTimestamp() - t0);
        return !descend;
    }


    /// <summary>
    /// Phase A — per-symbol compute (parallel-safe). Hands the engine the candles that have closed
    /// and runs the first half of the pipeline (PositionMonitor.PrepareCandleAsync: indicators,
    /// order fills, signals). Returns the monitor so phase A2 can run the trade half in a fixed
    /// order. Returns null when this base candle has to be handled per minute: those minutes place
    /// orders, which reads the free balance, so the whole symbol then runs in phase A2
    /// (<see cref="ProcessPerMinuteAsync"/>).
    /// </summary>
    private async Task<PositionMonitor?> ProcessComputeAsync(SymbolReplay replay, CryptoCandle candle, CandleTime openTime, CandleTime closeTime)
    {
        long t0 = Stopwatch.GetTimestamp();
        CryptoSymbol symbol = replay.Symbol;

        // The descend decision and the hand-over of the closed candles moved to AdvanceForCompute,
        // which the replay loop runs for every symbol before phase A starts.
        //var exchange = GlobalData.ActiveExchange!;
        //bool descend = activeBaseInterval.Duration > 1
        //    && PositionTools.PositionsOf(exchange, symbol).Any(position => PositionMonitor.CandleCanMovePosition(position, candle, closeTime));
        //if (descend)
        //    return null;
        //
        //replay.AdvanceTo(closeTime);
        symbol.LastPrice = candle.Close;

        long t1 = Stopwatch.GetTimestamp();
        Interlocked.Add(ref elapsedProcess1m, t1 - t0);

        PositionMonitor positionMonitor = new(symbol, candle, activeBaseInterval.Duration);
        await positionMonitor.PrepareCandleAsync();
        Interlocked.Add(ref elapsedPipeline, Stopwatch.GetTimestamp() - t1);
        return positionMonitor;
    }


    /// <summary>
    /// The whole pipeline of one symbol for one base candle, in one go. Phase A2 runs it for a
    /// symbol whose base candle has to be handled per minute (see <see cref="ProcessComputeAsync"/>).
    /// Hands the engine the candles that have closed at this point in the replay, then runs the
    /// live scanner analysis pipeline (signals, paper-trade, position eval).
    ///
    /// Two rhythms. The ANALYSIS always runs once per base candle — that is what makes a coarser
    /// base interval faster. The ORDER handling drops to minute resolution as soon as this base
    /// candle can move an open position, because a fill has to happen on the minute it is really
    /// reached: only then do the follow-up orders (take profit, DCA, stop loss) exist from that
    /// moment on. Handling it on the coarse candle stamps the fill at the END of that candle, which
    /// is what made a 5m run miss a take profit a 1m run did take.
    /// </summary>
    private async Task ProcessPerMinuteAsync(SymbolReplay replay, CryptoCandle candle, CandleTime openTime, CandleTime closeTime)
    {
        long t0 = Stopwatch.GetTimestamp();
        CryptoSymbol symbol = replay.Symbol;

        // Can this base candle move an open position? Asked BEFORE handing over new candles, so the
        // trigger prices are those the position was left with.
        var exchange = GlobalData.ActiveExchange!;
        bool descend = activeBaseInterval.Duration > 1
            && PositionTools.PositionsOf(exchange, symbol).Any(position => PositionMonitor.CandleCanMovePosition(position, candle, closeTime));

        bool ordersHandledPerMinute = false;
        if (descend)
        {
            CryptoSymbolInterval oneMinute = symbol.GetSymbolInterval(oneMinuteInterval.IntervalPeriod);
            for (CandleTime minute = openTime; minute < closeTime; minute += 1)
            {
                // Hand over everything that closes at this minute, so the position reacts to the
                // same picture it would see in a 1m run.
                replay.AdvanceTo(minute + 1);
                if (!oneMinute.CandleList.TryGetValue(minute, out CryptoCandle minuteCandle))
                    continue;

                symbol.LastPrice = minuteCandle.Close;

                // Put the clock on this minute's close instead of leaving it at the end of the base
                // candle. PaperTradingCheckOrders walks the 1m candles up to Clock.UtcNow, so a clock
                // that already stands at the end of the base candle makes it fill orders on minutes
                // this iteration has not reached yet — a look-ahead inside the base candle that also
                // put every log line and every clock-derived timeout up to a base interval too late.
                using (EmulatorClock.Scoped((minute + 1).ToDateTime()))
                {
                    using PositionMonitor minuteMonitor = new(symbol, minuteCandle, 1);
                    await minuteMonitor.ProcessOrdersAsync();
                }
            }
            ordersHandledPerMinute = true;
        }

        // Catch up to the end of the base candle (a no-op for the intervals the loop above already
        // advanced) and let the base candle dictate the last price, exactly as the live 1m handler
        // does with its own candle.
        replay.AdvanceTo(closeTime);
        symbol.LastPrice = candle.Close;

        long t1 = Stopwatch.GetTimestamp();
        Interlocked.Add(ref elapsedProcess1m, t1 - t0);

        // Drive the exact same pipeline as the live ThreadMonitorCandle.Execute() loop:
        // SignalPrepare → SignalExecute → PaperTrading → TradingRules → CreateOrExtendPosition.
        using PositionMonitor positionMonitor = new(symbol, candle, activeBaseInterval.Duration)
        {
            OrdersAlreadyProcessed = ordersHandledPerMinute,
        };
        await positionMonitor.NewCandleArrivedAsync();
        Interlocked.Add(ref elapsedPipeline, Stopwatch.GetTimestamp() - t1);
    }


    /// <summary>
    /// Phase B — runs ONCE per minute, serially, after all symbols of the minute are computed.
    /// Persists everything the compute phase queued (created signals/positions plus the inline FVG
    /// (ScanForNew) and SMC (Detect) zone diffs), then drains the DLZ zone-calculation queue, then
    /// flushes again. Order matters: ZoneDlz.LoadZonesForSymbol (first thing in CalculateZones) resets
    /// all in-memory zones and reloads them from the DB, so the queued diffs must be flushed BEFORE
    /// the drain, and the drain's own diffs flushed after. Serial + deterministic order, so the
    /// persisted result does not depend on the (parallel) compute order.
    /// <para>
    /// Correction 31-10-2026: in the emulator nothing reaches the DLZ queue any more. SignalPrepare
    /// calls ZoneThreadCalculate.CalculateZones directly in emulator mode (phase A, per symbol), so the
    /// drain below is always empty (the "zones" bucket of the timing report stays at 0.0) and only the
    /// first flush does work. The drain and the second flush are kept as a harmless safety net.
    /// </para>
    /// </summary>
    private async Task PersistAndCalculateZonesAsync()
    {
        long t0 = Stopwatch.GetTimestamp();
        GlobalData.ThreadSaveObjects?.Flush();
        long t1 = Stopwatch.GetTimestamp();
        elapsedFlush += t1 - t0;

        if (GlobalData.ThreadZoneCalculate != null)
            await GlobalData.ThreadZoneCalculate.DrainQueueAsync();
        long t2 = Stopwatch.GetTimestamp();
        elapsedZoneDrain += t2 - t1;

        GlobalData.ThreadSaveObjects?.Flush();
        elapsedFlush += Stopwatch.GetTimestamp() - t2;
    }


    /// <summary>
    /// Every condition that reads the candles of BTC of the quote coin, whichever side and whichever
    /// half (analysis or trader) it is on: the BTC move entry filter, the market state (its BTC part,
    /// see MarketState.CalculateBtcPart) and the market exit on BTC. Used by the guard in RunAsync.
    /// </summary>
    private static List<string> ActiveBtcConditions()
    {
        List<string> names = [];
        foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
        {
            if (TradingConfig.Signals.TryGetValue(side, out SettingsCompiled? signals))
            {
                if (signals.BtcMoveActive)
                    names.Add($"analyze {side} BTC move");
                if (signals.BtcEmaActive)
                    names.Add($"analyze {side} BTC EMA");
                if (signals.MarketStateActive)
                    names.Add($"analyze {side} market state");
            }
            if (TradingConfig.Trading.TryGetValue(side, out SettingsCompiled? trading))
            {
                if (trading.BtcMoveActive)
                    names.Add($"trader {side} BTC move");
                if (trading.BtcEmaActive)
                    names.Add($"trader {side} BTC EMA");
                if (trading.MarketStateActive)
                    names.Add($"trader {side} market state");
                if (trading.MarketExitActive && trading.MarketExitUseBtc)
                    names.Add($"trader {side} market exit on BTC");
            }
        }
        return names;
    }


    /// <summary>
    /// The BTC pairs of the quote coins of this run that exist on the exchange but are not replayed.
    /// Their candle lists stay empty during the replay, so every BTC condition reads nothing.
    /// </summary>
    private static List<string> MissingBtcSymbols(CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols)
    {
        List<string> missing = [];
        HashSet<string> quotes = [];
        foreach (CryptoSymbol symbol in symbols)
        {
            if (symbol.QuoteData == null || symbol.IsBarometerSymbol() || !quotes.Add(symbol.QuoteData.Name))
                continue;
            if (exchange.TryGetSymbolByPair("BTC" + symbol.QuoteData.Name, out CryptoSymbol? btc) && !symbols.Contains(btc))
                missing.Add(btc.Name);
        }
        return missing;
    }


    /// <summary>
    /// The first point of the capital line: the start capital, stamped with the first day of the run.
    /// After the warmup, with the close of the last warmup 1m candle as the price of every symbol of
    /// the run, so a default in another coin than the reference coin is valued like on every later
    /// day instead of at 0 (31-10-2026). The prices are put back to null afterwards: the replay
    /// starts with LastPrice empty (ResetRunState / AssertCleanState), and the first base candle
    /// sets it as before. A coin without a pair in the run has no price on any day, the same as before.
    /// </summary>
    private void CaptureStartCapital(CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols, CandleTime replayFrom)
    {
        try
        {
            foreach (CryptoSymbol symbol in symbols)
            {
                // The base interval when the run has no 1m candles (a 5m or 15m base without descent)
                if (symbol.GetSymbolInterval(oneMinuteInterval.IntervalPeriod).CandleList.TryGetLastCandle(out CryptoCandle last)
                    || symbol.GetSymbolInterval(activeBaseInterval.IntervalPeriod).CandleList.TryGetLastCandle(out last))
                    symbol.LastPrice = last.Close;
            }

            // The date is handed in because the clock is parked on the END of the replay window at
            // this moment (see the preClock in RunAsync).
            AssetSnapshotTools.Capture(exchange, replayFrom.ToDateTime());
        }
        finally
        {
            foreach (CryptoSymbol symbol in symbols)
                symbol.LastPrice = null;
        }
    }


    /// <summary>
    /// Wipes all transient in-memory state so a run starts from a guaranteed clean slate.
    /// Without this, leftover positions, signals, trends, zones, indicator hubs, barometer
    /// values and paper-trading assets from a previous run leak into the next one, producing
    /// non-reproducible results.
    /// </summary>
    private static void ResetRunState(CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols)
    {
        // ── Exchange-level state ────────────────────────────────────────────────

        // Positions — a leftover position blocks signal generation for that symbol
        exchange.Data.PositionList.Clear();

        // Paper-trading asset balances
        exchange.Data.AssetList.Clear();

        // Which day the capital line last recorded (the previous run, or an earlier period)
        AssetSnapshotTools.Reset();

        // Pause rule (price-drop circuit breaker)
        exchange.Data.PauseTradingLong.Clear();
        exchange.Data.PauseTradingShort.Clear();

        // Zone-check timestamp
        exchange.LastZoneCheckTime = null;

        // The market RSI caches per quote: another run can replay the same hours with other coins
        MarketRsi.Reset();

        // Whatever a strategy plugin carries from candle to candle (fvgladder: its day EMA per symbol)
        foreach (var plugin in CryptoScanner.Core.Contracts.PluginManager.LoadedPlugins.Values.Distinct())
            plugin.ResetRunState();

        // The same for the market state and the market move
        MarketState.Reset();
        MarketMove.Reset();
        CryptoScanner.Core.Signal.EntryFilters.Reset();

        // Per-quote transient state: barometer values and pause-barometer timers
        foreach (var quoteData in exchange.Data.QuoteDataList.Values)
        {
            foreach (var barometer in quoteData.BarometerDataList.Values)
                barometer.Clear();
            foreach (var pauseBarometer in quoteData.PauseBarometerList.Values)
            {
                pauseBarometer.Calculated = null;
                pauseBarometer.Until = null;
                pauseBarometer.Text = null;
            }
        }

        // ── Global counters ─────────────────────────────────────────────────────

        GlobalData.CreatedSignalCount = 0;
        CryptoScanner.Core.Signal.SignalExecute.ResetAnalyseCount();
        GlobalData.LiveDataQueue.Clear();
        GlobalData.LiveDataQueueAdded.Clear();

        // ── Per-symbol state ────────────────────────────────────────────────────

        foreach (var symbol in symbols)
        {
            symbol.LastPrice = null;
            symbol.LastTradeDate = null;
            symbol.LastLossDate = null;
            symbol.LastTradeFetched = null;
            symbol.LastTradeIdFetched = null;

            // Per-interval transient state
            foreach (var symbolInterval in symbol.Data.SymbolIntervalList)
            {
                // Signals
                symbolInterval.SignalList.Clear();

                // Indicator hub (Skender incremental state + Lux + plugin extensions)
                symbolInterval.IndicatorHub = null;
                symbolInterval.IndicatorHubLastAdded = null;
                symbolInterval.IndicatorHubAddCount = 0;

                // Indicator data cache (CryptoData per candle)
                symbolInterval.Data.Clear();

                // Candle sync cursor
                symbolInterval.LastCandleSynchronized = null;

                // DLZ swing tracking
                symbolInterval.Dlz.Reset();

                // SMC parameter cache (forces full rescan)
                symbolInterval.Smc.ResetParameterCache();
            }

            // Nothing was analysed yet, so the zones catch up on the first candle that is (ZoneCatchUp)
            symbol.Data.LastCandleSkipped = true;

            // Trend data (Dow + BOS, symbol-level and per-interval, including ZigZag caches)
            symbol.Data.ResetTrendDataAndCaches();

            // Zone data (DLZ, FVG, SMC) and their incremental cursors
            symbol.Data.ResetDlzData();
            symbol.Data.ResetFvgData();
            symbol.Data.ResetSmcData();
            symbol.Data.ResetZoneCalculationCursors();
            symbol.Data.ZonesLoaded = false;
            symbol.Data.ZonesLoadedRunId = null;
        }
    }


    /// <summary>
    /// Verifies that transient state is actually clean after <see cref="ResetRunState"/>.
    /// Throws if anything was missed, so a forgotten reset produces a loud crash instead of
    /// silently corrupted results. This is the safety net that prevents a repeat of the
    /// original non-determinism bug.
    /// </summary>
    private static void AssertCleanState(CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols)
    {
        if (!exchange.Data.PositionList.IsEmpty)
            throw new InvalidOperationException(
                $"PositionList not empty at run start: {exchange.Data.PositionList.Count} leftover position(s).");

        if (exchange.Data.AssetList.Count > 0)
            throw new InvalidOperationException(
                $"AssetList not empty at run start: {exchange.Data.AssetList.Count} leftover asset(s).");

        // What the per-symbol checks below cannot catch: ApplyRunOverrides makes every symbol object
        // anew, so those fields are fresh by construction. The per-quote index (quoteData.SymbolList,
        // read by the market RSI, the market state and the market move) is NOT remade with them,
        // and until 31-10-2026 it kept pointing at the objects of the bootstrap.
        foreach (var symbol in symbols)
        {
            if (symbol.QuoteData != null && symbol.Status == 1 && !symbol.IsBarometerSymbol()
                && !symbol.QuoteData.SymbolList.Contains(symbol))
                throw new InvalidOperationException(
                    $"{symbol.Name}: not in the symbol index of {symbol.QuoteData.Name} at run start - " +
                    "quoteData.SymbolList is stale (IndexQuoteDataSymbols was not called after LoadSymbols).");
        }

        foreach (var symbol in symbols)
        {
            if (symbol.LastPrice != null)
                throw new InvalidOperationException(
                    $"{symbol.Name}: LastPrice not null at run start.");

            if (symbol.LastTradeDate != null)
                throw new InvalidOperationException(
                    $"{symbol.Name}: LastTradeDate not null at run start.");

            if (symbol.LastLossDate != null)
                throw new InvalidOperationException(
                    $"{symbol.Name}: LastLossDate not null at run start.");

            foreach (var symbolInterval in symbol.Data.SymbolIntervalList)
            {
                if (symbolInterval.SignalList.Count > 0)
                    throw new InvalidOperationException(
                        $"{symbol.Name} {symbolInterval.Interval!.Name}: " +
                        $"{symbolInterval.SignalList.Count} leftover signal(s).");

                if (symbolInterval.IndicatorHub != null)
                    throw new InvalidOperationException(
                        $"{symbol.Name} {symbolInterval.Interval!.Name}: " +
                        "IndicatorHub not null — stale incremental indicator state.");

                if (symbolInterval.Data.Count > 0)
                    throw new InvalidOperationException(
                        $"{symbol.Name} {symbolInterval.Interval!.Name}: " +
                        $"{symbolInterval.Data.Count} leftover indicator data entries.");

                // The trigger range is checked alongside the swings: it is a second pair of fields
                // that survives a chunk boundary just as easily, and a stale one decides whether the
                // next chunk queues a recalculation at all.
                if (symbolInterval.Dlz.LastSwingHigh != null || symbolInterval.Dlz.LastSwingLow != null
                    || symbolInterval.Dlz.TriggerRangeHigh != null || symbolInterval.Dlz.TriggerRangeLow != null)
                    throw new InvalidOperationException(
                        $"{symbol.Name} {symbolInterval.Interval!.Name}: " +
                        "DlzAdmin swing points not null.");
            }
        }
    }

}
