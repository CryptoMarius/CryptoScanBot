using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Const;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Dapper.Contrib.Extensions;

using System.Collections.Concurrent;

namespace CryptoScanner.Emulator.Engine;


/// <summary>
/// The market barometer during a replay.
/// <para>
/// Until now a replay had no barometer at all: the live scanner calculates it from the full symbol
/// pool of a quote coin on a timer, and that timer does not run here. The consequence was not that
/// conditions were skipped but that they silently passed - a barometer condition in a queue entry
/// was tested against a value that was never calculated, and every position of every run carried a
/// barometer of zero. This class removes both.
/// </para>
/// <para>
/// It measures over the symbols of the RUN, not over the whole exchange. That is a different index
/// than the live one (50 coins against several hundred), so a threshold measured here does not
/// transfer one to one to the live scanner - but it is the market this run actually traded in, and
/// it is the same formula (CryptoBarometerPrice), which is what makes runs comparable to each other.
/// Since 29-12-2026 a run always replays the whole exchange (RunSymbols), so the two are the same
/// market, as far as the candles are in the store.
/// Below <see cref="MinimumSymbols"/> coins nothing is stored at all: an average over three coins is
/// the price change of three coins with the word "market" written on it.
/// </para>
/// <para>
/// Calculated once per replayed minute, in the serial phase of the loop, so the value a signal reads
/// is the one from the previous minute - the same small lag the live scanner has, where the timer
/// also runs behind the candle that just closed.
/// </para>
/// <para>
/// Measured ONCE per coin list. Every measurement is written into the candles of the $BMP/$BMX
/// symbols, where the live scanner has always put it, and a later run over the same coins reads them
/// back instead of computing them again - which takes the barometer out of the replay loop entirely.
/// That it is the same answer is not an assumption: runs 802 and 803 had the same period and the same
/// 66 coins, and on all 39.365 shared moments the values were identical to the cent.
/// Since 29-12-2026 there is no coin list to compare: BarometerSeriesMarker says when the stored
/// minutes are still right, and a minute that is not stored is measured and added.
/// </para>
/// <para>
/// This replaced the BarometerSnapshot table on 04-09-2026. That table stored the same measurement a
/// second time, per run, and was not covered by the purge before a run - 5.566.145 rows over 151
/// runs, most of the 1,27 GB the database had grown to, and the write-ahead log that came with it
/// made a run fail on "database is locked".
/// </para>
/// </summary>
internal sealed class BarometerReplay
{
    /// <summary>
    /// The smallest number of coins a measurement may rest on. A barometer over fewer coins is not a
    /// market (the run report uses the same threshold of five; the live scanner has no such limit,
    /// see open point 40).
    /// </summary>
    public const int MinimumSymbols = 5;

    /// <summary>
    /// The intervals a signal and a position store on themselves (Barometer15m..Barometer1d). They
    /// are always calculated, whether a condition asks for them or not, because they cost almost
    /// nothing next to the rest of a replayed minute and they are what makes a finished run
    /// answerable afterwards.
    /// </summary>
    private static readonly CryptoIntervalPeriod[] StoredOnSignal =
    [
        CryptoIntervalPeriod.interval15m,
        CryptoIntervalPeriod.interval30m,
        CryptoIntervalPeriod.interval1h,
        CryptoIntervalPeriod.interval4h,
        CryptoIntervalPeriod.interval1d,
    ];

    // Spelled out in full: CryptoExchange is also a NAMESPACE, and a namespace wins from a type of
    // the same name (CS0118) - the whole file would stop compiling on the short spelling.
    private readonly Core.Model.CryptoExchange exchange;
    private readonly List<(CryptoQuoteData QuoteData, List<CryptoSymbol> Symbols)> perQuote = [];
    private readonly List<CryptoInterval> intervals = [];

    // One result object for the whole run, exactly as the live calculation does: the loop below runs
    // per minute per interval and a fresh object per measurement would be pure garbage.
    private readonly BarometerResult result = new();

    /// <summary>
    /// The stored series this run reads and adds to: per quote coin the Id in its marker, set by
    /// <see cref="BeginRun"/>. A quote coin with too few coins has none.
    /// </summary>
    private readonly Dictionary<string, string> seriesIds = [];

    /// <summary>
    /// Per quote coin and interval, the minutes of a reused series that had no stored candle and
    /// were measured by this run. <see cref="LoadStoredSeries"/> keeps them in memory, so the save
    /// at the end of the run writes them away and the next run finds them. Until 25-10-2026 they were
    /// pruned with the chunk they belonged to: only the last chunk survived to the save, and a series
    /// with a hole was measured again by every run without the hole ever closing.
    /// Since 29-12-2026 this holds for every run - a series measured from scratch is one where every
    /// minute is missing - and the minutes go to the store between two chunks (<see cref="SaveMeasured"/>).
    /// </summary>
    private readonly Dictionary<(string Quote, CryptoIntervalPeriod Interval), HashSet<CandleTime>> measuredAgain = [];

