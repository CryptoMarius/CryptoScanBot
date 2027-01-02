using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Trend;

using System.Text.Json;

namespace CryptoScanner.CoreTests.Trend;

/// <summary>
/// The short filter "no short just above a support" (open point 46,
/// SettingsEntryConditions.SkipShortAboveSupport). The levels it reads have to be the levels of the
/// measurement it comes from (levels_at() in CryptoScanBot.tools, studies/sr-flip), and the filter
/// has to decide on exactly those levels. Since 31-12-2026 the filter works with the zones of the chart
/// (SupportResistanceZones), the first two tests only guard the levels of the measurement.
/// </summary>
[DoNotParallelize]
[TestClass]
public class SupportResistanceShortFilterTests : TestBase
{
    private sealed record ExpectedLevels(int index, double atr, List<double> levels);

    // The measurement uses simple fractal pivots; the scanner uses its ZigZag (28-09-2026)
    private static readonly SupportResistance.Parameters Fractal = SupportResistance.Default with { PivotSource = SupportResistancePivots.Fractal };

    private static string DataPath(string file)
        => Path.Combine(Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!, "Zones", "Data", file);


    [TestMethod]
    public void TheLevelsAreThoseOfTheMeasurement()
    {
        InitTestSession();
        CryptoCandleList list = [];
        LoadCandleDataFromDisk(list, DataPath("SOLUSDT-1h.json"));
        List<CryptoCandle> candles = [.. list.Values];
        var expected = JsonSerializer.Deserialize<List<ExpectedLevels>>(File.ReadAllText(DataPath("SOLUSDT-1h-sr-levels.json")))!;

        foreach (var e in expected)
        {
            var levels = SupportResistance.CurrentLevels(candles.GetRange(0, e.index + 1), out double atr, Fractal);
            Assert.AreEqual(e.atr, atr, 1e-9 * e.atr, $"ATR at candle {e.index}");
            CollectionAssert.AreEqual(e.levels.Select(x => Math.Round(x, 8)).ToList(),
                levels.Select(l => Math.Round(l.Price, 8)).ToList(), $"levels at candle {e.index}");
        }
    }


    private static CryptoCandle Candle(int index, double open, double high, double low, double close)
        => new()
        {
            TickDecimals = 4,
            OpenTime = new CandleTime((uint)(10_000 + index * 60)),
            Open = (decimal)open,
            High = (decimal)high,
            Low = (decimal)low,
            Close = (decimal)close,
            Volume = 1,
        };


    [TestMethod]
    public void TheRoomIsMeasuredToTheNearestSupportUnderThePrice()
    {
        // Two clear bottoms at 100 (one candle each with a unique low), then price at 106
        List<CryptoCandle> candles = [];
        int i = 0;
        for (int k = 0; k < 20; k++)
            candles.Add(Candle(i++, 105, 105.5, 104.5, 105));
        candles.Add(Candle(i++, 101, 101.5, 100, 101));
        for (int k = 0; k < 10; k++)
            candles.Add(Candle(i++, 105, 105.5, 104.5, 105));
        candles.Add(Candle(i++, 101, 101.5, 100.05, 101));
        for (int k = 0; k < 10; k++)
            candles.Add(Candle(i++, 106, 106.5, 105.5, 106));

        double? room = SupportResistance.RoomToNextLevel(candles, 106, CryptoTradeSide.Short, out double level, Fractal);
        Assert.IsNotNull(room, "the double bottom is a support");
        Assert.AreEqual(100.025, level, 1e-9);
        Assert.IsTrue(room > 1, $"six points above the support is more than an ATR, got {room}");

        room = SupportResistance.RoomToNextLevel(candles, 100.3, CryptoTradeSide.Short, out _, Fractal);
        Assert.IsTrue(room < 0.5, $"just above the support, got {room}");

        room = SupportResistance.RoomToNextLevel(candles, 99, CryptoTradeSide.Short, out _, Fractal);
        Assert.IsNull(room, "under the support there is no support in the way of a short");
    }


    [TestMethod]
    public void TheRoomRunsFromTheTopOfTheZone()
    {
        List<SupportResistanceZone> zones = [new(98, 100, 99, 3, 0, true), new(90, 91, 90.5, 2, 0, true), new(110, 111, 110.5, 2, 0)];

        Assert.AreEqual(1.5, SupportResistanceZones.RoomAboveSupport(zones, 2, 103, out SupportResistanceZone support)!.Value, 1e-9);
        Assert.AreEqual(zones[0], support, "the nearest one");
        Assert.AreEqual(0, SupportResistanceZones.RoomAboveSupport(zones, 2, 99.5, out _)!.Value, "inside the zone");
        Assert.AreEqual(3.75, SupportResistanceZones.RoomAboveSupport(zones, 2, 98.5, out support)!.Value, 1e-9);
        Assert.AreEqual(zones[1], support, "in the lower half the zone is resistance, the next one is the support");
        Assert.IsNull(SupportResistanceZones.RoomAboveSupport(zones, 2, 89, out _), "nothing under the price");
        Assert.IsNull(SupportResistanceZones.RoomAboveSupport(zones, double.NaN, 103, out _), "no ATR yet");
    }


