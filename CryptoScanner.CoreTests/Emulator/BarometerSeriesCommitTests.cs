using CryptoScanner.Core.Const;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;
using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// When a stored barometer series counts as whole, and what happens to the minutes it turns out to
/// be missing.
/// <para>
/// Until 25-10-2026 a measuring run wrote its marker at the START. Run 118 on HyperLiquid was stopped
/// at 29%, the marker already said the series was measured, and every run after it found nothing
/// from 17-03 on. Those runs measured the missing minutes again, but the pruning between chunks threw
/// them away before the save at the end of the run - only the last week survived - so the hole never
/// closed and every run paid 30 to 40 minutes for it under a log that said "reading".
/// </para>
/// <para>
/// Since 29-12-2026 a run replays the whole exchange and the marker is written at the start again, now
/// that a series that is no longer right is removed first: what is stored is right, what is missing is
/// measured and added. These tests run over real candles in the test candle store.
/// </para>
/// </summary>
[TestClass]
[DoNotParallelize]
public class BarometerSeriesCommitTests : TestBase
{
    // A quote name no real series uses, so the marker of the test database is the test's own
    private const string QuoteName = "TSTQ";

    // The replayed half hour, and the candles of the coins from 25 hours before it: the barometer of 1d
    // needs the candle of a day ago, and a minute counts as missing while one interval has no value
    private static readonly CandleTime From = new(8_000_640);
    private static readonly CandleTime Until = From + 29u;
    private static readonly CandleTime History = From - 1500u;

    private readonly CryptoQuoteData quote = new() { Name = QuoteName, MinimalVolume = 0, FetchCandles = true };
    private readonly List<CryptoSymbol> created = [];
    private CryptoInterval interval15m = null!;

    private readonly Dictionary<CryptoTradeSide, SettingsCompiled?> savedSignals = [];
    private readonly Dictionary<CryptoTradeSide, SettingsCompiled?> savedTrading = [];
    private CryptoScanner.Core.Model.CryptoExchange exchange = null!;


    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        exchange = GlobalData.ActiveExchange!;
        CandleDatabase.InitializeSchema(exchange);
        CandleDatabase.DeleteMeta(exchange, BarometerReplay.MarkerKey(QuoteName));

        // The constructor collects the intervals the barometer conditions ask about, on both sides
        foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
        {
            savedSignals[side] = TradingConfig.Signals.TryGetValue(side, out var signals) ? signals : null;
            savedTrading[side] = TradingConfig.Trading.TryGetValue(side, out var trading) ? trading : null;
            TradingConfig.Signals[side] = new SettingsCompiled();
            TradingConfig.Trading[side] = new SettingsCompiled();
        }