    // What the end-of-run line reports about a reused series: the replayed minutes, the minutes at
    // least one interval had to be measured again, and the first and last of those.
    private int minutesReplayed;
    private int minutesMeasuredAgain;
    private CandleTime? firstMeasuredAgain;
    private CandleTime? lastMeasuredAgain;

    /// <summary>The Meta key of the marker of a quote coin's barometer series (<see cref="BarometerSeriesMarker"/>).</summary>
    internal static string MarkerKey(string quoteName) => "Barometer:" + Constants.SymbolNameBarometerPrice + quoteName;

    /// <summary>
    /// The trend settings part of <see cref="BarometerSeriesMarker.SettingsFor"/>: empty on the default zigzag settings,
    /// "trend=...;" otherwise.
    /// </summary>
    internal static string TrendMarkerPart()
    {
        Core.Settings.SettingsTrend trend = GlobalData.Settings.Trend;
        Core.Settings.SettingsTrend defaults = new();
        if (trend.Primary.UseHighLow == defaults.Primary.UseHighLow && trend.Primary.TrendType == defaults.Primary.TrendType
            && trend.Secondary.UseHighLow == defaults.Secondary.UseHighLow && trend.Secondary.TrendType == defaults.Secondary.TrendType)
            return "";
        return $"trend={trend.Primary.UseHighLow}/{trend.Primary.TrendType},{trend.Secondary.UseHighLow}/{trend.Secondary.TrendType};";
    }

    public BarometerReplay(Core.Model.CryptoExchange exchange, IEnumerable<CryptoSymbol> symbols)
    {
        this.exchange = exchange;

        foreach (CryptoSymbol symbol in symbols)
        {
            if (symbol.QuoteData == null || symbol.IsBarometerSymbol())
                continue;

            int index = perQuote.FindIndex(q => q.QuoteData == symbol.QuoteData);
            if (index < 0)
            {
                perQuote.Add((symbol.QuoteData, []));
                index = perQuote.Count - 1;
            }
            perQuote[index].Symbols.Add(symbol);
        }

        foreach (CryptoIntervalPeriod period in CollectIntervals())
        {
            if (GlobalData.IntervalListPeriod.TryGetValue(period, out CryptoInterval? interval))
                intervals.Add(interval);
        }
        intervals.Sort((a, b) => a.Duration.CompareTo(b.Duration));
    }


    /// <summary>
    /// Called by the runner once it has decided to keep this barometer for the run (after the
    /// HasEnoughSymbols check), before the first measurement. Decides per quote coin whether the stored
    /// series can be used (<see cref="PrepareSeries"/>) and marks the quote coins with too few coins of
    /// their own.
    /// <para>
    /// That last part since 31-10-2026: a quote coin of the run with fewer than
    /// <see cref="MinimumSymbols"/> coins never gets a barometer value. The live scanner measures such
    /// a quote coin anyway and treats the result as neutral because it rests on too few coins (open
    /// point 40, BarometerHelper.TooFewSymbols). The coin count is stored here so the emulator reaches
    /// the same neutral answer, now that a barometer that was simply not calculated refuses instead
    /// of passing (BarometerHelper.CheckValidBarometer).
    /// </para>
    /// </summary>
    /// <param name="from">The first replayed minute</param>
    /// <param name="until">The last replayed minute, not later than the present</param>
    /// <param name="exchangeSymbols">Every coin of the exchange, so also one without candles in this period</param>
    public void BeginRun(CandleTime from, CandleTime until, IReadOnlyCollection<CryptoSymbol> exchangeSymbols)
    {
        foreach ((CryptoQuoteData quoteData, List<CryptoSymbol> quoteSymbols) in perQuote)
        {
            if (quoteSymbols.Count >= MinimumSymbols)
            {
                PrepareSeries(quoteData, [.. exchangeSymbols.Where(s => s.QuoteData == quoteData)], from, until);
                continue;
            }
            foreach (CryptoInterval interval in intervals)
                exchange.Data.GetBarometer(quoteData.Name, interval.IntervalPeriod).PriceSymbolCount = quoteSymbols.Count;
            GlobalData.AddTextToLogTab($"Barometer: {quoteData.Name} has {quoteSymbols.Count} coin(s) in this run, " +
                $"fewer than {MinimumSymbols}, so its barometer conditions count as neutral (as in the live scanner)");
        }
    }


