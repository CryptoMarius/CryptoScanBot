using CryptoScanner.Analyzers.Choch;
using CryptoScanner.Analyzers.Choch.Signal;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.CoreTests.Signal;

/// <summary>
/// The choch strategies may only fire on a change of character that just happened. Until 30-12-2026 four
/// out of five live signals belonged to an older event, often hundreds of candles ago: the scanner keeps
/// 500 candles, and every time the oldest pivot dropped out another old event could become "the last one",
/// which the strategy took for a new one. Replayed here on the ETHUSDT 1h history the way the live scanner
/// runs it: candle by candle, with the oldest candle and its pivots removed each time.
/// </summary>
[DoNotParallelize]
[TestClass]
public class ChochFreshEventTests : TestBase
{
    private const int Window = 500;
    private const int MaxAge = 5;

    private sealed record Fired(string Strategy, CryptoTradeSide Side, CandleTime Candle, CandleTime Event, int EventAge, int PivotAge, bool FirstPullback, decimal Break);

    private static SignalCreateBase Create(string strategy, CryptoTradeSide side, CryptoSymbol symbol,
        CryptoSymbolInterval symbolInterval, CryptoCandle candle)
    {
        CryptoInterval interval = symbolInterval.Interval;
        MyData last = new() { Candle = candle, CandleData = new CryptoData() };
        return (strategy, side) switch
        {
            ("choch.primary", CryptoTradeSide.Long) => new SignalChochPrimaryLong { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = strategy, CandleLast = last },
            ("choch.primary", _) => new SignalChochPrimaryShort { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = strategy, CandleLast = last },
            ("choch.secondary", CryptoTradeSide.Long) => new SignalChochSecondaryLong { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = strategy, CandleLast = last },
            ("choch.secondary", _) => new SignalChochSecondaryShort { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = strategy, CandleLast = last },
            ("choch.primary.pullback", CryptoTradeSide.Long) => new SignalChochPrimaryPullbackLong { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = strategy, CandleLast = last },
            ("choch.primary.pullback", _) => new SignalChochPrimaryPullbackShort { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = strategy, CandleLast = last },
            ("choch.secondary.pullback", CryptoTradeSide.Long) => new SignalChochSecondaryPullbackLong { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = strategy, CandleLast = last },
            _ => new SignalChochSecondaryPullbackShort { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = strategy, CandleLast = last },
        };
    }

