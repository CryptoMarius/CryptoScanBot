using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal.Indicators;

namespace CryptoScanner.CoreTests.Analyzer.Indicators;

/// <summary>
/// The Lux 5m value is only a column for the user (the live data grid); no strategy, filter or trader
/// rule reads it. The emulator has no live data grid and skips the calculation (04-12-2026, 24% of the
/// indicator time of run 2528). The live scanner keeps it, and nothing else a hub builds changes.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LuxSkippedInEmulatorTests
{
    private bool _savedEmulatorMode;

    [TestInitialize]
    public void Setup()
    {
        GlobalData.Settings ??= new SettingsBasic();
        _savedEmulatorMode = GlobalData.IsEmulatorMode;
    }

    [TestCleanup]
    public void Restore()
    {
        GlobalData.IsEmulatorMode = _savedEmulatorMode;
    }


    private static List<CryptoCandle> MakeCandles(int count)
    {
        var list = new List<CryptoCandle>(count);
        decimal prevClose = 100m;
        for (int i = 0; i < count; i++)
        {
            double mid = 100 + 10 * Math.Sin(i * 0.10) + 3 * Math.Sin(i * 0.37) + (i % 7) * 0.10;
            decimal close = Math.Round((decimal)mid, 2);
            list.Add(new CryptoCandle
            {
                TickDecimals = 2,
                OpenTime = new CandleTime((uint)(i * 5)),
                Open = prevClose,
                High = close + 0.50m + (i % 5) * 0.05m,
                Low = close - 0.50m - (i % 3) * 0.05m,
                Close = close,
                Volume = 1000m + (i % 13) * 50m,
            });
            prevClose = close;
        }
        return list;
    }

    private static CryptoData Feed(bool emulatorMode)
    {
        GlobalData.IsEmulatorMode = emulatorMode;
        var hub = new IntervalIndicatorHub();
        foreach (CryptoCandle candle in MakeCandles(300))
            hub.Add(candle);
        return hub.BuildCurrent();
    }


    [TestMethod]
    public void TheLiveScanner_KeepsTheLuxValue()
    {
        Assert.IsTrue(Feed(emulatorMode: false).Lux5mValue.HasValue);
    }


    [TestMethod]
    public void TheEmulator_LeavesTheLuxValueEmpty()
    {
        Assert.IsNull(Feed(emulatorMode: true).Lux5mValue);
    }


    [TestMethod]
    public void TheOtherIndicators_AreTheSameEitherWay()
    {
        CryptoData live = Feed(emulatorMode: false);
        CryptoData emulator = Feed(emulatorMode: true);

        Assert.AreEqual(live.Sma20, emulator.Sma20);
        Assert.AreEqual(live.Sma200, emulator.Sma200);
        Assert.AreEqual(live.BollingerBandsDeviation, emulator.BollingerBandsDeviation);
        Assert.AreEqual(live.Rsi, emulator.Rsi);
        Assert.AreEqual(live.StochOscillator, emulator.StochOscillator);
        Assert.AreEqual(live.StochSignal, emulator.StochSignal);
        Assert.AreEqual(live.MacdHistogram, emulator.MacdHistogram);
        Assert.AreEqual(live.PSar, emulator.PSar);
    }
}