    /// <summary>
    /// Decides whether the stored series of a quote coin is still right for the coins that are in the
    /// candle store now, and starts it from scratch when it is not (see <see cref="BarometerSeriesMarker"/>).
    /// <para>
    /// From scratch means: the stored candles go first. Overwriting them minute by minute left the old
    /// ones wherever this run did not come - after a Stop, or outside a shorter period - under a marker
    /// that vouched for all of them. With an empty store nothing old can be read back, so the marker can
    /// be written right away, and a run that is stopped halfway keeps what it measured. Until 29-12-2026
    /// the marker waited for a completed run, and a stopped one was measured again completely.
    /// </para>
    /// <para>
    /// Per quote coin, so a new coin on USDC does not cost the series of USDT.
    /// </para>
    /// </summary>
    private void PrepareSeries(CryptoQuoteData quoteData, List<CryptoSymbol> symbols, CandleTime from, CandleTime until)
    {
        string key = MarkerKey(quoteData.Name);
        string settings = BarometerSeriesMarker.SettingsFor(quoteData);
        BarometerSeriesMarker? stored = BarometerSeriesMarker.Parse(CandleDatabase.ReadMeta(exchange, key));

        // The warmup of the ordinary load may have left recent candles in memory; the stored series is
        // read per chunk (LoadStoredSeries)
        List<CryptoSymbol> barometerSymbols = BarometerSymbols(quoteData.Name);
        foreach (CryptoSymbol symbol in barometerSymbols)
        {
            foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
                symbolInterval.CandleList.Clear();
        }

        string? reason = null;
        if (stored == null)
            reason = "no usable series stored yet";
        else if (stored.Settings != settings)
            reason = $"the stored series was measured with other settings ({stored.Settings}, now {settings})";
        else if (stored.FindUnmeasuredCoin(RunSymbols.TakingPart(exchange, symbols, stored.From, stored.Until, quoteData.MinimalVolume)) is string coin)
            reason = $"{coin} has candles in the measured period that were not there when it was measured";

        BarometerSeriesMarker marker;
        if (stored == null || reason != null)
        {
            CandleDatabase.DeleteMeta(exchange, key);
            int deleted = 0;
            foreach (CryptoSymbol symbol in barometerSymbols)
                deleted += CandleDatabase.DeleteCandles(exchange, symbol);

            marker = new BarometerSeriesMarker
            {
                Settings = settings,
                Id = Guid.NewGuid().ToString("N"),
                From = from,
                Until = until,
                Coins = RunSymbols.TakingPart(exchange, symbols, from, until, quoteData.MinimalVolume),
            };
            GlobalData.AddTextToLogTab($"Barometer: measuring {quoteData.Name} from scratch - {reason} " +
                $"({deleted} old candle(s) removed); later runs read it back");
        }
        else
        {
            CandleTime widestFrom = from < stored.From ? from : stored.From;
            CandleTime widestUntil = until > stored.Until ? until : stored.Until;
            marker = stored.Extend(from, until, RunSymbols.TakingPart(exchange, symbols, widestFrom, widestUntil, quoteData.MinimalVolume));
            GlobalData.AddTextToLogTab($"Barometer: reading the stored series of {quoteData.Name} " +
                $"({stored.From.ToDateTime():yyyy-MM-dd} .. {stored.Until.ToDateTime():yyyy-MM-dd}, {stored.Coins.Count} coin(s)), missing minutes are measured and added");
        }

        CandleDatabase.WriteMeta(exchange, key, marker.ToString());
        seriesIds[quoteData.Name] = marker.Id;
    }


    /// <summary>The $BMP and $BMX symbol of a quote coin, as far as they exist.</summary>
    private List<CryptoSymbol> BarometerSymbols(string quoteName)
    {
        List<CryptoSymbol> symbols = [];
        foreach (string prefix in new[] { Constants.SymbolNameBarometerPrice, Constants.SymbolNameBarometerExtra })
        {
            if (exchange.TryGetSymbolByPair(prefix + quoteName, out CryptoSymbol? symbol) && symbol != null)
                symbols.Add(symbol);
        }
        return symbols;
    }


    /// <summary>
    /// Whether the series in the store is still the one this run started with. Another emulator on the
    /// same candle file can have started it again with other settings; its minutes may not be read
    /// here, and the minutes of this run may not be added to it.
    /// </summary>
    private bool IsOwnSeries(string quoteName)
    {
        return seriesIds.TryGetValue(quoteName, out string? id)
            && BarometerSeriesMarker.Parse(CandleDatabase.ReadMeta(exchange, MarkerKey(quoteName)))?.Id == id;
    }


    /// <summary>
    /// Measure every interval of every quote coin once at <paramref name="lastClosedMinute"/>, the
    /// minute before the replay starts, so the first replayed minute reads a barometer like the live
    /// scanner always has one (31-10-2026). Before that the first minute had none, because the values
    /// are reset per run and the loop measures after each minute, and a missing barometer let every
    /// condition pass in the emulator. Measured over the warmup candles and not stored: the candles
    /// of the series start at the first replayed minute, as before. The market trend is left out:
    /// no condition reads it, it only travels into the $BMX candles.
    /// </summary>
    public void MeasureBeforeStart(CandleTime lastClosedMinute)
    {
        foreach ((CryptoQuoteData quoteData, List<CryptoSymbol> symbols) in perQuote)
        {
            foreach (CryptoInterval interval in intervals)
                BarometerTools.CalculateForSymbols(exchange, quoteData, symbols, interval, lastClosedMinute, MinimumSymbols, result);
        }
    }


