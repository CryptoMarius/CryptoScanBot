using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;
using CryptoScanner.Core.Zones;

namespace CryptoScanner.CoreTests.Zones;

/// <summary>
/// The chart of a finished position keeps its own candles, apart from the shared list of the symbol.
/// The ZigZag kept reading the shared list and stayed empty ("candles=0 points=0", 02-01-2027).
/// </summary>
[TestClass]
public class ChartWindowPivotsTests : TestBase
{
    private static TrendZigZagIndicatorList CreateIndicators()
    {
        TrendZigZagIndicatorList list = [];
        foreach (TrendType trendType in new[] { TrendType.Primary, TrendType.Secondary })
        {
            list[(trendType, false)] = new(trendType, false);
            list[(trendType, true)] = new(trendType, true);
        }
        return list;
    }

    [TestMethod]
    public async Task OwnCandlesGiveTheSamePivotsAndLeaveTheSymbolAlone()
    {
        InitTestSession();
        ZoneDlzTests.ConfigureSettingsForTest();
        using CryptoDatabase database = new();
        database.Open();

        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoInterval interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1h];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
        symbolInterval.CandleList.Clear();
        symbolInterval.Dlz.Reset();

        string path = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)
            ?? throw new Exception("Error assembly");
        CryptoCandleList own = [];
        LoadCandleDataFromDisk(own, Path.Combine(path, "Zones", "Data", "SOLUSDT-1h.json"));
        Assert.IsTrue(own.TryGetFirstAndLastKey(out CandleTime first, out CandleTime last));

        // The shared list is empty here, as for an interval the emulator did not load
        TrendZigZagIndicatorList window = CreateIndicators();
        ZoneDlz.CalculatePivotsForWindow(own, interval, first, last, window);
        Assert.IsNull(symbolInterval.Dlz.LastSwingHigh);
        Assert.IsNull(symbolInterval.Dlz.LastSwingLow);
        Assert.IsNull(symbolInterval.Dlz.TimeLastSwingPoint);

        foreach (var pair in own.GetSnapshot())
            symbolInterval.CandleList.TryAdd(pair.Key, pair.Value);
        TrendZigZagIndicatorList shared = CreateIndicators();
        await ZoneDlz.CalculatePivots(symbol, interval, first, last, shared);

        foreach (var key in shared.Keys)
        {
            Assert.IsTrue(window[key].ZigZagList.Count > 10, $"{key}: only {window[key].ZigZagList.Count} points");
            CollectionAssert.AreEqual(
                shared[key].ZigZagList.Select(z => (z.Candle.OpenTime, z.PointType, z.Value)).ToList(),
                window[key].ZigZagList.Select(z => (z.Candle.OpenTime, z.PointType, z.Value)).ToList(), $"{key}");
        }
    }
}
