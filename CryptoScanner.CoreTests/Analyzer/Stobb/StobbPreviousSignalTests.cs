using CryptoScanner.Analyzers.Stobb;
using CryptoScanner.Analyzers.Stobb.Signal;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;

using Exchange = CryptoScanner.Core.Model.CryptoExchange;

namespace CryptoScanner.CoreTests.Analyzer.Stobb;

/// <summary>
/// Pins down "Only if a previous signal exists" (StobbSettings.OnlyIfPreviousStobb, which walks back
/// through SignalBase.HadStobbInThelastXCandles): the earlier dip only counts while the swing that
/// started with it is still going.
/// <para>
/// The search used to stop only on a full counter signal - a body beyond the opposite band AND the
/// Stoch at the opposite extreme on the same candle. Price and Stoch rarely reach that on the same
/// candle (LITUSDT 2m on 2026-05-28: the body touched the upper band at 04:50 with %D at 76.6, the
/// Stoch was overbought from 04:52 with the bodies just under the band), so a dip of the previous
/// move was taken as the previous signal. Now the search also stops on the Stoch at the opposite
/// extreme, or on the price at the opposite band - either one is enough.
/// </para>
/// <para>
/// The candles are built by hand with their indicator values (SMA20 100, bands at 98 and 102), so no
/// indicator hub or database is needed. The other options of the strategy stay off.
/// </para>
/// </summary>
[TestClass]
public class StobbPreviousSignalTests
{
    private const byte TickDec = 4;
    private const int CandleCount = 40;
    private const uint FirstMinute = 100000;

    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        GlobalData.Settings ??= new SettingsBasic();
        SetupIntervalList();
    }

    private static void SetupIntervalList()
    {
        if (GlobalData.IntervalList.Count > 0)
            return;

        int id = 0;
        foreach (CryptoInterval interval in CryptoInterval.CreateStandardIntervalList())
        {
            interval.Id = id++;
            GlobalData.IntervalList.Add(interval);
            GlobalData.IntervalListId.Add(interval.Id, interval);
            GlobalData.IntervalListPeriodName.Add(interval.Name, interval);
            GlobalData.IntervalListPeriod.Add(interval.IntervalPeriod, interval);
        }
    }

    private static CryptoSymbol CreateSymbol()
    {
        var exchange = new Exchange { Id = 1, Name = "TestExchange" };
        var quoteData = new CryptoQuoteData { Name = "USDT" };
        return new CryptoSymbol
        {
            Id = 1,
            Status = 1,
            Base = "TEST",
            Quote = "USDT",
            Name = "TESTUSDT",
            Exchange = exchange,
            ExchangeName = exchange.Name,
            QuoteData = quoteData,
            PriceDecimals = TickDec,
            PriceTickSize = 0.0001m,
            PriceMinimum = 0m,
            PriceMaximum = 0m,
            QuantityTickSize = 0.01m,
            QuantityMinimum = 0.01m,
            QuantityMaximum = 100000m,
            QuoteValueMinimum = 1m,
            QuoteValueMaximum = 200000m,
        };
    }

    /// <summary>One candle of the series: prices and the Stoch; SMA20 100 and band deviation 2 for all.</summary>
    private record struct Bar(decimal Open, decimal High, decimal Low, decimal Close, double K, double D);

    private static Bar Neutral => new(100m, 100.5m, 99.5m, 100m, 50, 50);
    private static Bar Oversold => new(97.6m, 97.8m, 97.0m, 97.5m, 10, 10);
    private static Bar Overbought => new(102.4m, 103.0m, 102.2m, 102.5m, 90, 90);

    /// <summary>
    /// Neutral candles, with the given candles put in by how many candles they lie before the last one
    /// (0 = the signal candle). Returns the signal for the last candle.
    /// </summary>
    private static SignalCreateBase BuildSignal(CryptoTradeSide side, Dictionary<int, Bar> barsBack)
    {
        CryptoSymbol symbol = CreateSymbol();
        CryptoInterval interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval2m];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval);

        MyData? last = null;
        for (int i = 0; i < CandleCount; i++)
        {
            int back = CandleCount - 1 - i;
            Bar bar = barsBack.TryGetValue(back, out Bar b) ? b : Neutral;
            CandleTime time = new CandleTime(FirstMinute) + (uint)i * interval.Duration;
            var candle = new CryptoCandle
            {
                TickDecimals = TickDec,
                OpenTime = time,
                Open = bar.Open,
                High = bar.High,
                Low = bar.Low,
                Close = bar.Close,
                Volume = 1000m,
            };
            var data = new CryptoData
            {
                Sma20 = 100,
                BollingerBandsDeviation = 2,
                StochOscillator = bar.K,
                StochSignal = bar.D,
            };
            symbolInterval.CandleList.Add(time, candle);
            lock (symbolInterval.Data)
                symbolInterval.Data[time] = data;
            last = new MyData { Candle = candle, CandleData = data };
        }

        if (side == CryptoTradeSide.Long)
            return new SignalStobbLong
            {
                Symbol = symbol,
                Interval = interval,
                SymbolInterval = symbolInterval,
                SignalSide = side,
                SignalStrategy = "stobb",
                CandleLast = last!,
            };
        return new SignalStobbShort
        {
            Symbol = symbol,
            Interval = interval,
            SymbolInterval = symbolInterval,
            SignalSide = side,
            SignalStrategy = "stobb",
            CandleLast = last!,
        };
    }

    /// <summary>
    /// Switches "Only if a previous signal exists" on and the other options off, and puts them back
    /// afterwards - StobbPlugin.Settings is process-static.
    /// </summary>
    private static bool RunAdditionalChecks(SignalCreateBase signal, out string response)
    {
        var settings = StobbPlugin.Settings;
        bool softSbm = settings.IncludeSoftSbm;
        bool percAndCrossing = settings.IncludeSbmPercAndCrossing;
        bool rsi = settings.IncludeRsi;
        bool previousStobb = settings.OnlyIfPreviousStobb;
        bool lowHigh = settings.UseLowHigh;
        try
        {
            settings.IncludeSoftSbm = false;
            settings.IncludeSbmPercAndCrossing = false;
            settings.IncludeRsi = false;
            settings.OnlyIfPreviousStobb = true;
            settings.UseLowHigh = false;

            return signal.AdditionalChecks(signal.CandleLast, out response);
        }
        finally
        {
            settings.IncludeSoftSbm = softSbm;
            settings.IncludeSbmPercAndCrossing = percAndCrossing;
            settings.IncludeRsi = rsi;
            settings.OnlyIfPreviousStobb = previousStobb;
            settings.UseLowHigh = lowHigh;
        }
    }

    // ── Long ─────────────────────────────────────────────────────────────

    [TestMethod]
    public void Long_EarlierDipInTheSameSwing_Accepted()
    {
        var signal = BuildSignal(CryptoTradeSide.Long, new() { [0] = Oversold, [10] = Oversold });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsTrue(result, $"A dip 10 candles back without anything in between must count, refused with '{response}'");
    }

    [TestMethod]
    public void Long_EarlierDipWithinTheSkippedCandles_Rejected()
    {
        var signal = BuildSignal(CryptoTradeSide.Long, new() { [0] = Oversold, [3] = Oversold });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsFalse(result, "A dip within the last 5 candles is the same dip, not a previous signal");
        Assert.AreEqual("no previous stobb found", response);
    }

    [TestMethod]
    public void Long_StochOverboughtInBetweenWithoutTheBand_Rejected()
    {
        // The case of LITUSDT 2m 2026-05-28: Stoch overbought, the body just under the upper band.
        var between = new Bar(101.0m, 101.6m, 99.8m, 101.5m, 90, 90);
        var signal = BuildSignal(CryptoTradeSide.Long, new() { [0] = Oversold, [6] = between, [10] = Oversold });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsFalse(result, "With the Stoch overbought in between the earlier dip belongs to the previous swing");
        Assert.AreEqual("no previous stobb found", response);
    }

    [TestMethod]
    public void Long_PriceAtUpperBandInBetween_Rejected()
    {
        // The body reaches the upper band while the Stoch is not overbought.
        var between = new Bar(101.0m, 102.6m, 100.8m, 102.2m, 60, 60);
        var signal = BuildSignal(CryptoTradeSide.Long, new() { [0] = Oversold, [6] = between, [10] = Oversold });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsFalse(result, "The price at the upper band in between ends the swing");
        Assert.AreEqual("no previous stobb found", response);
    }

    [TestMethod]
    public void Long_WholeCandleAboveSma20UnderTheBandInBetween_Accepted()
    {
        // Above the SMA20 but under the upper band, Stoch not overbought: still the same swing.
        var between = new Bar(100.6m, 101.2m, 100.3m, 101.0m, 60, 60);
        var signal = BuildSignal(CryptoTradeSide.Long, new() { [0] = Oversold, [6] = between, [10] = Oversold });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsTrue(result, $"A candle above the SMA20 that stays under the upper band does not end the swing, refused with '{response}'");
    }

    // ── Short ────────────────────────────────────────────────────────────

    [TestMethod]
    public void Short_EarlierTopInTheSameSwing_Accepted()
    {
        var signal = BuildSignal(CryptoTradeSide.Short, new() { [0] = Overbought, [10] = Overbought });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsTrue(result, $"A top 10 candles back without anything in between must count, refused with '{response}'");
    }

    [TestMethod]
    public void Short_StochOversoldInBetweenWithoutTheBand_Rejected()
    {
        var between = new Bar(99.0m, 100.2m, 98.4m, 98.5m, 10, 10);
        var signal = BuildSignal(CryptoTradeSide.Short, new() { [0] = Overbought, [6] = between, [10] = Overbought });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsFalse(result, "With the Stoch oversold in between the earlier top belongs to the previous swing");
        Assert.AreEqual("no previous stobb found", response);
    }

    [TestMethod]
    public void Short_PriceAtLowerBandInBetween_Rejected()
    {
        // The body reaches the lower band while the Stoch is not oversold.
        var between = new Bar(99.0m, 99.2m, 97.4m, 97.8m, 40, 40);
        var signal = BuildSignal(CryptoTradeSide.Short, new() { [0] = Overbought, [6] = between, [10] = Overbought });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsFalse(result, "The price at the lower band in between ends the swing");
        Assert.AreEqual("no previous stobb found", response);
    }

    [TestMethod]
    public void Short_WholeCandleBelowSma20AboveTheBandInBetween_Accepted()
    {
        var between = new Bar(99.4m, 99.7m, 98.8m, 99.0m, 40, 40);
        var signal = BuildSignal(CryptoTradeSide.Short, new() { [0] = Overbought, [6] = between, [10] = Overbought });

        bool result = RunAdditionalChecks(signal, out string response);

        Assert.IsTrue(result, $"A candle below the SMA20 that stays above the lower band does not end the swing, refused with '{response}'");
    }
}