    /// <summary>
    /// The intervals to measure: the five that are stored on every signal, plus every interval a
    /// barometer condition asks about - on either side, for the analysis as well as for the trader.
    /// A condition on an interval that is not measured is the silent pass this class exists to
    /// remove, so the conditions decide what is calculated rather than the other way around.
    /// </summary>
    private static IEnumerable<CryptoIntervalPeriod> CollectIntervals()
    {
        HashSet<CryptoIntervalPeriod> periods = [.. StoredOnSignal];

        foreach (CryptoTradeSide side in Sides)
        {
            foreach (CryptoIntervalPeriod period in TradingConfig.Signals[side].Barometer.Keys)
                periods.Add(period);
            foreach (CryptoIntervalPeriod period in TradingConfig.Trading[side].Barometer.Keys)
                periods.Add(period);
        }

        return periods;
    }


    private static readonly CryptoTradeSide[] Sides = [CryptoTradeSide.Long, CryptoTradeSide.Short];


    /// <summary>
    /// Every barometer condition that is set right now, whichever side it is on. Used by the guard
    /// that refuses to start a run with conditions it cannot measure.
    /// </summary>
    public static List<string> ActiveConditions()
    {
        List<string> names = [];
        foreach (CryptoTradeSide side in Sides)
        {
            foreach (CryptoIntervalPeriod period in TradingConfig.Signals[side].Barometer.Keys)
                names.Add($"analyze {side} {period}");
            foreach (CryptoIntervalPeriod period in TradingConfig.Trading[side].Barometer.Keys)
                names.Add($"trader {side} {period}");
            if (TradingConfig.Signals[side].BarometerConsensusActive && TradingConfig.Signals[side].BarometerMinConsensus > 0)
                names.Add($"analyze {side} consensus");
            // The market breadth reads the 1h barometer as well (BarometerHelper.CheckBreadth), and
            // since 31-10-2026 a breadth that was not calculated refuses in the emulator too, so a run
            // without a barometer must not start with it set (it would refuse every signal).
            if (TradingConfig.Signals[side].BarometerBreadthActive)
                names.Add($"analyze {side} breadth");
            if (TradingConfig.Trading[side].BarometerBreadthActive)
                names.Add($"trader {side} breadth");
        }
        return names;
    }


    /// <summary>
    /// Measure every interval for every quote coin of the run. Called once per replayed minute from
    /// the serial phase, with the last minute that has fully closed.
    /// </summary>
    public void Execute(CandleTime lastClosedMinute)
    {
        bool traderReadsTrend = TraderReadsCachedTrend();
        bool measuredThisMinuteAgain = false;
        minutesReplayed++;

        foreach ((CryptoQuoteData quoteData, List<CryptoSymbol> symbols) in perQuote)
        {
            // First read back what an earlier run over the same coins already measured. The
            // barometer is a function of the candles, the coin list and the volume threshold, and
            // none of those changed - runs 802 and 803 proved it on their own numbers: same period,
            // same 66 coins, and on all 39.365 shared moments the values were identical to the cent.
            // Whether that still holds is decided once, at the start of the run (BeginRun).
            List<CryptoInterval> toMeasure = [];
            List<CryptoInterval> withoutMarketTrend = [];
            foreach (CryptoInterval interval in intervals)
            {
                if (ReadCandles(quoteData.Name, interval, lastClosedMinute, out bool marketTrendRead))
                {
                    if (!marketTrendRead)
                        withoutMarketTrend.Add(interval);
                    continue;
                }

                toMeasure.Add(interval);
                withoutMarketTrend.Add(interval);
            }

            // The market trend of this quote coin, once per minute for the whole quote rather than
            // once per interval: the trend is a property of the coin, not of the interval it is
            // asked about, so computing it inside the interval loop would do the same work five
            // times. Only for the intervals the stored series did not hand it back for: until
            // 03-10-2026 it was measured every minute BEFORE the read above, which then overwrote
            // it - 30,8 million trend calculations per run (minutes x coins x two zigzag settings)
            // thrown away, 2.023s of the 2.838s run 1870 took. Runs went from 20 to 53 minutes on
            // the day it was added (19-09-2026).
            if (MustMeasureMarketTrend(withoutMarketTrend.Count, traderReadsTrend))
                MeasureMarketTrend(quoteData, symbols, withoutMarketTrend);

            foreach (CryptoInterval interval in toMeasure)
            {
                BarometerTools.CalculateForSymbols(exchange, quoteData, symbols, interval, lastClosedMinute, MinimumSymbols, result);
                StoreCandles(quoteData.Name, interval);
            }

            if (toMeasure.Count > 0)
                measuredThisMinuteAgain = true;
        }

        if (measuredThisMinuteAgain)
        {
            minutesMeasuredAgain++;
            firstMeasuredAgain ??= lastClosedMinute;
            lastMeasuredAgain = lastClosedMinute;
        }
    }