    /// <summary>Opens the protected check of SignalCreateBase for the test.</summary>
    private sealed class Probe : SignalCreateBase
    {
        public bool RoomAboveSupport(decimal minimum) => CheckRoomAboveSupport(minimum);
    }


    [TestMethod]
    public void TheFilterDecidesOnTheZonesOfTheChart()
    {
        InitTestSession();
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoInterval hour = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1h];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(hour.IntervalPeriod);
        LoadCandleDataFromDisk(symbolInterval.CandleList, DataPath("SOLUSDT-1h.json"));
        List<CryptoCandle> candles = [.. symbolInterval.CandleList.Values];

        int skipped = 0, allowed = 0;
        for (int k = 600; k < candles.Count; k += 37)
        {
            var probe = new Probe
            {
                Symbol = symbol,
                Interval = hour,
                SymbolInterval = symbolInterval,
                SignalSide = CryptoTradeSide.Short,
                SignalStrategy = "test",
                CandleLast = new MyData { Candle = candles[k], CandleData = new CryptoData() },
            };

            // The same window the filter takes: the last 500 closed 1h candles
            int from = Math.Max(0, k - CandleTools.CandleCountFetch + 1);
            List<CryptoCandle> window = candles.GetRange(from, k - from + 1);
            double close = (double)candles[k].Close;
            double atr = SupportResistance.LastAtr(window);
            double? room = null;
            foreach ((SupportResistanceZone zone, _) in SupportResistanceZones.Find(window))
            {
                if (zone.IsSupport)
                    room = Math.Min(room ?? double.MaxValue, Math.Max(0, close - zone.High) / atr);
            }
            bool expected = room == null || room.Value >= 0.5;

            bool actual = probe.RoomAboveSupport(0.5m);
            Assert.AreEqual(expected, actual, $"candle {k}: room {room}, {probe.ExtraText}");
            if (actual)
                allowed++;
            else
                skipped++;
        }
        Assert.IsTrue(skipped > 0 && allowed > 0, $"both outcomes occur (skipped {skipped}, allowed {allowed})");
    }


    /// <summary>
    /// A short just above a support is DROPPED (GiveUp), not postponed (AllowStepIn). As a "not yet"
    /// the trader opened it later, after the price fell through the support - emulator runs 1741/1742
    /// (29-09-2026) went from +680 to +564 and +39 that way.
    /// </summary>
    [TestMethod]
    public void AShortJustAboveASupportIsDroppedNotPostponed()
    {
        InitTestSession();
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoInterval hour = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1h];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(hour.IntervalPeriod);
        LoadCandleDataFromDisk(symbolInterval.CandleList, DataPath("SOLUSDT-1h.json"));
        List<CryptoCandle> candles = [.. symbolInterval.CandleList.Values];

        var settings = GlobalData.Settings.Trading.EntryConditions;
        bool savedSkip = settings.SkipShortAboveSupport;
        decimal savedRoom = settings.SupportMinimumRoomAtr;
        int savedRemove = GlobalData.Settings.Trading.EntryRemoveTime;
        try
        {
            settings.SkipShortAboveSupport = true;
            settings.SupportMinimumRoomAtr = 0.5m;
            GlobalData.Settings.Trading.EntryRemoveTime = 1000;

            int dropped = 0;
            for (int k = 600; k < candles.Count; k += 37)
            {
                var signal = new CryptoSignal
                {
                    Exchange = symbol.Exchange,
                    ExchangeId = symbol.ExchangeId,
                    Symbol = symbol,
                    SymbolId = symbol.Id,
                    Interval = hour,
                    IntervalId = hour.Id,
                    Candle = null,
                    Side = CryptoTradeSide.Short,
                    Strategy = "test",
                    OpenDate = candles[k].OpenTime.ToDateTime(),
                    SignalPrice = candles[k].Close,
                };
                var algorithm = new Probe
                {
                    Symbol = symbol,
                    Interval = hour,
                    SymbolInterval = symbolInterval,
                    SignalSide = CryptoTradeSide.Short,
                    SignalStrategy = "test",
                    CandleLast = new MyData { Candle = candles[k], CandleData = new CryptoData() },
                };
                bool tooClose = !new Probe
                {
                    Symbol = symbol, Interval = hour, SymbolInterval = symbolInterval, SignalSide = CryptoTradeSide.Short,
                    SignalStrategy = "test", CandleLast = new MyData { Candle = candles[k], CandleData = new CryptoData() },
                }.RoomAboveSupport(0.5m);

                Assert.AreEqual(tooClose, algorithm.GiveUp(signal), $"candle {k}: GiveUp follows the filter ({algorithm.ExtraText})");
                if (tooClose)
                {
                    dropped++;
                    Assert.IsTrue(algorithm.ExtraText.StartsWith("short just above the 1h support"), algorithm.ExtraText);
                }
            }
            Assert.IsTrue(dropped > 0, "some shorts were dropped");
        }
        finally
        {
            settings.SkipShortAboveSupport = savedSkip;
            settings.SupportMinimumRoomAtr = savedRoom;
            GlobalData.Settings.Trading.EntryRemoveTime = savedRemove;
        }
    }
}