    /// <summary>All signals of one strategy on the ETHUSDT 1h history, with the live window of 500 candles.</summary>
    private static async Task<List<Fired>> ReplayAsync(string strategy)
    {
        InitTestSession();
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        foreach (CryptoSymbolInterval other in symbol.Data.SymbolIntervalList)
        {
            other.CandleList.Clear();
            other.ResetTrendData();
        }

        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1h);
        string path = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)
            ?? throw new Exception("Error assembly");
        LoadCandleDataFromDisk(symbolInterval.CandleList, Path.Combine(path, "Trend", "ETHUSDT", "ETHUSDT-1h.json"));
        List<CryptoCandle> candles = [.. symbolInterval.CandleList.Values];
        Assert.IsTrue(candles.Count > 3000, $"expected the ETHUSDT history, got {candles.Count} candles");
        symbolInterval.CandleList.Clear();

        bool primary = strategy.StartsWith("choch.primary");
        SettingsZigZag settings = primary ? GlobalData.Settings.Trend.Primary : GlobalData.Settings.Trend.Secondary;
        CryptoTrendData dow = primary ? symbolInterval.TrendPrimary : symbolInterval.TrendSecondary;
        CryptoTrendData bos = primary ? symbolInterval.TrendBosPrimary : symbolInterval.TrendBosSecondary;
        uint duration = symbolInterval.Interval.Duration;

        List<Fired> result = [];
        for (int i = 0; i < candles.Count; i++)
        {
            CryptoCandle candle = candles[i];
            symbolInterval.CandleList.Add(candle.OpenTime, candle);
            if (i < Window)
                continue;
            CandleTime cutoff = candles[i - Window].OpenTime;
            symbolInterval.CandleList.RemoveBefore(cutoff);
            foreach (ZigZagIndicator indicator in symbolInterval.ZigZagIndicators.Values)
                indicator.TrimBefore(cutoff);
            await TrendCalculator.CalculateBothAsync(symbol, symbolInterval.Interval, symbolInterval.CandleList, dow, bos, settings);

            foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
            {
                if (!Create(strategy, side, symbol, symbolInterval, candle).IsSignal())
                    continue;
                CandleTime at = bos.LastFiredStructureEventTimes[strategy];
                int pivotAge = (int)((candle.OpenTime.Minutes - bos.LastPivotTime!.Value.Minutes) / duration);
                // The pivot before the pullback has to be the swing of the CHoCH, or of the BOS that confirms it
                CandleTime turn = ChochPlugin.Settings.RequireBosConfirmation ? bos.FirstBosAfterLastChoCh()!.Time : at;
                bool first = bos.PrevPivotTime <= turn;
                result.Add(new Fired(strategy, side, candle.OpenTime, at, (int)((candle.OpenTime.Minutes - at.Minutes) / duration), pivotAge, first, bos.LastChoCh()!.BreakPercentage));
            }
        }
        return result;
    }

    private static string Text(IEnumerable<Fired> list)
        => string.Join("; ", list.Take(5).Select(f => $"{f.Side} {f.Candle.ToDateTime():dd-MM-yyyy HH:mm} event {f.EventAge} candles old"));


    [TestMethod]
    [DataRow("choch.primary")]
    [DataRow("choch.secondary")]
    public async Task Direct_FiresOnlyOnAnEventThatJustHappened(string strategy)
    {
        List<Fired> fired = await ReplayAsync(strategy);
        List<Fired> old = [.. fired.Where(f => f.EventAge > MaxAge)];
        Console.WriteLine($"{strategy}: {fired.Count} signals, {old.Count} on an old event");

        Assert.IsTrue(fired.Any(f => f.Side == CryptoTradeSide.Long) && fired.Any(f => f.Side == CryptoTradeSide.Short), "both sides have to fire");
        Assert.AreEqual(0, old.Count, $"{old.Count} of {fired.Count} signals on an old event: {Text(old)}");
    }

    [TestMethod]
    [DataRow("choch.secondary.pullback", false)]
    [DataRow("choch.secondary.pullback", true)]
    public async Task Pullback_FiresOnlyOnTheFirstPullbackThatJustEnded(string strategy, bool requireBos)
    {
        List<Fired> fired;
        bool before = ChochPlugin.Settings.RequireBosConfirmation;
        try
        {
            ChochPlugin.Settings.RequireBosConfirmation = requireBos;
            fired = await ReplayAsync(strategy);
        }
        finally
        {
            ChochPlugin.Settings.RequireBosConfirmation = before;
        }
        List<Fired> old = [.. fired.Where(f => f.PivotAge > MaxAge)];
        Console.WriteLine($"{strategy}: {fired.Count} signals, {old.Count} on an old pullback");

        // choch.primary.pullback has its own rule since 30-12-2026, see ChochPullbackTests
        Assert.IsTrue(fired.Count > 0, "no signals at all");
        Assert.AreEqual(0, old.Count, $"{old.Count} of {fired.Count} signals on an old pullback pivot: {Text(old)}");
        List<Fired> later = [.. fired.Where(f => !f.FirstPullback)];
        Assert.AreEqual(0, later.Count, $"{later.Count} of {fired.Count} signals on a later pullback: {Text(later)}");
    }

    /// <summary>
    /// The minimum break only holds signals back: what fires is far enough beyond the level, and every
    /// signal of before that was far enough is still there, on the same candle.
    /// </summary>
    [TestMethod]
    [DataRow("choch.primary")]
    [DataRow("choch.secondary")]
    public async Task MinimumBreak_OnlyLeavesOutTheSmallBreaks(string strategy)
    {
        const decimal minimum = 1m;
        List<Fired> all = await ReplayAsync(strategy);
        List<Fired> fired;
        decimal before = ChochPlugin.Settings.MinimumBreakPercentage;
        try
        {
            ChochPlugin.Settings.MinimumBreakPercentage = minimum;
            fired = await ReplayAsync(strategy);
        }
        finally
        {
            ChochPlugin.Settings.MinimumBreakPercentage = before;
        }
        Console.WriteLine($"{strategy}: {all.Count} signals, {fired.Count} with a break of {minimum}% or more");

        Assert.IsTrue(all.Any(f => f.Break < minimum), "the history has no small break to leave out");
        Assert.IsTrue(fired.Any(f => f.Side == CryptoTradeSide.Long) && fired.Any(f => f.Side == CryptoTradeSide.Short), "both sides have to fire");
        Assert.AreEqual(0, fired.Count(f => f.Break < minimum), Text(fired.Where(f => f.Break < minimum)));
        List<Fired> lost = [.. all.Where(f => f.Break >= minimum && !fired.Any(g => g.Side == f.Side && g.Candle == f.Candle))];
        Assert.AreEqual(0, lost.Count, $"{lost.Count} large breaks lost: {Text(lost)}");
    }

    [TestMethod]
    [DataRow("choch.primary")]
    [DataRow("choch.secondary")]
    [DataRow("choch.secondary.pullback")]
    public async Task NeverFiresOnAnEventOlderThanTheLastOneFired(string strategy)
    {
        List<Fired> fired = await ReplayAsync(strategy);
        for (int i = 1; i < fired.Count; i++)
            Assert.IsTrue(fired[i].Event > fired[i - 1].Event,
                $"signal {i} of {fired.Count}: {Text([fired[i]])} came after a signal on a later event");
    }
}