    /// <summary>
    /// Log how much of a reused series this run had to measure again: "reading the series" at the
    /// start says nothing about the minutes that turn out to be missing. Run 119 on HyperLiquid read
    /// for 29% and measured the rest, 2.399s of a 6.001s run, under a log that said it was reading.
    /// Nothing to say for a run that measured the whole series itself.
    /// Since 29-12-2026 it says so for every run, also one that measured everything.
    /// </summary>
    public void LogMeasuredAgain()
    {
        GlobalData.AddTextToLogTab(MeasuredAgainText(minutesMeasuredAgain, minutesReplayed, firstMeasuredAgain, lastMeasuredAgain));
    }


    /// <summary>The replayed minutes this run had to measure, because the store had nothing for them.</summary>
    internal int MinutesMeasured => minutesMeasuredAgain;


    /// <summary>The end-of-run line of <see cref="LogMeasuredAgain"/>.</summary>
    internal static string MeasuredAgainText(int measuredAgain, int replayed, CandleTime? first, CandleTime? last)
    {
        if (measuredAgain == 0 || first == null || last == null)
            return $"Barometer: all {replayed} minute(s) read from the stored series";

        return $"Barometer: {measuredAgain} of {replayed} minute(s) were missing from the stored series and were measured again " +
            $"({first.Value.ToDateTime():yyyy-MM-dd HH:mm} .. {last.Value.ToDateTime():yyyy-MM-dd HH:mm}), the result is saved with the candles of this run";
    }


    /// <summary>
    /// Whether a barometer candle in memory may go when the next chunk is loaded: one before the
    /// chunk that came from the store, which is still on disk. A minute this run measured because the
    /// store had nothing for it stays, so the save at the end of the run writes it away.
    /// </summary>
    internal static bool MayBePruned(CandleTime openTime, CandleTime chunkFrom, HashSet<CandleTime>? measuredAgain)
    {
        return openTime < chunkFrom && (measuredAgain == null || !measuredAgain.Contains(openTime));
    }


    /// <summary>
    /// Put the stored $BMP/$BMX candles of one chunk into memory, so <see cref="ReadCandles"/> can
    /// find them. Only when the series is reused; a run that measures writes them itself.
    /// <para>
    /// Missing until 03-10-2026, and with it the whole reuse did nothing: the startup load only
    /// reads the recent days of a symbol (GetCandleFetchStart), so the series of a replay months
    /// back was never in memory. Every read missed, and every minute the barometer AND the market
    /// trend were calculated again while the log said "reading the series measured by an earlier
    /// run". The previous chunk is dropped first, the same way the replay prunes the candles of its
    /// own coins, so memory stays at one chunk instead of growing with the length of the run.
    /// </para>
    /// <para>
    /// Except the minutes this run measured itself because the store had nothing for them: those
    /// stay until the save at the end of the run (see measuredAgain). A series with a hole therefore
    /// costs at most the memory a measuring run already uses.
    /// Since 29-12-2026 they go to the store between two chunks (<see cref="SaveMeasured"/>), so only a
    /// chunk that could not be written is still there.
    /// </para>
    /// </summary>
    public void LoadStoredSeries(CandleTime from, CandleTime to)
    {
        foreach ((CryptoQuoteData quoteData, _) in perQuote)
        {
            bool ownSeries = IsOwnSeries(quoteData.Name);
            foreach (string prefix in new[] { Constants.SymbolNameBarometerPrice, Constants.SymbolNameBarometerExtra })
            {
                if (!exchange.TryGetSymbolByPair(prefix + quoteData.Name, out CryptoSymbol? symbol) || symbol == null)
                    continue;

                foreach (CryptoInterval interval in intervals)
                {
                    List<CryptoCandle> stored = ownSeries ? CandleSource.Load(symbol, interval, from, to) : [];
                    CryptoCandleList candles = symbol.GetSymbolInterval(interval.IntervalPeriod).CandleList;
                    measuredAgain.TryGetValue((quoteData.Name, interval.IntervalPeriod), out HashSet<CandleTime>? keep);
                    lock (candles)
                    {
                        // What this run measured itself stays until the save at the end of the run,
                        // see measuredAgain.
                        foreach (CandleTime old in candles.Keys.Where(k => MayBePruned(k, from, keep)).ToList())
                            candles.Remove(old);

                        // A minute this run already measured itself keeps its own value.
                        foreach (CryptoCandle candle in stored)
                            candles.TryAdd(candle.OpenTime, candle);
                    }
                }
            }
        }
    }


