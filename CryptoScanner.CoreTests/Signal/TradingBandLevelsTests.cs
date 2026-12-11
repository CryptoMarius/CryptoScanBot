using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;

using Exchange = CryptoScanner.Core.Model.CryptoExchange;

namespace CryptoScanner.CoreTests.Signal;

/// <summary>
/// The parts of the signal that come with the trading settings in band terms and with the longer
/// stochastic entry condition:
/// <list type="bullet">
/// <item>SignalCreateBase.IsStochCurve (IncreasingStochCandles, IncreasingStochAccelerating);</item>
/// <item>CopyLevelsTo writing the stop-loss and take profit of StopLossUnit BandWidths and
/// TakeProfitUnit BandLevel onto the signal, and the moving take profit on an open position.</item>
/// </list>
/// </summary>
[DoNotParallelize]
[TestClass]
public class TradingBandLevelsTests : TestBase
{
    private static readonly DateTime LastOpen = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private SettingsTrading _saved = null!;

    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        SettingsTrading t = GlobalData.Settings.Trading;
        _saved = new SettingsTrading
        {
            DcaUnit = t.DcaUnit,
            StopLossUnit = t.StopLossUnit,
            StopLossPercentage = t.StopLossPercentage,
            TakeProfitUnit = t.TakeProfitUnit,
            TakeProfitBandPercentage = t.TakeProfitBandPercentage,
            TakeProfitMinimumPercentage = t.TakeProfitMinimumPercentage,
            TakeProfitMoving = t.TakeProfitMoving,
            DcaList = [.. t.DcaList],
        };
    }

    [TestCleanup]
    public void Cleanup()
    {
        SettingsTrading t = GlobalData.Settings.Trading;
        t.DcaUnit = _saved.DcaUnit;
        t.StopLossUnit = _saved.StopLossUnit;
        t.StopLossPercentage = _saved.StopLossPercentage;
        t.TakeProfitUnit = _saved.TakeProfitUnit;
        t.TakeProfitBandPercentage = _saved.TakeProfitBandPercentage;
        t.TakeProfitMinimumPercentage = _saved.TakeProfitMinimumPercentage;
        t.TakeProfitMoving = _saved.TakeProfitMoving;
        t.DcaList = _saved.DcaList;
    }


    /// <summary>
    /// A 5m symbol with one candle per %K value, the last one at <see cref="LastOpen"/>. Every candle
    /// has a band of 96..104 around an SMA20 of 100 and a band width of 2% (the width is set apart
    /// from the band so the examples stay round), and a taker fee of 0.05%.
    /// </summary>
    private static SignalCreateBase Algorithm(CryptoTradeSide side, params double[] stochK)
    {
        var exchange = new Exchange { Id = 1, Name = "TestExchange", TakerFeeRate = 0.05m, MakerFeeRate = 0.05m };
        var symbol = new CryptoSymbol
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
        CryptoInterval interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval5m];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
        MyData? last = null;
        for (int i = 0; i < stochK.Length; i++)
        {
            CandleTime open = CandleTime.FromDateTime(LastOpen) - (uint)((stochK.Length - 1 - i) * 5);
            var candle = new CryptoCandle { TickDecimals = 2, OpenTime = open, Open = 100m, High = 101m, Low = 99m, Close = 100m, Volume = 10 };
            var data = new CryptoData { Sma20 = 100, BollingerBandsDeviation = 4, BollingerBandsPercentage = 2, StochOscillator = stochK[i], StochSignal = stochK[i] - 1 };
            symbolInterval.CandleList.TryAdd(open, candle);
            symbolInterval.Data[open] = data;
            last = new MyData { Candle = candle, CandleData = data };
        }

        return new EntryConditionProbe
        {
            Symbol = symbol,
            Interval = interval,
            SymbolInterval = symbolInterval,
            SignalSide = side,
            SignalStrategy = "stobb",
            CandleLast = last!,
        };
    }


    private static CryptoSignal Signal(SignalCreateBase algorithm, decimal price) => new()
    {
        Exchange = algorithm.Symbol.Exchange,
        ExchangeId = algorithm.Symbol.ExchangeId,
        Symbol = algorithm.Symbol,
        SymbolId = algorithm.Symbol.Id,
        Interval = algorithm.Interval,
        IntervalId = algorithm.Interval.Id,
        Candle = null,
        Side = algorithm.SignalSide,
        Strategy = "stobb",
        OpenDate = LastOpen,
        SignalPrice = price,
    };


    // %K steps of the MORPHO 2m example of 08-12-2026: +0.0, +1.7, +5.8, +11.0
    private static readonly double[] Morpho = [10.0, 10.0, 11.7, 17.5, 28.5];


    [TestMethod]
    public void CurveOverTwoAndThreeCandlesLetsTheMorphoExampleIn()
    {
        Assert.IsTrue(Algorithm(CryptoTradeSide.Long, Morpho).IsStochCurve(2, true));
        Assert.IsTrue(Algorithm(CryptoTradeSide.Long, Morpho).IsStochCurve(3, true));
    }


    [TestMethod]
    public void CurveOverFourCandlesHitsTheFlatStep()
    {
        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, Morpho);
        Assert.IsFalse(algorithm.IsStochCurve(4, true));
        StringAssert.Contains(algorithm.ExtraText, "did not move our way");
    }


    [TestMethod]
    public void RisingWithoutBendingOnlyPassesWithoutAcceleration()
    {
        // Steps +5, +8, +3: rising every candle, but the last step is the smallest
        double[] k = [10, 15, 23, 26];
        Assert.IsTrue(Algorithm(CryptoTradeSide.Long, k).IsStochCurve(3, false));
        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, k);
        Assert.IsFalse(algorithm.IsStochCurve(3, true));
        StringAssert.Contains(algorithm.ExtraText, "not smaller");
    }


    [TestMethod]
    public void ShortCurveFallsFasterEveryCandle()
    {
        // The MORPHO steps mirrored around 50
        double[] k = Morpho.Select(v => 100 - v).ToArray();
        Assert.IsTrue(Algorithm(CryptoTradeSide.Short, k).IsStochCurve(3, true));
        Assert.IsFalse(Algorithm(CryptoTradeSide.Long, k).IsStochCurve(2, false));
    }


    [TestMethod]
    public void OneCandleWithoutAccelerationIsTheOriginalRule()
    {
        // Checked by the caller already (%K above %D and rising), so nothing to do here
        Assert.IsTrue(Algorithm(CryptoTradeSide.Long, 30, 20).IsStochCurve(0, false));
        Assert.IsTrue(Algorithm(CryptoTradeSide.Long, 30, 20).IsStochCurve(1, false));
    }


    [TestMethod]
    public void CurveNeedsEnoughCandles()
    {
        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, 10, 12, 20);
        Assert.IsFalse(algorithm.IsStochCurve(3, true));
        StringAssert.Contains(algorithm.ExtraText, "not enough candles");
    }


    /// <summary>Opens up the protected entry-condition check of the signal for the tests below.</summary>
    private class EntryConditionProbe : SignalCreateBase
    {
        public bool Check(SettingsEntryConditions settings) => CheckExpensiveEntryConditions(settings);
    }


    [TestMethod]
    public void AboveOnlyLetsAFallingKAboveDThrough()
    {
        // %K falls from 30 to 28 but stays above %D (27): the rise refuses it, above-only does not
        var rise = new SettingsEntryConditions { CheckIncreasingStoch = true };
        var aboveOnly = new SettingsEntryConditions { CheckIncreasingStoch = true, IncreasingStochAboveOnly = true };
        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, 30, 28);
        Assert.IsFalse(((EntryConditionProbe)algorithm).Check(rise));
        StringAssert.Contains(algorithm.ExtraText, "not recovering");
        Assert.IsTrue(((EntryConditionProbe)Algorithm(CryptoTradeSide.Long, 30, 28)).Check(aboveOnly));
    }


    [TestMethod]
    public void AboveOnlyStillNeedsKAboveD()
    {
        // The last candle has %K 28 and %D 29 (a long): below its signal line, refused either way
        var aboveOnly = new SettingsEntryConditions { CheckIncreasingStoch = true, IncreasingStochAboveOnly = true };
        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, 30, 28);
        algorithm.CandleLast!.CandleData!.StochSignal = 29;
        Assert.IsFalse(((EntryConditionProbe)algorithm).Check(aboveOnly));
    }


    [TestMethod]
    public void AboveOnlySkipsTheCurve()
    {
        // A flat %K over three candles fails a three-candle curve, but above-only does not look at it
        var curve = new SettingsEntryConditions { CheckIncreasingStoch = true, IncreasingStochCandles = 3, IncreasingStochAccelerating = true, IncreasingStochAboveOnly = true };
        Assert.IsTrue(((EntryConditionProbe)Algorithm(CryptoTradeSide.Long, 30, 30, 30, 30)).Check(curve));
    }


    [TestMethod]
    public void AboveOnlyForAShortNeedsKBelowD()
    {
        var aboveOnly = new SettingsEntryConditions { CheckIncreasingStoch = true, IncreasingStochAboveOnly = true };
        // %D is %K - 1 in every candle: above its signal line, so a short is refused
        Assert.IsFalse(((EntryConditionProbe)Algorithm(CryptoTradeSide.Short, 70, 72)).Check(aboveOnly));
        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Short, 70, 72);
        algorithm.CandleLast!.CandleData!.StochSignal = 73;
        Assert.IsTrue(((EntryConditionProbe)algorithm).Check(aboveOnly));
    }


    [TestMethod]
    public void MinimumKOffLetsEverythingThrough()
    {
        Assert.IsTrue(Algorithm(CryptoTradeSide.Long, 3, 5).IsStochAboveMinimum(0m));
    }


    [TestMethod]
    public void MinimumKHoldsALongInDeepOversold()
    {
        // The STRK loser of 04-12-2026: %K 11.6 on the step-in candle
        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, 5.4, 11.6);
        Assert.IsFalse(algorithm.IsStochAboveMinimum(20m));
        StringAssert.Contains(algorithm.ExtraText, "not yet above 20");
        Assert.IsTrue(Algorithm(CryptoTradeSide.Long, 9.8, 20.8).IsStochAboveMinimum(20m));
        Assert.IsTrue(Algorithm(CryptoTradeSide.Long, 9.8, 20.0).IsStochAboveMinimum(20m));
    }


    [TestMethod]
    public void MinimumKForAShortIsMirrored()
    {
        Assert.IsFalse(Algorithm(CryptoTradeSide.Short, 94.6, 88.4).IsStochAboveMinimum(20m));
        Assert.IsTrue(Algorithm(CryptoTradeSide.Short, 90.2, 79.2).IsStochAboveMinimum(20m));
    }


    /// <summary>
    /// The rules of stobb.band in trading settings: one DCA of 100 one band width under the break-even
    /// price, the stop-loss 3 band widths under the break-even price after it, the take profit on the
    /// SMA20 and at least 0.5%. Band 2%, fee 0.05%: the stop-loss is 6.8094% under the entry (see
    /// BandLevelsTests), the take profit from 98 to 100 is 2.0408%.
    /// </summary>
    [TestMethod]
    public void SignalGetsTheStopLossAndTakeProfitInBandTerms()
    {
        SettingsTrading t = GlobalData.Settings.Trading;
        t.DcaUnit = CryptoLevelUnit.BandWidths;
        t.DcaList = [new CryptoDcaEntry { Percentage = 1m, Factor = 100m }];
        t.StopLossUnit = CryptoLevelUnit.BandWidths;
        t.StopLossPercentage = 3m;
        t.TakeProfitUnit = CryptoTakeProfitUnit.BandLevel;
        t.TakeProfitBandPercentage = 50m;
        t.TakeProfitMinimumPercentage = 0.5m;
        t.TakeProfitMoving = false;

        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, Morpho);
        CryptoSignal signal = Signal(algorithm, 98m);
        algorithm.CopyLevelsTo(signal);

        Assert.AreEqual(6.8094m, signal.SlPercentage);
        Assert.AreEqual(2.0408m, signal.TpPercentage);
        Assert.IsNull(signal.TpSafetyNetPercentage);
        // The ladder stays the global one, converted per position (TradeTools.EffectiveDcaList)
        Assert.IsNull(signal.DcaLevels);
    }


    [TestMethod]
    public void MovingTakeProfitGetsTheOppositeBandAsSafetyNet()
    {
        SettingsTrading t = GlobalData.Settings.Trading;
        t.StopLossUnit = CryptoLevelUnit.Percentage;
        t.TakeProfitUnit = CryptoTakeProfitUnit.BandLevel;
        t.TakeProfitBandPercentage = 50m;
        t.TakeProfitMinimumPercentage = 0.5m;
        t.TakeProfitMoving = true;

        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, Morpho);
        CryptoSignal signal = Signal(algorithm, 98m);
        algorithm.CopyLevelsTo(signal);

        Assert.IsNull(signal.SlPercentage);
        Assert.AreEqual(2.0408m, signal.TpPercentage);
        // 98 to the upper band 104
        Assert.AreEqual(6.1224m, signal.TpSafetyNetPercentage);

        // On the open position: the SMA20 of the last candle from the break-even price 99 is 1.0101%
        Assert.IsTrue(algorithm.HasMovingTakeProfit);
        Assert.AreEqual(1.0101m, algorithm.MovingTakeProfitPercentage(99m));
        // From 99.9 the SMA20 is closer than the minimum
        Assert.AreEqual(0.5m, algorithm.MovingTakeProfitPercentage(99.9m));
    }


    [TestMethod]
    public void PercentageSettingsLeaveTheSignalAlone()
    {
        SettingsTrading t = GlobalData.Settings.Trading;
        t.StopLossUnit = CryptoLevelUnit.Percentage;
        t.StopLossPercentage = 3m;
        t.TakeProfitUnit = CryptoTakeProfitUnit.Percentage;
        t.TakeProfitMoving = true;

        SignalCreateBase algorithm = Algorithm(CryptoTradeSide.Long, Morpho);
        CryptoSignal signal = Signal(algorithm, 98m);
        algorithm.CopyLevelsTo(signal);

        Assert.IsNull(signal.SlPercentage);
        Assert.IsNull(signal.TpPercentage);
        Assert.IsFalse(algorithm.HasMovingTakeProfit);
        Assert.IsNull(algorithm.MovingTakeProfitPercentage(99m));
    }
}
