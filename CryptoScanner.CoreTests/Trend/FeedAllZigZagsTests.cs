using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.CoreTests.Trend;

/// <summary>
/// SymbolTrend.FeedAllZigZagsAsync (13-12-2026): the emulator feeds every ZigZag of every coin on fixed
/// moments, as the live scanner does through the market trend, so a quiet coin no longer loses the candles
/// that are pruned before its trend is asked for. Feeding in between may not change the trend a signal
/// reads afterwards, and may not touch the trend data itself.
/// </summary>
[TestClass]
public class FeedAllZigZagsTests : TestBase
{
    private static (CryptoSymbol symbol, CryptoSymbolInterval symbolInterval, List<CryptoCandle> candles) Prepare()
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
        LoadCandleDataFromDisk(symbolInterval.CandleList, Path.Combine(path, "Trend\\ETHUSDT\\ETHUSDT-1h.json"));
        List<CryptoCandle> candles = [.. symbolInterval.CandleList.Values];
        return (symbol, symbolInterval, candles);
    }


    [TestMethod]
    public async Task FeedingInBetweenLeavesTheTrendOfASignalTheSame()
    {
        (CryptoSymbol symbol, CryptoSymbolInterval symbolInterval, List<CryptoCandle> candles) = Prepare();
        Assert.IsTrue(candles.Count > 3000, $"expected the ETHUSDT history, got {candles.Count} candles");
        CryptoInterval interval = symbolInterval.Interval;
        var settings = GlobalData.Settings.Trend.Primary;
        var key = (settings.TrendType, settings.UseHighLow);

        // Straight: a signal after candle 700 builds the ZigZag (the emulator window of a cold build counts
        // back from that moment), and the next signal comes at the end of the history
        symbolInterval.CandleList.Clear();
        for (int i = 0; i < 700; i++)
            symbolInterval.CandleList.Add(candles[i].OpenTime, candles[i]);
        await TrendCalculator.CalculateBothAsync(symbol, interval, symbolInterval.CandleList,
            symbolInterval.TrendPrimary, symbolInterval.TrendBosPrimary, settings);
        for (int i = 700; i < candles.Count; i++)
            symbolInterval.CandleList.Add(candles[i].OpenTime, candles[i]);
        await TrendCalculator.CalculateBothAsync(symbol, interval, symbolInterval.CandleList,
            symbolInterval.TrendPrimary, symbolInterval.TrendBosPrimary, settings);
        string expectedState = symbolInterval.ZigZagIndicators[key].SaveState()
            ?? throw new AssertFailedException("no state");
        CryptoTrendIndicator expectedDow = symbolInterval.TrendPrimary.Trend;
        CryptoTrendIndicator expectedBos = symbolInterval.TrendBosPrimary.Trend;

        // Again, now with the feeds of the emulator in between: the first one at candle 700 builds it,
        // then two more before the signal at the end
        symbolInterval.CandleList.Clear();
        symbolInterval.ResetTrendData();
        int[] splits = [700, 1500, 2400, candles.Count];
        int at = 0;
        foreach (int to in splits)
        {
            for (int i = at; i < to; i++)
                symbolInterval.CandleList.Add(candles[i].OpenTime, candles[i]);
            at = to;
            if (to < candles.Count)
            {
                int fed = await SymbolTrend.FeedAllZigZagsAsync(symbol);
                Assert.IsTrue(fed >= 1, $"after candle {to}: nothing fed");
                Assert.AreEqual(candles[to - 1].OpenTime, symbolInterval.ZigZagIndicators[key].LastFedCandleTime,
                    $"after candle {to}: not fed up to the newest candle");
                // Only the ZigZag, never the trend data a strategy compares between two calculations
                Assert.IsNull(symbolInterval.TrendPrimary.Time, $"after candle {to}: the trend data was touched");
                Assert.IsNull(symbolInterval.TrendBosPrimary.Time, $"after candle {to}: the BOS trend data was touched");
            }
        }

        await TrendCalculator.CalculateBothAsync(symbol, interval, symbolInterval.CandleList,
            symbolInterval.TrendPrimary, symbolInterval.TrendBosPrimary, settings);
        Assert.AreEqual(expectedState, symbolInterval.ZigZagIndicators[key].SaveState(), "the ZigZag differs");
        Assert.AreEqual(expectedDow, symbolInterval.TrendPrimary.Trend, "the Dow trend differs");
        Assert.AreEqual(expectedBos, symbolInterval.TrendBosPrimary.Trend, "the BOS trend differs");

        // Both trend settings on the interval, nothing on an interval without candles
        Assert.IsTrue(symbolInterval.ZigZagIndicators.ContainsKey((GlobalData.Settings.Trend.Secondary.TrendType, GlobalData.Settings.Trend.Secondary.UseHighLow)),
            "the secondary ZigZag was not built");
        Assert.AreEqual(0, symbol.GetSymbolInterval(CryptoIntervalPeriod.interval4h).ZigZagIndicators.Count,
            "a ZigZag was built on an interval without candles");

        symbolInterval.CandleList.Clear();
        symbolInterval.ResetTrendData();
    }
}