    /// <summary>
    /// Write the $BMP/$BMX candles this run measured to the candle store and drop the ones before
    /// <paramref name="before"/> from memory. Called between two chunks, like the pruning of the run's own
    /// coins, and with null at the end of the run, which leaves the memory as it is.
    /// <para>
    /// Added 31-10-2026. A measuring run stores a candle per minute per interval for both barometer
    /// symbols (the reuse reads them back per minute, see <see cref="ReadCandles"/>, so the spacing has
    /// to stay per minute) and nothing ever pruned them: <see cref="LoadStoredSeries"/>, the only
    /// pruning, returns at once when the series is not reused. On 273 days that is 5 intervals x 2
    /// symbols x ~393.000 minutes in memory, all written in one go by the save at the end of the run.
    /// Now each chunk is written when it is done and memory stays at one chunk. A chunk that cannot be
    /// written stays in memory for the next save (29-12-2026; if that fails too, a later run finds the
    /// minutes missing and measures them).
    /// </para>
    /// </summary>
    public void SaveMeasured(CandleTime? before)
    {
        foreach ((CryptoQuoteData quoteData, _) in perQuote)
        {
            // Nothing measured: everything came out of the store and LoadStoredSeries does the pruning
            if (!measuredAgain.Keys.Any(k => k.Quote == quoteData.Name))
                continue;

            List<CryptoSymbol> symbols = BarometerSymbols(quoteData.Name);
            if (IsOwnSeries(quoteData.Name))
            {
                try
                {
                    using CandleDatabase database = new(exchange);
                    database.Open();
                    foreach (CryptoSymbol symbol in symbols)
                        CandleDatabase.SaveCandlesForSymbol(database.Connection, symbol);
                }
                catch (Exception error)
                {
                    GlobalData.AddErrorToLogTab($"Barometer: writing the series of {quoteData.Name} failed ({error.Message}), " +
                        "a next save tries again and a later run measures what is missing");
                    continue;
                }
            }
            else
                GlobalData.AddTextToLogTab($"Barometer: the measured minutes of {quoteData.Name} are not stored, " +
                    "another emulator started that series again during this run");

            foreach (CryptoInterval interval in intervals)
            {
                measuredAgain.Remove((quoteData.Name, interval.IntervalPeriod));
                if (before is CandleTime cutoff)
                {
                    foreach (CryptoSymbol symbol in symbols)
                        symbol.GetSymbolInterval(interval.IntervalPeriod).CandleList.RemoveBefore(cutoff);
                }
            }
        }
    }


    /// <summary>
    /// Whether a stored $BMX candle carries a market trend: a pair of exact zeroes is a minute
    /// nobody measured (MarketTrendBackfill uses the same rule).
    /// </summary>
    internal static bool MarketTrendWasStored(decimal? primary, decimal? secondary)
    {
        return (primary ?? 0m) != 0m || (secondary ?? 0m) != 0m;
    }


    /// <summary>
    /// Whether the market trend has to be measured this minute: when the stored series left an
    /// interval without it, or when the trader reads the trend that measuring leaves behind on
    /// every coin (see <see cref="TraderReadsCachedTrend"/>).
    /// </summary>
    internal static bool MustMeasureMarketTrend(int intervalsWithoutMarketTrend, bool traderReadsTrend)
    {
        return traderReadsTrend || intervalsWithoutMarketTrend > 0;
    }


    /// <summary>
    /// True when a trading condition reads the trend of a coin. Measuring the market trend computes
    /// that trend on every coin each minute as a side effect, and PositionMonitor checks these
    /// conditions on the stored value without computing it again - so when one is set, skipping the
    /// measurement would let the trader read a trend from the last signal instead of the current
    /// one. The analysis side is not in this list: SignalCreate computes the trend itself right
    /// before it reads it.
    /// </summary>
    internal static bool TraderReadsCachedTrend()
    {
        foreach (CryptoTradeSide side in Sides)
        {
            if (!TradingConfig.Trading.TryGetValue(side, out var trading))
                continue;
            if (trading.Trend.Count != 0 || trading.SymbolTrend.Count != 0 || trading.SymbolTrendSecondary.Count != 0)
                return true;
        }
        return false;
    }


