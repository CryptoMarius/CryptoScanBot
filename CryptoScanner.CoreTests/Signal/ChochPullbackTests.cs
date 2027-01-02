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
/// The entry of choch.primary.pullback (30-12-2026): a close beyond the broken level, a pullback to that
/// level, and the first candle that closes beyond it again. The made up candles have the level on 100 and
/// the swing the move started from on 90; every short is the same row of candles mirrored around 100.
/// </summary>
[DoNotParallelize]
[TestClass]
public class ChochPullbackTests : TestBase
{
    private const int Window = 500;
    private const uint Start = 6000;

    private static decimal Side(decimal price, bool isLong) => isLong ? price : 200 - price;

    /// <summary>The index of the candle that gives the entry, or -1. The first candle is the swing itself.</summary>
    private static int Entry(bool isLong, decimal minimumBreak, int maxCandles, params (int Open, int High, int Low, int Close)[] path)
    {
        CryptoCandleList list = [];
        List<int> found = [];
        StructureTurn turn = new(100, Side(90, isLong), new CandleTime(Start));
        for (int i = 0; i < path.Length; i++)
        {
            var (open, high, low, close) = path[i];
            CryptoCandle candle = new()
            {
                TickDecimals = 2,
                OpenTime = new CandleTime(Start + (uint)i * 60),
                Open = Side(open, isLong),
                High = isLong ? high : Side(low, false),
                Low = isLong ? low : Side(high, false),
                Close = Side(close, isLong),
            };
            list.Add(candle.OpenTime, candle);
            if (i > 0 && ChochPullback.IsEntry(list, candle, 60, turn, isLong, minimumBreak, maxCandles, out _))
                found.Add(i);
        }
        Assert.IsTrue(found.Count <= 1, $"more than one entry: {string.Join(", ", found)}");
        return found.Count == 0 ? -1 : found[0];
    }

    private static readonly (int, int, int, int)[] Rise = [(92, 93, 90, 91), (91, 98, 91, 97)];

    private static void Both(int expected, decimal minimumBreak, int maxCandles, params (int, int, int, int)[] path)
    {
        Assert.AreEqual(expected, Entry(true, minimumBreak, maxCandles, [.. Rise, .. path]), "long");
        Assert.AreEqual(expected, Entry(false, minimumBreak, maxCandles, [.. Rise, .. path]), "short");
    }

    [TestMethod]
    public void TheEntryIsTheFirstCloseBackBeyondTheLevelAfterThePullback()
        => Both(5, 0, 20, (97, 106, 97, 105), (105, 107, 102, 103), (103, 104, 97, 98), (98, 103, 98, 102), (102, 104, 99, 103));

    [TestMethod]
    public void ThePullbackCandleItselfCanBeTheEntry()
        => Both(4, 0, 20, (97, 106, 97, 105), (105, 107, 102, 103), (101, 105, 99, 104));

    [TestMethod]
    public void AWickBeyondTheLevelIsNoChangeOfCharacter()
        => Both(-1, 0, 20, (97, 106, 97, 99), (99, 100, 96, 98), (98, 99, 97, 99));

    [TestMethod]
    public void TheCandleThatBreaksTheLevelIsNotTheEntry()
        => Both(-1, 0, 20, (97, 106, 97, 105));

    [TestMethod]
    public void WithoutAPullbackThereIsNoEntry()
        => Both(-1, 0, 20, (97, 106, 97, 105), (105, 109, 101, 108), (108, 114, 107, 113));

    [TestMethod]
    public void ACandleAgainstTheTradeIsNoEntry()
        => Both(5, 0, 20, (97, 106, 97, 105), (105, 107, 102, 103), (103, 104, 99, 101), (101, 104, 101, 103));

    [TestMethod]
    public void ACloseBeyondTheSwingEndsIt()
        => Both(-1, 0, 20, (97, 106, 97, 105), (105, 105, 88, 89), (89, 104, 89, 103));

    [TestMethod]
    public void AWickBeyondTheSwingDoesNotEndIt()
        => Both(4, 0, 20, (97, 106, 97, 105), (105, 105, 88, 91), (91, 104, 91, 103));

    [TestMethod]
    [DataRow(3, 5)]
    [DataRow(2, -1)]
    public void ThePullbackHasToComeInTime(int maxCandles, int expected)
        => Both(expected, 0, maxCandles, (97, 106, 97, 105), (105, 107, 102, 103), (103, 104, 97, 98), (98, 103, 98, 102));

    [TestMethod]
    [DataRow(5, 4)]
    [DataRow(6, -1)]
    public void TheCloseHasToBeFarEnoughBeyondTheLevel(int minimumBreak, int expected)
        => Both(expected, minimumBreak, 20, (97, 106, 97, 105), (105, 107, 102, 103), (101, 104, 99, 103));


