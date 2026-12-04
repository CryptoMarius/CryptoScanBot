using CryptoScanner.Analyzers.TrendBreak;
using CryptoScanner.Analyzers.TrendBreak.Signal;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal;

using Exchange = CryptoScanner.Core.Model.CryptoExchange;

namespace CryptoScanner.CoreTests.Signal;

/// <summary>
/// Trend breakout: a close beyond the highest high / lowest low of the previous candles on the side
/// of the trend EMA, stop in ATR, take profit in R, a step filter and the trade the strategy follows
/// itself. The calculator is tested on candles worked out by hand (breakout window 3, EMA 14, the
/// fixed ATR 14); the signal on values written into the plugin slot.
/// </summary>
[DoNotParallelize]
[TestClass]
public class TrendBreakTests : TestBase
{
    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        ApplyDefaults(TrendBreakPlugin.Settings);
    }

    [TestCleanup]
    public void Restore() => ApplyDefaults(TrendBreakPlugin.Settings);

    private static void ApplyDefaults(TrendBreakSettings settings)
    {
        TrendBreakSettings fresh = new();
        settings.BreakoutCandles = fresh.BreakoutCandles;
        settings.TrendEmaLength = fresh.TrendEmaLength;
        settings.StepFilter = fresh.StepFilter;
        settings.MinimumAdx = fresh.MinimumAdx;
        settings.MinimumEmaDistanceAtr = fresh.MinimumEmaDistanceAtr;
        settings.VolumeMultiple = fresh.VolumeMultiple;
        settings.StopLossAtr = fresh.StopLossAtr;
        settings.TakeProfitR = fresh.TakeProfitR;
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The calculator
    // ═══════════════════════════════════════════════════════════════════════

    private static readonly DateTime Start = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Feed(TrendBreakCalculator calculator)
    {
        private int _index;

        public TrendBreakCalculator.Value Add(decimal high, decimal low, decimal close, decimal volume = 1m)
            => calculator.Add(Start.AddHours(4 * _index++), close, high, low, close, volume);
    }

    /// <summary>
    /// Window 3, EMA 14, stop 2 ATR, take profit 2R. Fourteen flat candles (high 101, low 99, close
    /// 100): true range 2, so ATR(14) = 2 and EMA(14) = 100 on the fourteenth candle.
    /// </summary>
    private static Feed MakeFlatFeed(bool stepFilter = true, double minimumAdx = 0, double minimumEmaDistanceAtr = 0,
        double volumeMultiple = 0)
    {
        var feed = new Feed(new TrendBreakCalculator(3, 14, 2.0, 2.0, stepFilter, minimumAdx, minimumEmaDistanceAtr, volumeMultiple));
        for (int i = 0; i < 14; i++)
        {
            var value = feed.Add(101m, 99m, 100m);
            if (i < 13)
                Assert.IsFalse(value.HasValue, $"candle {i}: the EMA 14 and ATR 14 are not ready yet");
            else
            {
                Assert.IsTrue(value.HasValue);
                Assert.AreEqual(100.0, value.Ema, 1e-9);
                Assert.AreEqual(2.0, value.Atr, 1e-9);
                Assert.AreEqual(0, value.Signal, "a close of 100 is no breakout of 101");
            }
        }
        return feed;
    }

    // The breakout candle after the flat start: high 103.5, low 100, close 103.
    // True range 3.5, ATR = 2 + (3.5 - 2) / 14; EMA = 100 + (103 - 100) * 2 / 15 = 100.4.
    private const double BreakoutAtr = 2.0 + 1.5 / 14.0;


    [TestMethod]
    public void ACloseAboveTheHighestHighAndAboveTheEma_IsALong_WithStopAndTakeProfitInPercent()
    {
        var feed = MakeFlatFeed();
        var value = feed.Add(103.5m, 100m, 103m);

        Assert.AreEqual(1, value.Signal, value.Reason);
        Assert.AreEqual(101.0, value.Upper, 1e-9, "the highest high of the previous three candles");
        Assert.AreEqual(100.4, value.Ema, 1e-9);
        Assert.AreEqual(BreakoutAtr, value.Atr, 1e-9);

        double stopPercentage = 100.0 * 2.0 * BreakoutAtr / 103.0;
        Assert.AreEqual(stopPercentage, (double)value.StopLossPercentage, 1e-9);
        Assert.AreEqual(2.0 * stopPercentage, (double)value.TakeProfitPercentage, 1e-9);
        Assert.IsTrue(value.Trade.Open);
        Assert.AreEqual(103.0 - 2.0 * BreakoutAtr, value.Trade.Stop, 1e-9);
        Assert.AreEqual(103.0 + 4.0 * BreakoutAtr, value.Trade.Target, 1e-9);
    }


    [TestMethod]
    public void ACloseBelowTheLowestLowAndBelowTheEma_IsAShort()
    {
        var feed = MakeFlatFeed();
        var value = feed.Add(100m, 96.5m, 97m);

        Assert.AreEqual(-1, value.Signal, value.Reason);
        Assert.AreEqual(99.0, value.Lower, 1e-9);
        Assert.IsTrue(value.Trade.Stop > 97.0, "the stop of a short lies above the entry");
        Assert.IsTrue(value.Trade.Target < 97.0);
    }


    [TestMethod]
    public void WhileTheTradeOfTheStrategyRuns_ANewBreakoutIsNoSignal()
    {
        var feed = MakeFlatFeed();
        Assert.AreEqual(1, feed.Add(103.5m, 100m, 103m).Signal);

        // Stop ~98.79, target ~111.43: neither is touched.
        var value = feed.Add(104.5m, 102.5m, 104m);
        Assert.AreEqual(0, value.Signal);
        Assert.AreEqual(TrendBreakCalculator.ReasonTradeRunning, value.Reason);
    }


    [TestMethod]
    public void OnTheCandleThatHitsTheTakeProfit_ANewSignalMayCome()
    {
        var feed = MakeFlatFeed();
        Assert.AreEqual(1, feed.Add(103.5m, 100m, 103m).Signal);

        // High 112 touches the target ~111.43; the close of 111.9 is also a new breakout.
        var value = feed.Add(112m, 104m, 111.9m);
        Assert.AreEqual(1, value.Signal, value.Reason);
        Assert.AreEqual(111.9, value.Trade.Entry, 1e-9);
    }


    /// <summary>
    /// Long in at 103, stopped out by a low of 98.5 while the close stays above the EMA, then a
    /// sideways stretch at 102 that pulls the window down to 102.2. A close of 102.8 breaks out, but
    /// lies below the previous long entry of 103.
    /// </summary>
    private static Feed MakeStoppedOutLong()
    {
        var feed = MakeFlatFeed();
        Assert.AreEqual(1, feed.Add(103.5m, 100m, 103m).Signal);
        var stop = feed.Add(103.2m, 98.5m, 102m);
        Assert.AreEqual(TrendBreakCalculator.ReasonNoBreakout, stop.Reason, "stopped out, no breakout of 103.5");
        Assert.IsFalse(stop.Trade.Open);
        return feed;
    }


    [TestMethod]
    public void TheStepFilter_HoldsBackABreakoutBelowThePreviousLongEntry()
    {
        var feed = MakeStoppedOutLong();
        for (int i = 0; i < 3; i++)
            feed.Add(102.2m, 101.8m, 102m);

        var value = feed.Add(102.9m, 102m, 102.8m);
        Assert.AreEqual(0, value.Signal);
        Assert.IsTrue(value.StepSkipped);
        Assert.AreEqual(TrendBreakCalculator.ReasonStepFilter, value.Reason);
    }


    [TestMethod]
    public void TheStepFilter_LetsABreakoutAboveThePreviousLongEntryThrough()
    {
        var feed = MakeStoppedOutLong();
        for (int i = 0; i < 3; i++)
            feed.Add(102.2m, 101.8m, 102m);

        Assert.AreEqual(1, feed.Add(103.3m, 102m, 103.1m).Signal);
    }


    [TestMethod]
    public void TheStepFilter_ForgetsThePreviousEntryWhenTheCloseCrossesTheEma()
    {
        var feed = MakeStoppedOutLong();
        // A close of 100 lies below the EMA (~100.6): the previous long entry is forgotten.
        var below = feed.Add(102.2m, 99.9m, 100m);
        Assert.IsTrue(100.0 < below.Ema);
        feed.Add(102.2m, 101.8m, 102m);
        feed.Add(102.2m, 101.8m, 102m);

        var value = feed.Add(102.9m, 102m, 102.8m);
        Assert.AreEqual(1, value.Signal, value.Reason);
    }


    [TestMethod]
    public void WithoutTheStepFilter_TheBreakoutBelowThePreviousEntryIsALong()
    {
        var feed = new Feed(new TrendBreakCalculator(3, 14, 2.0, 2.0, stepFilter: false));
        for (int i = 0; i < 14; i++)
            feed.Add(101m, 99m, 100m);
        Assert.AreEqual(1, feed.Add(103.5m, 100m, 103m).Signal);
        feed.Add(103.2m, 98.5m, 102m);
        for (int i = 0; i < 3; i++)
            feed.Add(102.2m, 101.8m, 102m);

        Assert.AreEqual(1, feed.Add(102.9m, 102m, 102.8m).Signal);
    }


    [TestMethod]
    public void TheVolumeFilter_WantsMoreThanTheMultipleOfTheAverage()
    {
        var feed = MakeFlatFeed(volumeMultiple: 2);
        // Average volume of the previous candles is 1 (only 14 candles, the average needs 20: no value yet).
        var value = feed.Add(103.5m, 100m, 103m, volume: 5m);
        Assert.AreEqual(TrendBreakCalculator.ReasonVolume, value.Reason, "without a 20-candle average the filter blocks");

        var feed2 = new Feed(new TrendBreakCalculator(3, 14, 2.0, 2.0, true, volumeMultiple: 2));
        for (int i = 0; i < 20; i++)
            feed2.Add(101m, 99m, 100m, volume: 1m);
        Assert.AreEqual(TrendBreakCalculator.ReasonVolume, feed2.Add(103.5m, 100m, 103m, volume: 2m).Reason, "2 is not more than 2 x 1");
        var feed3 = new Feed(new TrendBreakCalculator(3, 14, 2.0, 2.0, true, volumeMultiple: 2));
        for (int i = 0; i < 20; i++)
            feed3.Add(101m, 99m, 100m, volume: 1m);
        Assert.AreEqual(1, feed3.Add(103.5m, 100m, 103m, volume: 2.5m).Signal);
    }


    [TestMethod]
    public void TheEmaDistanceFilter_IsMeasuredInAtr()
    {
        // |103 - 100.4| = 2.6, ATR ~2.107: 1.23 ATR away.
        Assert.AreEqual(1, MakeFlatFeed(minimumEmaDistanceAtr: 1.2).Add(103.5m, 100m, 103m).Signal);
        Assert.AreEqual(TrendBreakCalculator.ReasonEmaDistance,
            MakeFlatFeed(minimumEmaDistanceAtr: 1.3).Add(103.5m, 100m, 103m).Reason);
    }


    [TestMethod]
    public void TheAdxFilter_BlocksWhileTheAdxIsBelowTheMinimumOrNotReady()
    {
        Assert.AreEqual(TrendBreakCalculator.ReasonAdx, MakeFlatFeed(minimumAdx: 20).Add(103.5m, 100m, 103m).Reason);
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The signal
    // ═══════════════════════════════════════════════════════════════════════

    private static CryptoSymbol MakeSymbol()
    {
        Exchange exchange = new() { Id = 1, Name = "TestExchange", TakerFeeRate = 0.1m, MakerFeeRate = 0.1m };
        return new CryptoSymbol
        {
            Id = 1,
            Name = "TESTUSDT",
            Base = "TEST",
            Quote = "USDT",
            Exchange = exchange,
            ExchangeId = exchange.Id,
            ExchangeName = exchange.Name,
            QuoteData = GlobalData.AddQuoteData("USDT"),
            PriceTickSize = 0.01m,
        };
    }

    private static TrendBreakBase MakeAlgorithm(CryptoTradeSide side, TrendBreakCandleData? slot)
    {
        CryptoSymbol symbol = MakeSymbol();
        CryptoInterval interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval4h];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);

        var candle = new CryptoCandle
        {
            TickDecimals = 2,
            OpenTime = new CandleTime((uint)interval.Duration),
            Open = 100m,
            High = 104m,
            Low = 99m,
            Close = 103m,
        };
        var data = new CryptoData();
        if (slot != null)
            data.SetPluginData(slot);
        symbolInterval.CandleList.TryAdd(candle.OpenTime, candle);
        symbolInterval.Data[candle.OpenTime] = data;

        var last = new MyData { Candle = candle, CandleData = data };
        return side == CryptoTradeSide.Long
            ? new TrendBreakLong
            {
                Symbol = symbol,
                Interval = interval,
                SymbolInterval = symbolInterval,
                SignalSide = side,
                SignalStrategy = "trendbreak",
                CandleLast = last,
            }
            : new TrendBreakShort
            {
                Symbol = symbol,
                Interval = interval,
                SymbolInterval = symbolInterval,
                SignalSide = side,
                SignalStrategy = "trendbreak",
                CandleLast = last,
            };
    }

    private static TrendBreakCandleData LongSlot() => new()
    {
        Ema = 100.4,
        Upper = 101,
        Lower = 99,
        Atr = 2.1,
        Signal = 1,
        StopLossPercentage = 4.08m,
        TakeProfitPercentage = 8.16m,
    };


    [TestMethod]
    public void ALongVerdict_IsALong_WithTheStopAndTakeProfitAndNoDca()
    {
        var algorithm = MakeAlgorithm(CryptoTradeSide.Long, LongSlot());

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        Assert.AreEqual(4.08m, algorithm.OverrideSlPercentage);
        Assert.AreEqual(8.16m, algorithm.OverrideProfitPercentage);
        Assert.IsTrue(algorithm.WithoutDca);
    }


    [TestMethod]
    public void ALongVerdict_IsNoShort()
    {
        var algorithm = MakeAlgorithm(CryptoTradeSide.Short, LongSlot());

        Assert.IsFalse(algorithm.IsSignal());
        Assert.IsNull(algorithm.OverrideSlPercentage);
        Assert.IsNull(algorithm.OverrideProfitPercentage);
        Assert.AreEqual(TrendBreakCalculator.ReasonNoBreakout, algorithm.ExtraText);
    }


    [TestMethod]
    public void NoVerdict_ShowsTheReasonOfTheCalculator()
    {
        var slot = LongSlot();
        slot.Signal = 0;
        slot.Reason = TrendBreakCalculator.ReasonStepFilter;
        var algorithm = MakeAlgorithm(CryptoTradeSide.Long, slot);

        Assert.IsFalse(algorithm.IsSignal());
        Assert.AreEqual(TrendBreakCalculator.ReasonStepFilter, algorithm.ExtraText);
    }


    [TestMethod]
    public void AnEmptySlot_IsTheWarmUp()
    {
        var algorithm = MakeAlgorithm(CryptoTradeSide.Long, null);

        Assert.IsFalse(algorithm.IsSignal());
        Assert.AreEqual(TrendBreakCalculator.ReasonWarmUp, algorithm.ExtraText);
    }
}