    /// <summary>
    /// The market trend: the average trend percentage over the coins of this quote coin, for the
    /// primary and the secondary zigzag settings. Stored on the barometer data of every interval of
    /// this quote, so it travels into the $BMX candle next to the barometer itself.
    /// <para>
    /// A different thing from the barometer beside it, and that is the point: the barometer averages
    /// a price CHANGE over an interval, so it is a return, while this averages a TREND, which is
    /// structural. A market can be structurally up while the last hour is red, and only these two
    /// numbers together say so.
    /// </para>
    /// <para>
    /// Not to be confused with SettingsTextual.SymbolTrend, which tests the trend of
    /// ONE coin - that one is really a coin trend. This is the market.
    /// </para>
    /// <para>
    /// The cost is bounded by candle closes, not by how often this is called: CalculateSymbolTrendAsync
    /// keeps the answer on the symbol and only recomputes the intervals whose candle has advanced.
    /// Measured on a real run the whole trend calculation was 89,6s over 133.784 calls on a run of
    /// 1280,7s; doing it for every coin every minute multiplies the RECOMPUTATIONS by about three,
    /// not the calls.
    /// </para>
    /// <para>
    /// Same two rules as the barometer: only coins that carry enough volume take part, and below
    /// <see cref="MinimumSymbols"/> of them nothing is stored at all - an average over three coins is
    /// the trend of three coins with the word "market" written on it.
    /// </para>
    /// </summary>
    private void MeasureMarketTrend(CryptoQuoteData quoteData, List<CryptoSymbol> symbols, List<CryptoInterval> targets)
    {
        // The measurement itself lives in the core, because the live scanner does exactly the same
        // thing from BarometerTools - see MarketTrend for why it is not written out twice. Blocking
        // on the trend task is on purpose there: this runs in the serial phase of the replay loop,
        // where nothing else is touching these symbols.
        (decimal? averagePrimary, decimal? averageSecondary) = Core.Trend.MarketTrend.Measure(symbols, MinimumSymbols);

        // Only the intervals the stored series did not hand a market trend back for. An interval
        // that was read keeps the stored value, which is what it ended up with before as well:
        // the read used to come after this and overwrote it.
        foreach (CryptoInterval interval in targets)
        {
            CryptoBarometerData data = exchange.Data.GetBarometer(quoteData.Name, interval.IntervalPeriod);
            data.MarketTrendPrimary = averagePrimary;
            data.MarketTrendSecondary = averageSecondary;
        }
    }


    /// <summary>
    /// Put the stored measurement of this minute back into the exchange data, so everything that
    /// reads the barometer - the trading conditions, and the five columns a signal records - sees
    /// exactly what the run that measured it saw. False when there is no candle for this minute,
    /// which puts the caller back on calculating.
    /// </summary>
    private bool ReadCandles(string quoteName, CryptoInterval interval, CandleTime at, out bool marketTrendRead)
    {
        marketTrendRead = false;
        if (!exchange.TryGetSymbolByPair(Constants.SymbolNameBarometerPrice + quoteName, out CryptoSymbol? primary)
            || primary == null)
            return false;

        CryptoCandleList candles = primary.GetSymbolInterval(interval.IntervalPeriod).CandleList;
        CryptoCandle candle;
        lock (candles)
        {
            if (!candles.TryGetValue(at, out candle))
                return false;
        }

        CryptoCandle extra = default;
        bool hasExtra = false;
        if (exchange.TryGetSymbolByPair(Constants.SymbolNameBarometerExtra + quoteName, out CryptoSymbol? second) && second != null)
        {
            CryptoCandleList extraCandles = second.GetSymbolInterval(interval.IntervalPeriod).CandleList;
            lock (extraCandles)
                hasExtra = extraCandles.TryGetValue(at, out extra);
        }

        CryptoBarometerData data = exchange.Data.GetBarometer(quoteName, interval.IntervalPeriod);
        data.PriceDateTime = at;
        data.PriceBarometer = BarometerCandleFields.Read(candle, BarometerGraphValue.Average);
        data.PriceMedian = BarometerCandleFields.Read(candle, BarometerGraphValue.Median);
        data.PricePercentageRising = BarometerCandleFields.Read(candle, BarometerGraphValue.Rising);
        data.PriceSpread = BarometerCandleFields.Read(candle, BarometerGraphValue.Spread);
        data.PriceSymbolCount = (int)BarometerCandleFields.Read(candle, BarometerGraphValue.SymbolCount);
        if (hasExtra)
        {
            data.PriceMovement = BarometerCandleFields.Read(extra, BarometerGraphValue.Movement);
            data.PriceBitcoinVersusMarket = BarometerCandleFields.Read(extra, BarometerGraphValue.BitcoinVersusMarket);
            data.PriceOutlierCount = (int)extra.High;
            data.MarketTrendPrimary = BarometerCandleFields.Read(extra, BarometerGraphValue.MarketTrendPrimary);
            data.MarketTrendSecondary = BarometerCandleFields.Read(extra, BarometerGraphValue.MarketTrendSecondary);

            // A series stored before the market trend existed (19-09-2026) has zero in both fields.
            // Same test as MarketTrendBackfill: both exactly zero means never measured, so that
            // minute is measured instead of trading on a market trend of nought.
            marketTrendRead = MarketTrendWasStored(data.MarketTrendPrimary, data.MarketTrendSecondary);
        }
        return true;
    }