    [TestMethod]
    public void WithoutTheSwingInTheWindowThereIsNoEntry()
    {
        CryptoCandleList list = [];
        CryptoCandle Candle(uint index, decimal open, decimal high, decimal low, decimal close)
            => new() { TickDecimals = 2, OpenTime = new CandleTime(Start + index * 60), Open = open, High = high, Low = low, Close = close };
        foreach (CryptoCandle candle in new[] { Candle(0, 92, 93, 90, 91), Candle(1, 97, 106, 97, 105), Candle(2, 105, 107, 102, 103), Candle(3, 101, 105, 99, 104) })
            list.Add(candle.OpenTime, candle);
        StructureTurn turn = new(100, 90, new CandleTime(Start));
        CryptoCandle last = list[new CandleTime(Start + 180)];

        Assert.IsTrue(ChochPullback.IsEntry(list, last, 60, turn, true, 0, 20, out _));
        list.Remove(new CandleTime(Start));
        Assert.IsFalse(ChochPullback.IsEntry(list, last, 60, turn, true, 0, 20, out _));
    }


    /// <summary>
    /// The strategy itself on the ETHUSDT 1h history with the window of the live scanner. Every signal is
    /// looked up again in the candles, written apart from the strategy.
    /// </summary>
    [TestMethod]
    public async Task RealCandles_EverySignalIsAPullbackToTheLevel()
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
        LoadCandleDataFromDisk(symbolInterval.CandleList, Path.Combine(AppContext.BaseDirectory, "Trend", "ETHUSDT", "ETHUSDT-1h.json"));
        List<CryptoCandle> candles = [.. symbolInterval.CandleList.Values];
        symbolInterval.CandleList.Clear();

        SettingsZigZag settings = GlobalData.Settings.Trend.Primary;
        int longs = 0, shorts = 0, beforeTheTrend = 0;
        HashSet<(CryptoTradeSide, CandleTime)> moves = [];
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
            await TrendCalculator.CalculateBothAsync(symbol, symbolInterval.Interval, symbolInterval.CandleList,
                symbolInterval.TrendPrimary, symbolInterval.TrendBosPrimary, settings);

            foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
            {
                bool isLong = side == CryptoTradeSide.Long;
                MyData last = new() { Candle = candle, CandleData = new CryptoData() };
                SignalCreateBase signal = isLong
                    ? new SignalChochPrimaryPullbackLong { Symbol = symbol, Interval = symbolInterval.Interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = "choch.primary.pullback", CandleLast = last }
                    : new SignalChochPrimaryPullbackShort { Symbol = symbol, Interval = symbolInterval.Interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = "choch.primary.pullback", CandleLast = last };
                if (!signal.IsSignal())
                    continue;

                StructureTurn turn = (isLong ? symbolInterval.TrendBosPrimary.TurnUp : symbolInterval.TrendBosPrimary.TurnDown)!;
                string text = $"{side} {candle.OpenTime.ToDateTime():dd-MM-yyyy HH:mm} level {turn.Level}";
                int sign = isLong ? 1 : -1;
                int origin = candles.FindIndex(c => c.OpenTime == turn.OriginTime);
                int broke = candles.FindIndex(origin + 1, c => (c.Close - turn.Level) * sign > 0);
                Assert.IsTrue(broke > origin && broke < i, $"{text}: no earlier close beyond the level");
                Assert.IsTrue(i - broke <= ChochPlugin.Settings.PullbackMaxCandles, $"{text}: {i - broke} candles after the break");
                Assert.IsTrue(candles.Skip(broke + 1).Take(i - broke).Any(c => isLong ? c.Low <= turn.Level : c.High >= turn.Level), $"{text}: no pullback");
                Assert.IsTrue((candle.Close - turn.Level) * sign > 0 && (candle.Close - candle.Open) * sign > 0, $"{text}: wrong entry candle");
                Assert.IsFalse(candles.Skip(origin + 1).Take(i - origin).Any(c => (c.Close - turn.Origin) * sign < 0), $"{text}: the swing did not hold");
                Assert.AreEqual(turn.Origin, isLong ? candles[origin].Low : candles[origin].High, $"{text}: the swing is not the one of its candle");
                Assert.IsTrue(moves.Add((side, turn.OriginTime)), $"{text}: second entry on the same change of character");
                Assert.IsNull(signal.OverrideSignalPrice, text);
                Assert.IsFalse(signal.GiveUpStrategy(null!), $"{text}: given up on its own candle");

                if (isLong)
                    longs++;
                else
                    shorts++;
                if (symbolInterval.TrendBosPrimary.Trend != (isLong ? CryptoTrendIndicator.Bullish : CryptoTrendIndicator.Bearish))
                    beforeTheTrend++;
            }
        }
        Console.WriteLine($"{longs} long, {shorts} short signals, {beforeTheTrend} of them before the trend itself had turned");
        Assert.IsTrue(longs > 5 && shorts > 5, $"{longs} long and {shorts} short signals");
    }
}
