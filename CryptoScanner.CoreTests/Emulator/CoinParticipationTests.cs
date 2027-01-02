using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Zones;
using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// Which coins of a run have their candles in memory (30-12-2026): the limits a coin joins and leaves at,
/// the coins that always take part, what a coin keeps while it does not, and that a coin that comes back
/// holds the same candles as one that never left - and none from the future.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CoinParticipationTests : TestBase
{
    private const string QuoteName = "TSTP";
    private const double Minimum = 1_000_000;

    private readonly CryptoQuoteData quote = new() { Name = QuoteName, MinimalVolume = Minimum, FetchCandles = true };
    private readonly List<CryptoSymbol> created = [];
    private CryptoScanner.Core.Model.CryptoExchange exchange = null!;
    private IClock savedClock = null!;


    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        exchange = GlobalData.ActiveExchange!;
        CandleDatabase.InitializeSchema(exchange);
        savedClock = GlobalData.Clock;
    }


    [TestCleanup]
    public void Cleanup()
    {
        GlobalData.Clock = savedClock;
        foreach (CryptoSymbol symbol in created)
        {
            CandleDatabase.DeleteCandles(exchange, symbol);
            exchange.SymbolListName.Remove(symbol.Name);
        }
        created.Clear();
        exchange.Data.AssetList.TryRemove("HELD", out _);
    }


    private CryptoSymbol Coin(string baseName, double volume = 0)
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
            Volume = volume,
        };
        exchange.SymbolListName[symbol.Name] = symbol;
        created.Add(symbol);
        return symbol;
    }


    [TestMethod]
    public void ACoinJoinsAboveTheUpperLimitAndLeavesBelowTheLowerOne()
    {
        CryptoSymbol coin = Coin("AAA");
        CoinParticipation participation = new(exchange, [coin]);

        coin.Volume = 0.89 * Minimum;
        Assert.IsFalse(participation.ShouldJoin(coin));
        coin.Volume = 0.91 * Minimum;
        Assert.IsTrue(participation.ShouldJoin(coin), "Before it may trade, so its candles are there in time");
        Assert.IsTrue(coin.EnoughVolume(), "The same limit as everything that is measured over the coins with enough volume");

        participation.Join(coin);
        coin.Volume = 0.80 * Minimum;
        Assert.IsFalse(participation.ShouldLeave(coin), "Between the limits a coin stays as it is");
        Assert.IsFalse(participation.ShouldJoin(coin));
        coin.Volume = 0.75 * Minimum;
        Assert.IsTrue(participation.ShouldLeave(coin));

        participation.Leave(coin, new CandleTime(8_000_640));
        Assert.IsFalse(participation.IsActive(coin));
        Assert.AreEqual(1, participation.JoinedCount);
        Assert.AreEqual(1, participation.LeftCount);
    }


    [TestMethod]
    public void WithoutAMinimumVolumeEveryCoinTakesPart()
    {
        quote.MinimalVolume = 0;
        CryptoSymbol coin = Coin("AAA", 0);
        CoinParticipation participation = new(exchange, [coin]);
        Assert.IsTrue(participation.ShouldJoin(coin));
        Assert.IsFalse(participation.ShouldLeave(coin));
    }


    [TestMethod]
    public void CoinsThatAreReadOrHeldStayWhateverTheirVolume()
    {
        CryptoSymbol bitcoin = Coin("BTC", 0);
        CryptoSymbol held = Coin("HELD", 0);
        CryptoSymbol other = Coin("AAA", 0);
        exchange.Data.AssetList["HELD"] = new CryptoAsset { Name = "HELD", Total = 3 };
        CoinParticipation participation = new(exchange, [bitcoin, held, other]);

        foreach (CryptoSymbol coin in new[] { bitcoin, held })
        {
            Assert.IsTrue(participation.ShouldJoin(coin), coin.Name);
            Assert.IsFalse(participation.ShouldLeave(coin), coin.Name);
        }
        Assert.IsFalse(participation.ShouldJoin(other));
        Assert.IsTrue(participation.ShouldLeave(other));
    }


    [TestMethod]
    public void ARunThatGoesOnTakesTheCoinsOfItsState()
    {
        CryptoSymbol between = Coin("AAA", 0.80 * Minimum);
        CryptoSymbol quiet = Coin("BBB", 0.10 * Minimum);
        CoinParticipation participation = new(exchange, [between, quiet]);
        HashSet<string> none = [];

        Assert.IsFalse(participation.TakesPartAtStart(between, goesOn: false, null, none), "A new run: only above the upper limit");
        Assert.IsTrue(participation.TakesPartAtStart(between, goesOn: true, [between.Name], none));
        Assert.IsFalse(participation.TakesPartAtStart(between, goesOn: true, [], none));
        // A state from before the coins were stored: every coin was in memory
        Assert.IsTrue(participation.TakesPartAtStart(between, goesOn: true, null, none));
        Assert.IsFalse(participation.TakesPartAtStart(quiet, goesOn: true, null, none));
        Assert.IsTrue(participation.TakesPartAtStart(quiet, goesOn: true, [], [quiet.Name]), "A coin with a position always");
    }


    [TestMethod]
    public void TheCoinsAreInTheStoredState()
    {
        CryptoSymbol coin = Coin("AAA", Minimum);
        string state = RunStateSnapshot.Build(exchange, [coin], new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), stopped: false,
            new RunStore.State { SignalCount = 0, LastIds = [] }, target: null, ["AAATSTP", "CCCTSTP"],
            [KeyValuePair.Create("ZZZTSTP", 8_000_640u), KeyValuePair.Create("BBBTSTP", 8_000_700u)])!;
        using RunStateRestore restore = RunStateRestore.Parse(state);
        CollectionAssert.AreEquivalent(new[] { "AAATSTP", "CCCTSTP" }, restore.ActiveCoins()!.ToList());
        CollectionAssert.AreEqual(new[] { KeyValuePair.Create("ZZZTSTP", 8_000_640u), KeyValuePair.Create("BBBTSTP", 8_000_700u) },
            restore.ParkedCoins(), "In the order they left");

        string old = RunStateSnapshot.Build(exchange, [coin], new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), stopped: false,
            new RunStore.State { SignalCount = 0, LastIds = [] }, target: null)!;
        using RunStateRestore oldRestore = RunStateRestore.Parse(old);
        Assert.IsNull(oldRestore.ActiveCoins());
        Assert.AreEqual(0, oldRestore.ParkedCoins().Count);
    }


    [TestMethod]
    public void LeavingKeepsWhatTheCandlesCannotGiveBack()
    {
        CryptoSymbol coin = Coin("AAA");
        CryptoSymbolInterval hour = coin.GetSymbolInterval(CryptoIntervalPeriod.interval1h);
        CryptoSymbolInterval quarter = coin.GetSymbolInterval(CryptoIntervalPeriod.interval15m);
        CandleTime time = new(8_000_640);
        hour.CandleList.Add(time, Candle(time, 100m));
        quarter.CandleList.Add(time, Candle(time, 100m));
        quarter.TrendBosPrimary.LastFiredStructureEventTimes["choch.primary"] = time;
        quarter.Fvg.ProcessedCandleMarker = time;
        quarter.Dlz.ProcessedCandleMarker = time;
        coin.Data.LastCandleSkipped = false;

        CoinParticipation.Release(coin);

        Assert.AreEqual(1, hour.CandleList.Count, "The volume is counted from the 1h candles");
        Assert.AreEqual(0, quarter.CandleList.Count);
        Assert.AreEqual(time, quarter.TrendBosPrimary.LastFiredStructureEventTimes["choch.primary"], "Or a CHoCH fires twice");
        Assert.AreEqual(time, quarter.Fvg.ProcessedCandleMarker);
        Assert.AreEqual(time, quarter.Dlz.ProcessedCandleMarker);
        Assert.IsTrue(coin.Data.LastCandleSkipped, "So the zones catch up when it comes back");

        // And a stored state in between keeps the place of the DLZ zones
        SymbolRunState state = SymbolRunState.Capture(coin)!;
        quarter.Dlz.ProcessedCandleMarker = null;
        state.Restore(coin, 42);
        Assert.AreEqual(time, quarter.Dlz.ProcessedCandleMarker);
        Assert.IsTrue(coin.Data.LastCandleSkipped);
    }


    private static CryptoCandle Candle(CandleTime time, decimal price) => new()
    {
        OpenTime = time, TickDecimals = 2, Open = price, High = price + 1, Low = price - 1, Close = price, Volume = 1000,
    };


    /// <summary>
    /// The same coin twice over the same candles: one stays, the other leaves and joins again. From the
    /// join on both hold the same candles over the warmup depth, on every interval, minute after minute.
    /// </summary>
    [TestMethod]
    public void ACoinThatJoinsHoldsTheCandlesOfOneThatStayed()
    {
        CryptoInterval minute = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1m];
        CandleTime start = new(8_000_640 - 8_000_640 % 1440);
        CandleTime end = start + 2u * 1440u;
        CryptoSymbol stays = Coin("STAY");
        CryptoSymbol returns = Coin("BACK");
        foreach (CryptoSymbol coin in new[] { stays, returns })
        {
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                CryptoCandleList list = coin.GetSymbolInterval(interval.IntervalPeriod).CandleList;
                uint depth = (uint)Math.Min(IndicatorWarmup.WarmupDepth(interval), 3000) * interval.Duration;
                CandleTime first = new((start.Minutes - depth) - (start.Minutes - depth) % interval.Duration);
                for (CandleTime time = first; time < end; time += interval.Duration)
                    list.TryAdd(time, Candle(time, 100m + time.Minutes % 37));
            }
            using CandleDatabase database = new(exchange);
            database.Open();
            CandleDatabase.SaveCandlesForSymbol(database.Connection, coin);
        }

        EmulatorClock clock = new() { UtcNow = end.ToDateTime() };
        GlobalData.Clock = clock;
        ReplayRunner.SymbolReplay staying = Replay(stays, start, end);
        ReplayRunner.SymbolReplay returning = Replay(returns, start, end);

        CandleTime leaveAt = start + 5u * 60u;
        CandleTime joinAt = start + 26u * 60u;
        for (CandleTime open = start; open < joinAt + 200u; open += 1u)
        {
            CandleTime close = open + 1u;
            clock.UtcNow = close.ToDateTime();
            staying.AdvanceTo(close);
            returning.AdvanceTo(close);
            if (close == leaveAt)
            {
                CoinParticipation.Release(returns);
                returning.Leave();
                Assert.IsFalse(returning.Active);
            }
            if (close == joinAt)
            {
                Assert.AreEqual(0, returns.GetSymbolInterval(CryptoIntervalPeriod.interval15m).CandleList.Count);
                using (EmulatorClock.Scoped(end.ToDateTime()))
                    returning.Join(open, close, end, minute);
                Assert.IsTrue(returning.Candles[CryptoIntervalPeriod.interval1m].ContainsKey(open), "The minute it joins on is analysed as well");
            }
            if (close >= joinAt && (close == joinAt || close.Minutes % 60 is 0 or 7))
                AssertSameCandles(stays, returns, close);
        }
        Assert.AreEqual(stays.Volume, returns.Volume);
    }


    /// <summary>
    /// The same coin twice again, but now the one that leaves is parked. When it comes back its candles are
    /// the same, and on every interval that did not miss too much its ZigZags are the same as well - also
    /// when a chunk ended in between, which prunes the memory and drops the candles ahead.
    /// </summary>
    [TestMethod]
    [DataRow(12u, 0u, DisplayName = "back within the chunk")]
    [DataRow(12u, 6u, DisplayName = "back in the next chunk")]
    [DataRow(60u, 0u, DisplayName = "back within the chunk, the short intervals start again")]
    [DataRow(60u, 40u, DisplayName = "back in the next chunk, the short intervals start again")]
    public async Task AParkedCoinGoesOnWhereItWas(uint awayHours, uint chunkEndAfterHours)
    {
        CryptoInterval minute = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1m];
        CandleTime start = new(8_000_640 - 8_000_640 % 1440);
        CandleTime end = start + 4u * 1440u;
        CryptoSymbol stays = Coin("STAY");
        CryptoSymbol returns = Coin("BACK");
        foreach (CryptoSymbol coin in new[] { stays, returns })
        {
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                CryptoCandleList list = coin.GetSymbolInterval(interval.IntervalPeriod).CandleList;
                uint depth = (uint)IndicatorWarmup.WarmupDepth(interval) * interval.Duration;
                CandleTime first = new((start.Minutes - depth) - (start.Minutes - depth) % interval.Duration);
                for (CandleTime time = first; time < end; time += interval.Duration)
                {
                    // Swings of different lengths, so every interval has pivots
                    double n = time.Minutes / (double)interval.Duration;
                    decimal price = Math.Round((decimal)(100 + 6 * Math.Sin(n / 5) + 9 * Math.Sin(n / 17) + 3 * Math.Sin(n / 2.3)), 2);
                    list.TryAdd(time, Candle(time, price));
                }
            }
            using CandleDatabase database = new(exchange);
            database.Open();
            CandleDatabase.SaveCandlesForSymbol(database.Connection, coin);
        }

        EmulatorClock clock = new() { UtcNow = end.ToDateTime() };
        GlobalData.Clock = clock;
        ReplayRunner.SymbolReplay staying = Replay(stays, start, end);
        ReplayRunner.SymbolReplay returning = Replay(returns, start, end);
        await CryptoScanner.Core.Trend.SymbolTrend.FeedAllZigZagsAsync(stays);
        await CryptoScanner.Core.Trend.SymbolTrend.FeedAllZigZagsAsync(returns);

        CoinParticipation participation = new(exchange, [stays, returns]);
        participation.AddAtStart(returns);
        CandleTime leaveAt = start + 5u * 60u;
        CandleTime joinAt = leaveAt + awayHours * 60u;
        for (CandleTime open = start; open < joinAt; open += 1u)
        {
            CandleTime close = open + 1u;
            clock.UtcNow = close.ToDateTime();
            staying.AdvanceTo(close);
            returning.AdvanceTo(close);
            if (close == leaveAt)
            {
                await CryptoScanner.Core.Trend.SymbolTrend.FeedAllZigZagsAsync(returns);
                Assert.IsNull(participation.Leave(returns, close));
                returning.Park();
            }
            if (chunkEndAfterHours > 0 && close == leaveAt + chunkEndAfterHours * 60u)
            {
                // What the replay does between two chunks
                await CryptoScanner.Core.Trend.SymbolTrend.FeedAllZigZagsAsync(stays);
                foreach (CryptoSymbol coin in new[] { stays, returns })
                    await CandleTools.CleanCandleDataAsync(coin, null, interval => Cutoff(close, interval));
                Dictionary<CryptoIntervalPeriod, CryptoCandleList> hourly = [];
                using (EmulatorClock.Scoped(end.ToDateTime()))
                    hourly[CoinParticipation.KeptInterval] = IndicatorWarmup.LoadReplayCandles(returns, close, end,
                        GlobalData.IntervalListPeriod[CoinParticipation.KeptInterval]);
                returning = new() { Symbol = returns, Candles = hourly, Active = false };
                returning.ResetCursors(close);
            }
            if (close == joinAt)
            {
                Assert.AreEqual(leaveAt, participation.ParkedSince(returns));
                using (EmulatorClock.Scoped(end.ToDateTime()))
                    returning.Join(open, close, end, minute, participation.ParkedSince(returns));
                participation.Join(returns);
                Assert.IsTrue(returning.Candles[CryptoIntervalPeriod.interval1m].ContainsKey(open), "The minute it joins on is analysed as well");
            }
        }

        AssertSameCandles(stays, returns, joinAt);
        await CryptoScanner.Core.Trend.SymbolTrend.FeedAllZigZagsAsync(stays);
        await CryptoScanner.Core.Trend.SymbolTrend.FeedAllZigZagsAsync(returns);
        int wentOn = 0, startedAgain = 0;
        foreach (CryptoInterval interval in GlobalData.IntervalList)
        {
            CryptoSymbolInterval expected = stays.GetSymbolInterval(interval.IntervalPeriod);
            CryptoSymbolInterval actual = returns.GetSymbolInterval(interval.IntervalPeriod);
            if (CoinParticipation.MissedTooMuch(interval, leaveAt, joinAt))
            {
                startedAgain++;
                continue;
            }
            foreach (var (key, zigZag) in expected.ZigZagIndicators)
            {
                Assert.AreEqual(Pivots(zigZag), Pivots(actual.ZigZagIndicators[key]), $"{interval.Name} {key}");
                Assert.AreEqual(zigZag.LastFedCandleTime, actual.ZigZagIndicators[key].LastFedCandleTime, interval.Name);
                wentOn++;
            }
        }
        Assert.IsTrue(wentOn > 0, "Nothing was compared");
        Assert.AreEqual(awayHours > 16, startedAgain > 0);
        Assert.IsNull(participation.ParkedSince(returns));
        Assert.AreEqual(1, participation.ReturnedCount);
        Assert.AreEqual(stays.Volume, returns.Volume);

        // And it goes on minute after minute
        for (CandleTime open = joinAt; open < joinAt + 130u; open += 1u)
        {
            clock.UtcNow = (open + 1u).ToDateTime();
            staying.AdvanceTo(open + 1u);
            returning.AdvanceTo(open + 1u);
        }
        AssertSameCandles(stays, returns, joinAt + 130u);
    }

    private static CandleTime Cutoff(CandleTime end, CryptoInterval interval)
    {
        uint cutoff = end.Minutes - (uint)IndicatorWarmup.WarmupDepth(interval) * interval.Duration;
        return new CandleTime(cutoff - cutoff % interval.Duration);
    }

    private static string Pivots(CryptoScanner.Core.Trend.ZigZagIndicator indicator)
        => string.Join(" ", indicator.ZigZagList.TakeLast(12).Select(z => $"{z.PointType}{z.Value}@{z.Candle.OpenTime.Minutes}"));


    [TestMethod]
    public void OnlySoManyCoinsStayParked()
    {
        CandleTime time = new(8_000_640);
        List<CryptoSymbol> coins = [];
        for (int i = 0; i <= CoinParticipation.MaxParkedCoins; i++)
            coins.Add(Coin($"C{i:000}"));
        CoinParticipation participation = new(exchange, coins);
        foreach (CryptoSymbol coin in coins)
        {
            coin.GetSymbolInterval(CryptoIntervalPeriod.interval15m).CandleList.Add(time, Candle(time, 100m));
            participation.AddAtStart(coin);
        }

        CryptoSymbol? released = null;
        foreach (CryptoSymbol coin in coins)
        {
            Assert.IsNull(released, "Only the last one is too many");
            released = participation.Leave(coin, time);
        }

        Assert.AreSame(coins[0], released, "The one that left first");
        Assert.AreEqual(CoinParticipation.MaxParkedCoins, participation.ParkedCount);
        Assert.IsNull(participation.ParkedSince(coins[0]));
        Assert.AreEqual(0, coins[0].GetSymbolInterval(CryptoIntervalPeriod.interval15m).CandleList.Count);
        Assert.AreEqual(1, coins[1].GetSymbolInterval(CryptoIntervalPeriod.interval15m).CandleList.Count, "A parked coin keeps its candles");
        Assert.IsTrue(coins[1].Data.LastCandleSkipped, "So the zones catch up when it comes back");
    }


    private static ReplayRunner.SymbolReplay Replay(CryptoSymbol symbol, CandleTime start, CandleTime end)
    {
        IndicatorWarmup.WarmupSymbol(symbol, start);
        Dictionary<CryptoIntervalPeriod, CryptoCandleList> candles = [];
        foreach (CryptoInterval interval in GlobalData.IntervalList)
            candles[interval.IntervalPeriod] = IndicatorWarmup.LoadReplayCandles(symbol, new CandleTime(start.Minutes - start.Minutes % interval.Duration), end, interval);
        ReplayRunner.SymbolReplay replay = new() { Symbol = symbol, Candles = candles, Active = true };
        replay.ResetCursors(start);
        return replay;
    }


    private static void AssertSameCandles(CryptoSymbol expected, CryptoSymbol actual, CandleTime close)
    {
        foreach (CryptoInterval interval in GlobalData.IntervalList)
        {
            CandleTime from = close - (uint)IndicatorWarmup.WarmupDepth(interval) * interval.Duration;
            List<uint> want = Times(expected, interval, from);
            List<uint> have = Times(actual, interval, from);
            CollectionAssert.AreEqual(want, have, $"{interval.Name} at {close.ToDateTime():yyyy-MM-dd HH:mm}");
            Assert.IsTrue(have.Count == 0 || have[^1] + interval.Duration <= close.Minutes, $"{interval.Name}: a candle that is still forming");
        }
    }

    private static List<uint> Times(CryptoSymbol symbol, CryptoInterval interval, CandleTime from)
        => [.. symbol.GetSymbolInterval(interval.IntervalPeriod).CandleList.Keys.Where(t => t >= from).Select(t => t.Minutes)];
}