    /// <summary>
    /// Write one measurement into the candles of the two barometer symbols, exactly where the live
    /// scanner puts it - $BMP&lt;quote&gt; for the average, median, breadth, spread and coin count,
    /// $BMX&lt;quote&gt; for movement, bitcoin-against-the-market and the outlier count.
    /// <para>
    /// This replaced the BarometerSnapshot table on 04-09-2026. That table existed for one reason,
    /// spelled out in its own summary: "used to live only in the candles of the barometer symbols -
    /// WHICH THE EMULATOR DOES NOT WRITE". It does now, so the table was storing a second copy of
    /// something the candle format already holds - and it never shrank, because the purge before a
    /// run did not cover it. It reached 5.566.145 rows over 151 runs, most of the 1,27 GB the
    /// database had grown to, and the 1443 MB write-ahead log that made run 807 fail with
    /// "database is locked".
    /// </para>
    /// <para>
    /// Written at the heartbeat rather than per minute, which is what the snapshot did too. The live
    /// scanner writes a candle per minute because it draws a seven-hour graph; a seven-month replay
    /// on that rate would be 1,5 million candles for a figure that moves slowly on the intervals it
    /// is measured over. The series therefore has hourly spacing - it is read as points, not as
    /// candlesticks, the same way the graph already treats these symbols.
    /// Correction 31-10-2026: the paragraph above no longer describes the code. A candle is written
    /// for every replayed minute (at = the minute just measured), because the reuse reads the series
    /// back minute by minute (ReadCandles). A measuring run writes them away and drops them from
    /// memory per chunk (SaveMeasured).
    /// </para>
    /// <para>
    /// There are no rows per position any more either. A position already carries the average per
    /// interval in Barometer15m..Barometer1d, filled by SignalCreate, and the rest of the
    /// measurement is a lookup in this series at the position's open time.
    /// </para>
    /// </summary>
    private void StoreCandles(string quoteName, CryptoInterval interval)
    {
        CryptoBarometerData data = exchange.Data.GetBarometer(quoteName, interval.IntervalPeriod);
        if (!data.PriceBarometer.HasValue || !data.PriceDateTime.HasValue)
            return; // nothing measured (yet) - a candle of zeroes would read as a flat market

        CandleTime at = data.PriceDateTime.Value;
        StoreOne(Constants.SymbolNameBarometerPrice + quoteName, interval, at, data, extra: false);
        StoreOne(Constants.SymbolNameBarometerExtra + quoteName, interval, at, data, extra: true);

        // A reused series that had no candle here: remember the minute, so the pruning between
        // chunks leaves it for the save at the end of the run. A measuring run prunes nothing.
        // (Since 31-10-2026 a measuring run writes and prunes per chunk, see SaveMeasured.)
        if (!measuredAgain.TryGetValue((quoteName, interval.IntervalPeriod), out HashSet<CandleTime>? minutes))
        {
            minutes = [];
            measuredAgain[(quoteName, interval.IntervalPeriod)] = minutes;
        }
        minutes.Add(at);
    }


    private void StoreOne(string symbolName, CryptoInterval interval, CandleTime at, CryptoBarometerData data, bool extra)
    {
        if (!exchange.TryGetSymbolByPair(symbolName, out CryptoSymbol? symbol) || symbol == null)
            return;

        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
        CryptoCandleList candles = symbolInterval.CandleList;

        lock (candles)
        {
            if (!candles.TryGetValue(at, out CryptoCandle candle))
                candle = new CryptoCandle { OpenTime = at };

            // TickDecimals FIRST: CryptoCandle keeps its prices as integer ticks, so a value written
            // before the scale is set is rounded to whole numbers - a barometer of 0,89 would come
            // back as 1. Same reason Store() takes the candle by ref: it is a struct, and assigning
            // to a copy would store an all-zero candle.
            candle.TickDecimals = symbol.PriceDecimals;
            if (extra)
                BarometerCandleFields.StoreExtra(ref candle, data);
            else
                BarometerCandleFields.Store(ref candle, data);

            candles[at] = candle;

            if (at > symbolInterval.LastCandleSynchronized)
                symbolInterval.LastCandleSynchronized = at;
        }
    }


    /// <summary>The intervals being measured, for the line the run logs about itself.</summary>
    public string IntervalText => string.Join(", ", intervals.Select(i => i.Name));

    /// <summary>The number of coins the barometer of each quote coin rests on.</summary>
    public string SymbolCountText => string.Join(", ", perQuote.Select(q => $"{q.QuoteData.Name} {q.Symbols.Count}"));

    /// <summary>True when at least one quote coin has enough coins for a barometer that means anything.</summary>
    public bool HasEnoughSymbols => perQuote.Exists(q => q.Symbols.Count >= MinimumSymbols);
}