        interval15m = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval15m];
        foreach (string prefix in new[] { Constants.SymbolNameBarometerPrice, Constants.SymbolNameBarometerExtra })
        {
            CryptoSymbol symbol = NewSymbol(prefix);
            exchange.SymbolListName[symbol.Name] = symbol;
        }
    }


    [TestCleanup]
    public void Cleanup()
    {
        CandleDatabase.DeleteMeta(exchange, BarometerReplay.MarkerKey(QuoteName));
        foreach (CryptoSymbol symbol in created)
        {
            CandleDatabase.DeleteCandles(exchange, symbol);
            exchange.SymbolListName.Remove(symbol.Name);
        }
        created.Clear();
        Restore(TradingConfig.Signals, savedSignals);
        Restore(TradingConfig.Trading, savedTrading);
    }


    private static void Restore(Dictionary<CryptoTradeSide, SettingsCompiled> target, Dictionary<CryptoTradeSide, SettingsCompiled?> saved)
    {
        foreach ((CryptoTradeSide side, SettingsCompiled? previous) in saved)
        {
            if (previous == null)
                target.Remove(side);
            else
                target[side] = previous;
        }
    }


    private CryptoSymbol NewSymbol(string baseName)
    {
        CryptoSymbol symbol = new()
        {
            Exchange = exchange,
            ExchangeName = baseName + QuoteName,
            Name = baseName + QuoteName,
            Base = baseName,
            Quote = QuoteName,
            QuoteData = quote,
            Status = 1,
            PriceTickSize = 0.01m,
        };
        created.Add(symbol);
        return symbol;
    }


    /// <summary>A coin with 1m candles in memory and in the store from <paramref name="first"/> to the end.</summary>
    private CryptoSymbol Coin(string baseName, CandleTime first, CandleTime last, decimal step)
    {
        CryptoSymbol symbol = NewSymbol(baseName);
        CryptoCandleList candles = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).CandleList;
        decimal price = 100m;
        for (CandleTime time = first; time <= last; time += 1u)
        {
            CryptoCandle candle = new() { OpenTime = time, TickDecimals = 2 };
            candle.Open = price;
            candle.High = price;
            candle.Low = price;
            candle.Close = price;
            candle.Volume = 1000;
            candles.Add(time, candle);
            price += step;
        }
        using CandleDatabase database = new(exchange);
        database.Open();
        CandleDatabase.SaveCandlesForSymbol(database.Connection, symbol);
        return symbol;
    }


    private List<CryptoSymbol> FiveCoins() =>
        [.. new[] { "AAA", "BBB", "CCC", "DDD", "EEE" }.Select((name, index) => Coin(name, History, Until + 60u, 0.01m * (index + 1)))];


    /// <summary>One run over the half hour, stopped after <paramref name="minutes"/>; returns the minutes it measured.</summary>
    private int Run(List<CryptoSymbol> coins, uint minutes = 30)
    {
        BarometerReplay barometer = new(exchange, coins);
        barometer.BeginRun(From, Until, coins);
        barometer.LoadStoredSeries(From, Until);
        for (uint minute = 0; minute < minutes; minute++)
            barometer.Execute(From + minute);
        barometer.SaveMeasured(null);
        return barometer.MinutesMeasured;
    }


    private int StoredMinutes() => CandleSource.Load(created[0], interval15m, From, Until).Count;

    private string? StoredMarker() => CandleDatabase.ReadMeta(exchange, BarometerReplay.MarkerKey(QuoteName));


    /// <summary>The first run measures every minute, the next one reads all of them back.</summary>
    [TestMethod]
    public void ASecondRunReadsWhatTheFirstOneMeasured()
    {
        List<CryptoSymbol> coins = FiveCoins();

        Assert.AreEqual(30, Run(coins));
        Assert.AreEqual(30, StoredMinutes());
        decimal? measured = exchange.Data.GetBarometer(QuoteName, CryptoIntervalPeriod.interval15m).PriceBarometer;
        Assert.IsTrue(measured > 0, "the coins rise");

        exchange.Data.GetBarometer(QuoteName, CryptoIntervalPeriod.interval15m).PriceBarometer = null;
        Assert.AreEqual(0, Run(coins));
        Assert.AreEqual(Math.Round(measured!.Value, 2), Math.Round(
            exchange.Data.GetBarometer(QuoteName, CryptoIntervalPeriod.interval15m).PriceBarometer!.Value, 2));
    }


    /// <summary>A Stop keeps what was measured; the next run only measures the rest.</summary>
    [TestMethod]
    public void AStoppedRunLeavesOnlyTheRestToMeasure()
    {
        List<CryptoSymbol> coins = FiveCoins();

        Assert.AreEqual(12, Run(coins, minutes: 12));
        Assert.AreEqual(18, Run(coins));
        Assert.AreEqual(30, StoredMinutes());
    }


    /// <summary>
    /// A listing after the measured period and a delisting leave the series as it is. With the exact
    /// coin list in the marker either of them threw it away.
    /// </summary>
    [TestMethod]
    public void AListingOrDelistingDoesNotMeasureAgain()
    {
        List<CryptoSymbol> coins = FiveCoins();
        coins.Add(Coin("FFF", History, Until, 0.02m));
        Run(coins);

        CryptoSymbol listed = Coin("NEW", Until + 1u, Until + 60u, 0.05m);
        Assert.AreEqual(0, Run([.. coins.Where(c => c.Base != "FFF"), listed]));
    }


    /// <summary>
    /// Candles that were fetched afterwards: the coin belonged to the market of those minutes and was
    /// not measured, so the old minutes go - all of them, also the ones a short run does not reach.
    /// </summary>
    [TestMethod]
    public void ACoinFetchedLaterStartsTheSeriesFromScratch()
    {
        List<CryptoSymbol> coins = FiveCoins();
        Run(coins);
        string? before = StoredMarker();

        coins.Add(Coin("FFF", History, Until, 1m));

        Assert.AreEqual(10, Run(coins, minutes: 10));
        Assert.AreEqual(10, StoredMinutes(), "nothing of the old series is left");
        Assert.AreNotEqual(before, StoredMarker());
        Assert.AreEqual(20, Run(coins));
    }


    /// <summary>
    /// A coin that never came near the minimum volume took no part and never will in that period, so
    /// its candles arriving later are no reason to measure again.
    /// </summary>
    [TestMethod]
    public void ACoinBelowTheMinimumVolumeIsIgnored()
    {
        List<CryptoSymbol> coins = FiveCoins();
        CryptoSymbol quiet = Coin("QQQ", History, Until, 0.01m);

        Assert.AreEqual(6, RunSymbols.TakingPart(exchange, [.. coins, quiet], From, Until, 0).Count);
        Assert.AreEqual(0, RunSymbols.TakingPart(exchange, [quiet], From, Until, 15_000_000).Count);
    }


    /// <summary>
    /// The whole exchange: every active coin of a quote coin that is switched on, by name, without the
    /// barometer symbols (Setup registered those as well).
    /// </summary>
    [TestMethod]
    public void TheWholeExchangeIsEveryActiveCoinOfAnEnabledQuote()
    {
        CryptoSymbol second = NewSymbol("BBB");
        CryptoSymbol first = NewSymbol("AAA");
        CryptoSymbol delisted = NewSymbol("CCC");
        delisted.Status = 0;
        foreach (CryptoSymbol symbol in new[] { second, first, delisted })
            exchange.SymbolListName[symbol.Name] = symbol;

        CollectionAssert.AreEqual(new[] { first, second },
            RunSymbols.WholeExchange(exchange).Where(s => s.Quote == QuoteName).ToList());

        quote.FetchCandles = false;
        Assert.IsFalse(RunSymbols.WholeExchange(exchange).Any(s => s.Quote == QuoteName));
    }


    /// <summary>A coin without a candle in the period does not count, also when it has candles elsewhere.</summary>
    [TestMethod]
    public void OnlyCoinsWithCandlesInThePeriodAreReplayed()
    {
        CryptoSymbol early = Coin("AAA", History, From - 1u, 0.01m);
        CryptoSymbol inside = Coin("BBB", Until, Until + 5u, 0.01m);
        CryptoSymbol none = NewSymbol("CCC");

        CollectionAssert.AreEqual(new[] { inside }, RunSymbols.WithCandles(exchange, [early, inside, none], From, Until));
    }


    /// <summary>
    /// A barometer the runner drops again (too few coins, HasEnoughSymbols) measures nothing and
    /// overwrites nothing, so building it must not invalidate the stored series of another coin list
    /// (31-10-2026).
    /// </summary>
    [TestMethod]
    public void BuildingABarometerDoesNotTouchTheStoredMarker()
    {
        CandleDatabase.WriteMeta(exchange, BarometerReplay.MarkerKey(QuoteName), "marker");

        BarometerReplay barometer = new(exchange, [NewSymbol("AAA"), NewSymbol("BBB")]);

        Assert.IsFalse(barometer.HasEnoughSymbols);
        Assert.AreEqual("marker", StoredMarker());
    }


    /// <summary>
    /// Another emulator on the same candle file started the series again: the minutes of this run
    /// belong to the old one and may not end up between the new ones.
    /// </summary>
    [TestMethod]
    public void MinutesAreNotAddedToASeriesOfAnotherEmulator()
    {
        List<CryptoSymbol> coins = FiveCoins();
        BarometerReplay barometer = new(exchange, coins);
        barometer.BeginRun(From, Until, coins);
        barometer.Execute(From);

        CandleDatabase.WriteMeta(exchange, BarometerReplay.MarkerKey(QuoteName),
            StoredMarker()!.Replace(";id=", ";id=other"));
        barometer.SaveMeasured(null);

        Assert.AreEqual(0, StoredMinutes());
    }


    /// <summary>A stored candle before the new chunk is on disk already, so it may leave memory.</summary>
    [TestMethod]
    public void AStoredCandleBeforeTheChunkIsPruned()
    {
        CandleTime chunkFrom = new(100_000);

        Assert.IsTrue(BarometerReplay.MayBePruned(new CandleTime(99_999), chunkFrom, null));
        Assert.IsTrue(BarometerReplay.MayBePruned(new CandleTime(99_999), chunkFrom, [new CandleTime(99_000)]));
    }


    /// <summary>
    /// A minute this run measured because the store had nothing for it stays in memory, so the save
    /// at the end of the run writes it and the hole closes.
    /// </summary>
    [TestMethod]
    public void AMinuteMeasuredAgainStaysUntilTheSave()
    {
        CandleTime chunkFrom = new(100_000);

        Assert.IsFalse(BarometerReplay.MayBePruned(new CandleTime(99_999), chunkFrom, [new CandleTime(99_999)]));
    }


    /// <summary>The chunk itself is never pruned.</summary>
    [TestMethod]
    public void TheChunkItselfStays()
    {
        CandleTime chunkFrom = new(100_000);

        Assert.IsFalse(BarometerReplay.MayBePruned(chunkFrom, chunkFrom, null));
        Assert.IsFalse(BarometerReplay.MayBePruned(new CandleTime(100_001), chunkFrom, null));
    }


    /// <summary>The end-of-run line says how much of a reused series was measured again, and where.</summary>
    [TestMethod]
    public void TheEndOfRunLineCountsTheMinutesMeasuredAgain()
    {
        CandleTime first = CandleTime.FromDateTime(new DateTime(2026, 3, 17, 14, 34, 0, DateTimeKind.Utc));
        CandleTime last = CandleTime.FromDateTime(new DateTime(2026, 9, 23, 23, 59, 0, DateTimeKind.Utc));

        string text = BarometerReplay.MeasuredAgainText(270000, 393000, first, last);

        StringAssert.Contains(text, "270000 of 393000 minute(s)");
        StringAssert.Contains(text, "2026-03-17 14:34 .. 2026-09-23 23:59");
    }


    /// <summary>A series that was whole says so, so a reader of the log knows the reuse really worked.</summary>
    [TestMethod]
    public void TheEndOfRunLineSaysSoWhenNothingWasMissing()
    {
        string text = BarometerReplay.MeasuredAgainText(0, 393000, null, null);

        StringAssert.Contains(text, "all 393000 minute(s) read from the stored series");
    }
}
