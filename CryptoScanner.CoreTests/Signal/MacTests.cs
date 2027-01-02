using CryptoScanner.Analyzers.Mac;
using CryptoScanner.Analyzers.Mac.Chart;
using CryptoScanner.Analyzers.Mac.Indicators;
using CryptoScanner.Analyzers.Mac.Signal;
using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Signal.Indicators;

using Skender.Stock.Indicators;

using Exchange = CryptoScanner.Core.Model.CryptoExchange;

namespace CryptoScanner.CoreTests.Signal;

/// <summary>
/// MAC - the four-line cloud plus the break of a pivot level. These tests fix what the strategy
/// does, one rule at a time.
/// <para>
/// The cloud and the levels are written by hand per candle, so what the strategy is looking at is
/// readable from the test. The thing that is easy to get wrong by one candle is the break itself:
/// the candle BEFORE it has to be on the other side of the level, or a market that has been above
/// its resistance for a week would fire on every candle.
/// </para>
/// </summary>
[DoNotParallelize]
[TestClass]
public class MacTests : TestBase
{
    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        // Settings has an internal setter, so the shared instance is adjusted in place rather than
        // replaced - and put back in cleanup, because every test in the process reads that one object.
        ApplyDefaults(MacPlugin.Settings);
        // Most tests here use the BREAK as their vehicle - they are about the cloud, the volume or
        // the slope, not about which trigger fires - so that is the one switched on.
        MacPlugin.Settings.EntryOnBreakMarker = true;
        MacPlugin.Settings.EntryOnOpenMarker = false;

        // MakeSeries puts the level at 101 and the tests close just through it, which the measured
        // buffer of 2% would swallow. The buffer is a separate rule with tests of its own, so it is
        // out of the way here; a test that is about the buffer sets the value it wants.
    }

    [TestCleanup]
    public void Restore() => ApplyDefaults(MacPlugin.Settings);

    private static void ApplyDefaults(MacSettings settings)
    {
        MacSettings fresh = new();
        settings.EntryOnBreakMarker = fresh.EntryOnBreakMarker;
        settings.EntryOnCloseMarker = fresh.EntryOnCloseMarker;
        settings.EntryOnOpenMarker = fresh.EntryOnOpenMarker;
        settings.EntryOnCrossMarker = fresh.EntryOnCrossMarker;
        settings.EntryOnFastSlowCross = fresh.EntryOnFastSlowCross;
        settings.EntryOnProjectedCross = fresh.EntryOnProjectedCross;
        settings.ProjectedCrossFactor = fresh.ProjectedCrossFactor;
        settings.Speed = fresh.Speed;
        settings.FastEmaLength = fresh.FastEmaLength;
        settings.SecondEmaLength = fresh.SecondEmaLength;
        settings.MediumSmaLength = fresh.MediumSmaLength;
        settings.SlowSmaLength = fresh.SlowSmaLength;
        settings.RequirePriceOutsideCloud = fresh.RequirePriceOutsideCloud;
        settings.MinimumCloudWidthPercentage = fresh.MinimumCloudWidthPercentage;
        settings.RequireCloudWidening = fresh.RequireCloudWidening;
        settings.MinimumSlowLineSlopePercentage = fresh.MinimumSlowLineSlopePercentage;
        settings.SlowLineLookbackCandles = fresh.SlowLineLookbackCandles;
        settings.MinimumFastLineSlopePercentage = fresh.MinimumFastLineSlopePercentage;
        settings.MaximumFastLineSlopePercentage = fresh.MaximumFastLineSlopePercentage;
        settings.FastLineLookbackCandles = fresh.FastLineLookbackCandles;
        settings.PivotLeftCandles = fresh.PivotLeftCandles;
        settings.PivotRightCandles = fresh.PivotRightCandles;
        settings.UseRsiFilter = fresh.UseRsiFilter;
        settings.RsiLongMinimum = fresh.RsiLongMinimum;
        settings.RsiShortMaximum = fresh.RsiShortMaximum;
        settings.UseVolumeFilter = fresh.UseVolumeFilter;
        settings.VolumeMultiplier = fresh.VolumeMultiplier;
        settings.VolumeAverageCandles = fresh.VolumeAverageCandles;
        settings.ExitOnCloudFlip = fresh.ExitOnCloudFlip;
        settings.ExitConfirmationCandles = fresh.ExitConfirmationCandles;
        settings.StopAtrMultiplier = fresh.StopAtrMultiplier;
        settings.StopAtrLength = fresh.StopAtrLength;
        settings.StopAtrMinimumPercentage = fresh.StopAtrMinimumPercentage;
        settings.StopAtrMaximumPercentage = fresh.StopAtrMaximumPercentage;
        settings.StopBehindLevel = fresh.StopBehindLevel;
        settings.StopLevelMarginAtr = fresh.StopLevelMarginAtr;
        settings.TakeProfitStopMultiple = fresh.TakeProfitStopMultiple;
        settings.LimitEntryPrice = fresh.LimitEntryPrice;
    }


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

    private static CryptoInterval MakeInterval()
        => GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval5m];


    /// <summary>
    /// Builds <paramref name="count"/> candles ending at index 0 (the newest). Every candle closes
    /// at 100 with the cloud pointing the way of the trade and the price outside it, and carries a
    /// level the price has NOT broken: a resistance at 101 for a long, a support at 99 for a short.
    /// The caller then breaks it on the candles it wants a signal on.
    /// </summary>
    private static (MacBase Algorithm, MacCandleData[] Mac, CryptoCandle[] Candles) MakeSeries(
        CryptoTradeSide side, int count,
        Action<MacCandleData[]>? shape = null,
        Action<CryptoCandle[]>? shapeCandles = null,
        Action<CryptoData[]>? shapeData = null)
    {
        CryptoSymbol symbol = MakeSymbol();
        CryptoInterval interval = MakeInterval();
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);

        CryptoCandle[] candles = new CryptoCandle[count];
        CryptoData[] data = new CryptoData[count];
        MacCandleData[] mac = new MacCandleData[count];
        for (int i = 0; i < count; i++)
        {
            candles[i] = new CryptoCandle
            {
                TickDecimals = 2,
                OpenTime = new CandleTime((uint)((count - i) * interval.Duration)),
                Open = 100m,
                High = 100.5m,
                Low = 99.5m,
                Close = 100m,
                // A flat volume, so the volume filter has an average to compare against and a test
                // that wants a spike only has to raise the volume of the candle in hand.
                Volume = 100m,
            };
            // A long gets a cloud under the price and pointing up, a short one above it pointing
            // down, so every test starts from a candle that only lacks the break.
            mac[i] = side == CryptoTradeSide.Long
                // The level is the RSI one; the price pivot is still computed but nothing reads it
                // for a break any more - no entry reads it.
                // The break number comes from the indicator now: it has already decided that this
                // candle is one the strategy marks, so a test about anything else just needs it set.
                ? new MacCandleData { EmaFast = 99, EmaSecond = 98.5, SmaMedium = 98, SmaSlow = 97,
                    PivotHigh = 101, PivotHighAge = 5, RsiLevelHigh = 101, RsiLevelHighAge = 5,
                    BreakoutRank = 1, BreakoutRunAllowed = true }
                : new MacCandleData { EmaFast = 101, EmaSecond = 101.5, SmaMedium = 102, SmaSlow = 103,
                    PivotLow = 99, PivotLowAge = 5, RsiLevelLow = 99, RsiLevelLowAge = 5,
                    BreakdownRank = 1, BreakdownRunAllowed = true };
            data[i] = new CryptoData { Rsi = side == CryptoTradeSide.Long ? 60.0 : 40.0 };
        }
        shape?.Invoke(mac);
        shapeCandles?.Invoke(candles);
        shapeData?.Invoke(data);

        for (int i = 0; i < count; i++)
        {
            data[i].SetPluginData(mac[i]);
            symbolInterval.CandleList.TryAdd(candles[i].OpenTime, candles[i]);
            symbolInterval.Data[candles[i].OpenTime] = data[i];
        }

        return (new MacBase
        {
            Symbol = symbol,
            Interval = interval,
            SymbolInterval = symbolInterval,
            SignalSide = side,
            SignalStrategy = "mac",
            CandleLast = new MyData { Candle = candles[0], CandleData = data[0] },
        }, mac, candles);
    }

    private const int Enough = 10;


    /// <summary>
    /// The overlay marks the crossing of the two EMAs as "open long" / "open short". Every marker
    /// has to sit on a candle where the fast line really changed sides, and no such candle may be
    /// left unmarked.
    /// </summary>
    [TestMethod]
    public void EveryLevelLineStartsAtTheCandleThatMadeIt()
    {
        // A wave with a different height on every swing, so each pivot is a level of its own
        var candles = new List<CryptoCandle>();
        for (int i = 0; i < 400; i++)
        {
            double wave = Math.Sin(i / 9.0) * (600 + i);
            decimal close = (decimal)(30000 + wave);
            candles.Add(new CryptoCandle
            {
                TickDecimals = 2,
                OpenTime = new CandleTime((uint)((i + 1) * 1440)),
                Open = close,
                High = close + 80m,
                Low = close - 80m,
                Close = close,
                Volume = 100m,
            });
        }

        CryptoSymbol symbol = MakeSymbol();
        CryptoInterval interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1d];
        var series = new MacChartOverlay().GetSeries(symbol, interval, candles);
        var byTime = candles.ToDictionary(c => (long)c.OpenTime.ToUnixSeconds());

        int checkedLevels = 0;
        foreach ((string key, bool high) in new[] { (MacChartOverlay.KeyResistance, true), (MacChartOverlay.KeySupport, false) })
        {
            var points = series.Single(s => s.Key == key).Points;
            for (int p = 0; p < points.Count; p++)
            {
                // The first point of every stretch: the very first one, or the one after a break
                bool starts = !double.IsNaN(points[p].Value) && (p == 0 || double.IsNaN(points[p - 1].Value));
                if (!starts)
                    continue;

                CryptoCandle origin = byTime[points[p].Time];
                double made = (double)(high ? origin.High : origin.Low);
                Assert.AreEqual(made, points[p].Value, 1e-9,
                    $"{key} at {points[p].Value} starts on a candle whose {(high ? "high" : "low")} is {made}");
                checkedLevels++;
            }
        }
        Assert.IsTrue(checkedLevels > 10, "the wave should produce plenty of levels, got " + checkedLevels);
    }

    [TestMethod]
    public void EveryOpenLongMarkerSitsOnARealCrossing()
    {
        var candles = new List<CryptoCandle>();
        for (int i = 0; i < 400; i++)
        {
            double wave = Math.Sin(i / 11.0) * 900;
            decimal close = (decimal)(30000 + wave);
            candles.Add(new CryptoCandle
            {
                TickDecimals = 2,
                OpenTime = new CandleTime((uint)((i + 1) * 1440)),
                Open = close,
                High = close + 80m,
                Low = close - 80m,
                Close = close,
                Volume = 100m,
            });
        }

        CryptoSymbol symbol = MakeSymbol();
        CryptoInterval interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1d];
        // Only the crossing markers: the same call also returns the confirmation dots, and those
        // have a crossing of their own to answer to.
        var labels = new MacChartOverlay().GetLabels(symbol, interval, candles)
            .Where(l => l.Text is "▲" or "▼").ToList();
        MacLineValues[] values = MacLinesHelper.Compute(candles);

        // Count the crossings the lines themselves show, and check every marker against them. The
        // crossing only needs the two EMAs, not the whole cloud: the slow SMA takes 150 candles to
        // start and their signal does not wait for it. The STRATEGY does - it wants all four lines
        // before it evaluates anything - so during that warm-up the chart can show a cross that no
        // signal was ever produced for.
        int crossings = 0;
        var marked = new HashSet<long>(labels.Select(l => l.Time));
        for (int i = 1; i < candles.Count; i++)
        {
            if (values[i].EmaFast == null || values[i].EmaSecond == null
                || values[i - 1].EmaFast == null || values[i - 1].EmaSecond == null)
                continue;
            bool above = values[i].EmaFast!.Value > values[i].EmaSecond!.Value;
            bool wasAbove = values[i - 1].EmaFast!.Value > values[i - 1].EmaSecond!.Value;
            if (above == wasAbove)
                continue;

            crossings++;
            long time = CandleTime.AlignFromDateTime(candles[i].Date, interval.Duration).ToUnixSeconds();
            Assert.IsTrue(marked.Contains(time), "crossing at candle " + i + " carries no marker");
            var label = labels.First(l => l.Time == time);
            Assert.AreEqual(above ? "▲" : "▼", label.Text, "wrong side at candle " + i);
        }

        Assert.IsTrue(crossings > 2, "the series should cross a few times, found " + crossings);
        Assert.AreEqual(crossings, labels.Count, "a marker was drawn without a crossing");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  Entering on the close crossing the second line
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>Only this trigger on, so nothing else can account for the signal.</summary>
    private static void OnlyTheSecondLineCross()
    {
        MacSettings settings = MacPlugin.Settings;
        settings.EntryOnBreakMarker = false;
        settings.EntryOnOpenMarker = false;
        settings.EntryOnCrossMarker = false;
        settings.EntryOnCloseMarker = true;
    }


    /// <summary>
    /// A cloud pointing DOWN and stacked down - fast under second under medium under slow - which is
    /// what the "Close Short" marker asks for. The candles close at 100 by default, so the
    /// second line is put at 98.5 to keep the close above it until a test moves it.
    /// </summary>
    private static void CloudStackedDown(MacCandleData[] mac)
    {
        foreach (MacCandleData one in mac)
        {
            one.EmaFast = 98.0;
            one.EmaSecond = 98.5;
            one.SmaMedium = 99.0;
            one.SmaSlow = 99.5;
        }
    }


    /// <summary>The mirror: fast over second over medium over slow, what "Close Long" asks for.</summary>
    private static void CloudStackedUp(MacCandleData[] mac)
    {
        foreach (MacCandleData one in mac)
        {
            one.EmaFast = 102.0;
            one.EmaSecond = 101.5;
            one.SmaMedium = 101.0;
            one.SmaSlow = 100.5;
        }
    }


    /// <summary>
    /// the strategy draws "Close Short" when the close crosses UP through the second line while
    /// the cloud still points and stacks down. Read as an entry that is a LONG: what closes a short
    /// opens a long.
    /// </summary>
    [TestMethod]
    public void ACloseCrossingUpThroughTheSecondLine_IsALong()
    {
        OnlyTheSecondLineCross();
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: CloudStackedDown,
            shapeCandles: candles =>
            {
                candles[1].Close = 98m;     // under the second line, which sits at 98.5
                candles[0].Close = 99m;     // and through it, without reaching the level at 101
            });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "close crossed over the second line");
    }


    /// <summary>The mirror: the close falling through the second line opens a short.</summary>
    [TestMethod]
    public void ACloseCrossingDownThroughTheSecondLine_IsAShort()
    {
        OnlyTheSecondLineCross();
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough,
            shape: CloudStackedUp,
            shapeCandles: candles =>
            {
                candles[1].Close = 102m;    // above the second line, which sits at 101.5
                candles[0].Close = 101m;
            });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "close crossed under the second line");
    }


    /// <summary>
    /// It fires ONLY while the cloud still points the other way, because that is what the marker
    /// asks: Close Short is drawn to close a short, so the cloud is by definition still pointing
    /// down. With the cloud already pointing up the indicator draws nothing, and until 30 September
    /// 2026 the signal fired there anyway - WDCUSDT on six hours showed it.
    /// </summary>
    [TestMethod]
    public void ACloseCrossingWithTheCloudAlreadyOurWay_IsNoSignal()
    {
        OnlyTheSecondLineCross();
        // The default series: fast over second over medium over slow, a cloud pointing UP.
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shapeCandles: candles =>
        {
            candles[1].Close = 98m;
            candles[0].Close = 99m;
        });

        Assert.IsFalse(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "the close stayed on its side of the second line");
    }


    /// <summary>
    /// The cloud pointing down is not enough on its own: the marker wants the whole stack, second
    /// under medium under slow. A third line that has already given way makes the crossing noise.
    /// </summary>
    [TestMethod]
    public void ACloseCrossingWithTheCloudUnstacked_IsNoSignal()
    {
        OnlyTheSecondLineCross();
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                CloudStackedDown(mac);
                foreach (MacCandleData one in mac)
                    one.SmaMedium = 97.0;   // the third line under the second: not stacked down
            },
            shapeCandles: candles =>
            {
                candles[1].Close = 98m;
                candles[0].Close = 99m;
            });

        Assert.IsFalse(algorithm.IsSignal(), algorithm.ExtraText);
    }


    /// <summary>A close that stays on its own side of the line is nothing.</summary>
    [TestMethod]
    public void ACloseThatStaysUnderTheSecondLine_IsNoSignal()
    {
        OnlyTheSecondLineCross();
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: CloudStackedDown,
            shapeCandles: candles =>
            {
                candles[1].Close = 98m;
                candles[0].Close = 98.2m;   // still under the second line at 98.5
            });

        Assert.IsFalse(algorithm.IsSignal());
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The break
    // ═══════════════════════════════════════════════════════════════════════

    // ═══════════════════════════════════════════════════════════════════════
    //  The cloud
    // ═══════════════════════════════════════════════════════════════════════

    [TestMethod]
    public void ACloudPointingTheOtherWay_IsNoSignal()
    {
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                foreach (var t in mac)
                {
                    t.EmaFast = 98;
                    t.EmaSecond = 99;
                }
            },
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "cloud points down");
    }


    [TestMethod]
    public void APriceInsideTheCloud_IsNoSignal()
    {
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                // The cloud still points up, but it sits AROUND the breaking candle.
                foreach (var t in mac)
                {
                    t.EmaFast = 103;
                    t.EmaSecond = 101.5;
                    t.SmaMedium = 101;
                    t.SmaSlow = 100.5;
                }
            },
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "not above the cloud");
    }


    [TestMethod]
    public void ACloudNarrowerThanTheMinimum_IsNoSignal()
    {
        MacPlugin.Settings.MinimumCloudWidthPercentage = 2m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shapeCandles: candles => candles[0].Close = 102m);

        // The default cloud is 99 against 98, which on a price of 102 is under 1%.
        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "cloud only");
    }


    [TestMethod]
    public void ANarrowingCloud_IsNoSignalWhenWideningIsAsked()
    {
        MacPlugin.Settings.RequireCloudWidening = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                // Wider on the previous candle than on the one in hand: the cloud of the series is
                // 99 down to 97, this one runs 99 down to 96.
                mac[1].EmaFast = 99;
                mac[1].SmaSlow = 96;
            },
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "cloud narrowing");
    }


    [TestMethod]
    public void AWideningCloud_IsALong()
    {
        MacPlugin.Settings.RequireCloudWidening = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                // Narrower on the previous candle: 99 down to 98 against the 99 down to 97 of the
                // series, so the cloud is opening up on the candle in hand.
                mac[1].EmaFast = 99;
                mac[1].SmaSlow = 98;
            },
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "widening");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The cloud cross - the second trigger, "Open Long"/"Open Short"
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The cross fires on its own, without a level being broken: the price stays at 100 and there is
    /// a resistance at 101 that nobody touches.
    /// </summary>
    [TestMethod]
    public void TheCloudCrossingUp_IsALongOfItsOwn()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnOpenMarker = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            // The cloud pointed DOWN on the candle before, so the candle in hand is the cross.
            mac[1].EmaFast = 98;
            mac[1].EmaSecond = 99;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "cloud crossed up");
    }


    [TestMethod]
    public void TheCloudCrossingDown_IsAShortOfItsOwn()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnOpenMarker = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough, shape: mac =>
        {
            mac[1].EmaFast = 102;
            mac[1].EmaSecond = 101;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "cloud crossed down");
    }


    /// <summary>
    /// A cloud that already pointed our way has not crossed. Without this the cross trigger would
    /// fire on every candle of a trend instead of at its start.
    /// </summary>
    [TestMethod]
    public void ACloudThatAlreadyPointedThisWay_IsNoCross()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnOpenMarker = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "no cross");
    }


    /// <summary>
    /// The price sits ON the cloud at a cross, so "price outside the cloud" - which is on by
    /// default - must not apply to that trigger, or it would never fire.
    /// </summary>
    [TestMethod]
    public void ACrossFiresEvenWithPriceOutsideTheCloudSwitchedOn()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnOpenMarker = true;
        MacPlugin.Settings.RequirePriceOutsideCloud = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            // A cloud AROUND the price: the cross is there, the price is not above it.
            mac[0].EmaFast = 101;
            mac[0].EmaSecond = 99.5;
            mac[1].EmaFast = 99;
            mac[1].EmaSecond = 101;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
    }


    [TestMethod]
    public void WithBothTriggersOff_NothingFires()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnOpenMarker = false;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "no signal marker");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The fast/slow cross - the fast line against the SLOW line, not the second
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// A far rarer, bigger crossing than the Open marker: the fast line through the SLOW line
    /// directly. Fires on its own, without any of the other triggers switched on.
    /// </summary>
    [TestMethod]
    public void TheFastSlowCrossUp_IsALongOfItsOwn()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnFastSlowCross = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            // The default series has the fast line at 99 against a slow line of 97; putting the
            // candle before UNDER the slow line makes the candle in hand the crossing.
            mac[1].EmaFast = 96;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "fast line crossed over the slow line");
    }


    /// <summary>The mirror: the fast line falling through the slow line is a short.</summary>
    [TestMethod]
    public void TheFastSlowCrossDown_IsAShortOfItsOwn()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnFastSlowCross = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough, shape: mac =>
        {
            // The default short series has the fast line at 101 against a slow line of 103.
            mac[1].EmaFast = 104;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "fast line crossed under the slow line");
    }


    /// <summary>
    /// The whole point of this trigger, the same reason the line cross and the close cross are
    /// exempt from the cloud gate: it fires even while the Open marker's own cloud (fast against
    /// the SECOND line) still points the other way, because this crossing defines a side of its
    /// own rather than being confirmed by that cloud.
    /// </summary>
    [TestMethod]
    public void TheFastSlowCrossFiresEvenWithTheOpenMarkerCloudAgainstIt()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnFastSlowCross = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            foreach (var t in mac)
            {
                t.EmaFast = 99;
                t.EmaSecond = 100;  // fast under second: the Open marker's cloud points DOWN
                t.SmaMedium = 98;
                t.SmaSlow = 97;     // the fast line is still above the slow line, though
            }
            mac[1].EmaFast = 96;    // under the slow line on the candle before: this is the cross
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "fast line crossed over the slow line");
    }


    /// <summary>A fast line that already stood on its side of the slow line has not crossed.</summary>
    [TestMethod]
    public void AFastLineThatAlreadyStoodOverTheSlowLine_IsNoFastSlowCross()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnFastSlowCross = true;
        // The default series: fast (99) over slow (97) on every candle, so nothing crosses.
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "stayed on its side of the slow line");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The projected fast/slow cross - one candle before TheFastSlowCross above
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The gap has not closed yet (fast still under slow on both candles), but it closed fast
    /// enough that half of the last candle's own speed already reaches zero.
    /// </summary>
    [TestMethod]
    public void AGapClosingFastEnough_IsAProjectedCrossUp()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnProjectedCross = true;
        MacPlugin.Settings.ProjectedCrossFactor = 0.5m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            mac[1].EmaFast = 92;   // gap two candles ago: 92 - 97 = -5
            mac[0].EmaFast = 96;   // gap now: 96 - 97 = -1, still under, but closing by 4
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "fast line projected to cross over the slow line");
    }


    /// <summary>The mirror: a gap above the slow line closing fast enough projects a short.</summary>
    [TestMethod]
    public void AGapClosingFastEnough_IsAProjectedCrossDown()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnProjectedCross = true;
        MacPlugin.Settings.ProjectedCrossFactor = 0.5m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough, shape: mac =>
        {
            mac[1].EmaFast = 108;  // gap two candles ago: 108 - 103 = +5
            mac[0].EmaFast = 104;  // gap now: 104 - 103 = +1, still over, but closing by 4
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "fast line projected to cross under the slow line");
    }


    /// <summary>
    /// A gap already crossed is the confirmed cross's case, not this one - the projected trigger
    /// only looks at candles where the fast line has NOT reached the slow line yet.
    /// </summary>
    [TestMethod]
    public void AGapAlreadyCrossed_IsNoProjectedCross()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnProjectedCross = true;
        // The default series: fast (99) over slow (97) on every candle - already crossed.
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "the projected gap does not reach the slow line next candle");
    }


    /// <summary>A gap closing too slowly, even while still open, does not project a cross.</summary>
    [TestMethod]
    public void AGapClosingTooSlowly_IsNoProjectedCross()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnProjectedCross = true;
        MacPlugin.Settings.ProjectedCrossFactor = 0.5m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            // The second line is put under the fast line here only so the cloud gate (which is
            // about the OPEN marker's cloud, a different pair of lines) does not mask the fast/slow
            // gap this test is actually about.
            mac[0].EmaSecond = 90;
            mac[1].EmaFast = 94;   // gap two candles ago: 94 - 97 = -3
            mac[0].EmaFast = 93;   // gap now: 93 - 97 = -4, widening, not closing at all
        });

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "the projected gap does not reach the slow line next candle");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The fast line's own momentum - a band around the fast/slow cross
    // ═══════════════════════════════════════════════════════════════════════

    [TestMethod]
    public void AFastLineSlopeBelowTheMinimum_IsNoSignal()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnFastSlowCross = true;
        MacPlugin.Settings.MinimumFastLineSlopePercentage = 4m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            mac[1].EmaFast = 96;
            foreach (var t in mac)
                t.FastSlopePercentage = 2.0;
        });

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "fast line only 2.00%");
    }


    [TestMethod]
    public void AFastLineSlopeAboveTheMaximum_IsNoSignal()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnFastSlowCross = true;
        MacPlugin.Settings.MinimumFastLineSlopePercentage = 4m;
        MacPlugin.Settings.MaximumFastLineSlopePercentage = 12.5m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            mac[1].EmaFast = 96;
            foreach (var t in mac)
                t.FastSlopePercentage = 15.0;
        });

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "already past the 12.5% maximum");
    }


    [TestMethod]
    public void AFastLineSlopeInsideTheBand_IsALong()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnFastSlowCross = true;
        MacPlugin.Settings.MinimumFastLineSlopePercentage = 4m;
        MacPlugin.Settings.MaximumFastLineSlopePercentage = 12.5m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            mac[1].EmaFast = 96;
            foreach (var t in mac)
                t.FastSlopePercentage = 8.0;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "fast line 8.00%");
    }


    /// <summary>A short wants the fast line falling by that same amount - the band is direction aware.</summary>
    [TestMethod]
    public void AFastLineSlopeInsideTheBand_IsAShort()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnFastSlowCross = true;
        MacPlugin.Settings.MinimumFastLineSlopePercentage = 4m;
        MacPlugin.Settings.MaximumFastLineSlopePercentage = 12.5m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough, shape: mac =>
        {
            mac[1].EmaFast = 104;
            foreach (var t in mac)
                t.FastSlopePercentage = -8.0;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "fast line 8.00%");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The springboard bounce - the pullback entry
    // ═══════════════════════════════════════════════════════════════════════

    // ═══════════════════════════════════════════════════════════════════════
    //  The line cross - the second line through the third
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The second line closing above the third is the cross. It is its own trigger, so no level has
    /// to give way and the price may sit anywhere.
    /// </summary>
    [TestMethod]
    public void TheSecondLineClosingOverTheThird_IsALong()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnCrossMarker = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                // The candle before still had the second line under the third.
                mac[1].EmaSecond = 97.5;
            });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "second line crossed over the third");
    }


    /// <summary>
    /// The whole point of this trigger: it fires while the cloud still points the OTHER way. The
    /// second line gives way before the fast one does, and a test for the cloud first would make
    /// the trigger unreachable - which is exactly what happened on 22-09-2026 before this test.
    /// </summary>
    [TestMethod]
    public void TheLineCrossFiresWhileTheCloudStillPointsDown()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnCrossMarker = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                mac[1].EmaSecond = 97.5;
                // The fast line under the second one: the cloud of a short, not of a long.
                mac[0].EmaFast = 98.2;
            });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
    }


    /// <summary>Two lines that stay on their own side of each other are no cross.</summary>
    [TestMethod]
    public void TwoLinesThatDoNotMeet_AreNoLineCross()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnCrossMarker = true;
        // The default series has the second line above the third on BOTH candles.
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "stayed on its side of the third");
    }


    /// <summary>The short side, mirrored: the second line closing under the third.</summary>
    [TestMethod]
    public void TheSecondLineClosingUnderTheThird_IsAShort()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnCrossMarker = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough,
            shape: mac =>
            {
                // The candle before still had the second line over the third.
                mac[1].EmaSecond = 102.5;
            });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "second line crossed under the third");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The slow line - the trend filter
    // ═══════════════════════════════════════════════════════════════════════

    [TestMethod]
    public void ASlowLineThatIsNotRisingEnough_IsNoLong()
    {
        MacPlugin.Settings.MinimumSlowLineSlopePercentage = 1m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                foreach (var t in mac)
                    t.SlowSlopePercentage = 0.2;
            },
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "slow line only 0.20%");
    }


    [TestMethod]
    public void ARisingSlowLine_LetsTheLongThrough()
    {
        MacPlugin.Settings.MinimumSlowLineSlopePercentage = 1m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shape: mac =>
            {
                foreach (var t in mac)
                    t.SlowSlopePercentage = 2.5;
            },
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "slow line 2.50%");
    }


    /// <summary>A short wants the slow line pointing DOWN by that same amount.</summary>
    [TestMethod]
    public void ARisingSlowLine_IsNoShort()
    {
        MacPlugin.Settings.MinimumSlowLineSlopePercentage = 1m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough,
            shape: mac =>
            {
                foreach (var t in mac)
                    t.SlowSlopePercentage = 2.5;
            },
            shapeCandles: candles => candles[0].Close = 98m);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "slow line 2.50%");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The volume filter - "volume MA x factor"
    // ═══════════════════════════════════════════════════════════════════════

    [TestMethod]
    public void ACandleWithoutTheVolumeSpike_IsNoSignal()
    {
        MacPlugin.Settings.UseVolumeFilter = true;
        MacPlugin.Settings.VolumeMultiplier = 3m;
        MacPlugin.Settings.VolumeAverageCandles = 5;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shapeCandles: candles => candles[0].Close = 102m);

        // Every candle trades 100, so the ratio is 1.00x against the 3x asked.
        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "volume 1.00x the average");
    }


    [TestMethod]
    public void ACandleWithTheVolumeSpike_IsALong()
    {
        MacPlugin.Settings.UseVolumeFilter = true;
        MacPlugin.Settings.VolumeMultiplier = 3m;
        MacPlugin.Settings.VolumeAverageCandles = 5;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shapeCandles: candles =>
        {
            candles[0].Close = 102m;
            candles[0].Volume = 400m;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "volume 4.00x");
    }


    /// <summary>
    /// The signal candle is left out of its own average: with it included, a spike of four times the
    /// volume over five candles would read as less than four.
    /// </summary>
    [TestMethod]
    public void TheSignalCandleIsNotPartOfItsOwnAverage()
    {
        MacPlugin.Settings.UseVolumeFilter = true;
        MacPlugin.Settings.VolumeMultiplier = 4m;
        MacPlugin.Settings.VolumeAverageCandles = 5;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shapeCandles: candles =>
        {
            candles[0].Close = 102m;
            candles[0].Volume = 400m;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "volume 4.00x");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The stop behind the level, the take profit at a stop multiple, the limit entry
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// A long breaks the resistance at 101 with a close of 102. Every candle ranges 1.00, so the
    /// average true range is 1.00 and half of it puts the stop at 100.50: 1.50 under 102 is 1.47%.
    /// The take profit at twice the stop is 2.94%.
    /// </summary>
    [TestMethod]
    public void TheStopSitsHalfAnAtrUnderTheBrokenLevel()
    {
        MacPlugin.Settings.StopBehindLevel = true;
        MacPlugin.Settings.StopLevelMarginAtr = 0.5m;
        MacPlugin.Settings.StopAtrLength = 5;
        MacPlugin.Settings.TakeProfitStopMultiple = 2m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        Assert.AreEqual(1.47m, algorithm.OverrideSlPercentage);
        Assert.AreEqual(2.94m, algorithm.OverrideProfitPercentage);
        Assert.IsNull(algorithm.OverrideSignalPrice, "the entry stays at the close");
    }


    /// <summary>
    /// Without a level behind the close the ATR stop takes over: the resistance at 101 is above a
    /// close of 100 that broke nothing, so there is no level to put the stop behind.
    /// </summary>
    [TestMethod]
    public void WithoutALevelBehindTheEntry_TheAtrStopApplies()
    {
        MacPlugin.Settings.EntryOnBreakMarker = false;
        MacPlugin.Settings.EntryOnOpenMarker = true;
        MacPlugin.Settings.StopBehindLevel = true;
        MacPlugin.Settings.StopAtrMultiplier = 2m;
        MacPlugin.Settings.StopAtrLength = 5;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            mac[1].EmaFast = 98;
            mac[1].EmaSecond = 99;
        });

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        // Two ranges of 1.00 on a close of 100: 2%.
        Assert.AreEqual(2.00m, algorithm.OverrideSlPercentage);
        StringAssert.Contains(algorithm.ExtraText, "2x ATR");
    }


    /// <summary>A take profit multiple without a stop of the signal leaves the trader's grid alone.</summary>
    [TestMethod]
    public void ATakeProfitMultipleWithoutAStop_LeavesTheTakeProfitToTheTrader()
    {
        MacPlugin.Settings.TakeProfitStopMultiple = 2m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shapeCandles: candles => candles[0].Close = 102m);

        Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
        Assert.IsNull(algorithm.OverrideSlPercentage);
        Assert.IsNull(algorithm.OverrideProfitPercentage);
    }


    /// <summary>
    /// A limit entry on the level waits at the broken resistance of 101, and the stop is measured
    /// from THERE: 100.50 is 0.50 under 101, which is 0.50%, and twice that is the take profit.
    /// </summary>
    [TestMethod]
    public void ALimitEntryOnTheLevel_WaitsAtTheRetestAndMeasuresTheStopFromThere()
    {
        CryptoOrderType before = GlobalData.Settings.Trading.EntryOrderType;
        try
        {
            GlobalData.Settings.Trading.EntryOrderType = CryptoOrderType.Limit;
            MacPlugin.Settings.LimitEntryPrice = MacEntryPrice.Level;
            MacPlugin.Settings.StopBehindLevel = true;
            MacPlugin.Settings.StopLevelMarginAtr = 0.5m;
            MacPlugin.Settings.StopAtrLength = 5;
            MacPlugin.Settings.TakeProfitStopMultiple = 2m;
            var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
                shapeCandles: candles => candles[0].Close = 102m);

            Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
            Assert.AreEqual(101m, algorithm.OverrideSignalPrice);
            Assert.AreEqual(0.50m, algorithm.OverrideSlPercentage);
            Assert.AreEqual(1.00m, algorithm.OverrideProfitPercentage);
        }
        finally
        {
            GlobalData.Settings.Trading.EntryOrderType = before;
        }
    }


    /// <summary>
    /// A market entry ignores the limit price: handing it over would size the entry on the level
    /// while the order fills at the market.
    /// </summary>
    [TestMethod]
    public void AMarketEntry_IgnoresTheLimitPrice()
    {
        CryptoOrderType before = GlobalData.Settings.Trading.EntryOrderType;
        try
        {
            GlobalData.Settings.Trading.EntryOrderType = CryptoOrderType.Market;
            MacPlugin.Settings.LimitEntryPrice = MacEntryPrice.SecondLine;
            var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
                shapeCandles: candles => candles[0].Close = 102m);

            Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
            Assert.IsNull(algorithm.OverrideSignalPrice);
            StringAssert.Contains(algorithm.ExtraText, "the entry order type is not Limit");
        }
        finally
        {
            GlobalData.Settings.Trading.EntryOrderType = before;
        }
    }


    /// <summary>A short waits at the second line ABOVE the close: 101.5 over a close of 98.</summary>
    [TestMethod]
    public void AShortLimitOnTheSecondLine_WaitsAboveTheClose()
    {
        CryptoOrderType before = GlobalData.Settings.Trading.EntryOrderType;
        try
        {
            GlobalData.Settings.Trading.EntryOrderType = CryptoOrderType.Limit;
            MacPlugin.Settings.LimitEntryPrice = MacEntryPrice.SecondLine;
            var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough,
                shapeCandles: candles => candles[0].Close = 98m);

            Assert.IsTrue(algorithm.IsSignal(), algorithm.ExtraText);
            Assert.AreEqual(101.5m, algorithm.OverrideSignalPrice);
        }
        finally
        {
            GlobalData.Settings.Trading.EntryOrderType = before;
        }
    }


    [TestMethod]
    public void TheNearestLevelBehind_IsTheClosestOnTheProtectedSide()
    {
        Assert.AreEqual(101m, MacPriceLevels.NearestLevelBehind(CryptoTradeSide.Long, 102m, 101, 95));
        Assert.AreEqual(95m, MacPriceLevels.NearestLevelBehind(CryptoTradeSide.Long, 100m, 101, 95));
        Assert.IsNull(MacPriceLevels.NearestLevelBehind(CryptoTradeSide.Long, 100m, 101, null));
        Assert.AreEqual(99m, MacPriceLevels.NearestLevelBehind(CryptoTradeSide.Short, 98m, 105, 99));
        Assert.IsNull(MacPriceLevels.NearestLevelBehind(CryptoTradeSide.Long, 101m, 101, null));
        Assert.AreEqual(101m, MacPriceLevels.NearestLevelBehind(CryptoTradeSide.Long, 101m, 101, null, true));
    }


    [TestMethod]
    public void TheStopBehindTheLevel_IsMeasuredTheWayTheTraderPlacesIt()
    {
        // Long: entry 100, level 95, margin 1 -> stop 94 -> 6%.
        Assert.AreEqual(6m, MacPriceLevels.StopPercentageBehindLevel(CryptoTradeSide.Long, 100m, 95m, 1m));
        // Short: entry 100, level 105, margin 1 -> stop 106 -> 6%.
        Assert.AreEqual(6m, MacPriceLevels.StopPercentageBehindLevel(CryptoTradeSide.Short, 100m, 105m, 1m));
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The RSI filter
    // ═══════════════════════════════════════════════════════════════════════

    [TestMethod]
    public void AnRsiUnderTheMinimum_IsNoLong()
    {
        MacPlugin.Settings.UseRsiFilter = true;
        MacPlugin.Settings.RsiLongMinimum = 55m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough,
            shapeCandles: candles => candles[0].Close = 102m,
            shapeData: data => data[0].Rsi = 45.0);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "under the minimum");
    }


    [TestMethod]
    public void AnRsiAboveTheMaximum_IsNoShort()
    {
        MacPlugin.Settings.UseRsiFilter = true;
        MacPlugin.Settings.RsiShortMaximum = 45m;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Short, Enough,
            shapeCandles: candles => candles[0].Close = 98m,
            shapeData: data => data[0].Rsi = 55.0);

        Assert.IsFalse(algorithm.IsSignal());
        StringAssert.Contains(algorithm.ExtraText, "above the maximum");
    }


    // ═══════════════════════════════════════════════════════════════════════
    //  The exit
    // ═══════════════════════════════════════════════════════════════════════

    [TestMethod]
    public void TheCloudFlippingAgainstTheposition_IsAnExit()
    {
        MacPlugin.Settings.ExitOnCloudFlip = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            mac[0].EmaFast = 98;
            mac[0].EmaSecond = 99;
        });

        Assert.IsTrue(algorithm.IsExitSignal(), algorithm.ExtraText);
        StringAssert.Contains(algorithm.ExtraText, "flipped down");
    }


    [TestMethod]
    public void ACloudStillOnOurSide_IsNoExit()
    {
        MacPlugin.Settings.ExitOnCloudFlip = true;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough);

        Assert.IsFalse(algorithm.IsExitSignal());
        StringAssert.Contains(algorithm.ExtraText, "still points our way");
    }


    [TestMethod]
    public void AFlipThatDoesNotHold_IsNoExitWhenConfirmationIsAsked()
    {
        MacPlugin.Settings.ExitOnCloudFlip = true;
        MacPlugin.Settings.ExitConfirmationCandles = 2;
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough, shape: mac =>
        {
            // Against us on the candle in hand, still our way on the one before it.
            mac[0].EmaFast = 98;
            mac[0].EmaSecond = 99;
        });

        Assert.IsFalse(algorithm.IsExitSignal());
        StringAssert.Contains(algorithm.ExtraText, "not held");
    }


    /// <summary>The exit costs the monitor nothing while it is switched off.</summary>
    [TestMethod]
    public void TheExitIsOffByDefault()
    {
        var (algorithm, _, _) = MakeSeries(CryptoTradeSide.Long, Enough);

        Assert.IsFalse(algorithm.HasExitSignal);
        Assert.IsFalse(algorithm.IsExitSignal());
    }
}


/// <summary>
/// The pivot levels MAC breaks through, as the indicator extension produces them. The EMAs come
/// from the shared registry and are Skender's; the pivots are ours, so they are what these tests
/// pin down: WHEN a level is confirmed, which price it carries, and how old it says it is.
/// </summary>
[DoNotParallelize]
[TestClass]
public class MacIndicatorExtensionTests : TestBase
{
    [TestInitialize]
    public void Setup() => InitTestSession();

    [TestCleanup]
    public void Restore()
    {
        MacSettings fresh = new();
        MacPlugin.Settings.PivotLeftCandles = fresh.PivotLeftCandles;
        MacPlugin.Settings.PivotRightCandles = fresh.PivotRightCandles;
        MacPlugin.Settings.FastLineLookbackCandles = fresh.FastLineLookbackCandles;
    }


    /// <summary>
    /// Feeds the highs given (the lows are kept flat under them) and returns what the extension
    /// wrote into the candle data of the LAST candle.
    /// </summary>
    private static MacCandleData? Feed(decimal[] highs, int left, int right)
    {
        MacPlugin.Settings.PivotLeftCandles = left;
        MacPlugin.Settings.PivotRightCandles = right;

        MacIndicatorExtension extension = new();
        extension.Init(new IndicatorRegistry(500));

        DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < highs.Length; i++)
        {
            decimal high = highs[i];
            extension.OnCandleAdded(new Quote(start.AddMinutes(5 * i), high - 1m, high, 1m, high - 1m, 10m));
        }

        CryptoData data = new();
        extension.FillData(data);
        return data.GetPluginData<MacCandleData>();
    }


    /// <summary>
    /// A pivot high is the candle that is higher than the candles on both sides of it, and it is
    /// only known once the right-hand candles are in - which is why its age can never be under
    /// PivotRightCandles.
    /// </summary>
    [TestMethod]
    public void ThePeakBecomesTheLevel_OnceItsRightHandCandlesAreIn()
    {
        // Index 2 is the peak; with left = right = 2 it is confirmed at index 4.
        decimal[] highs = [100, 101, 110, 102, 100, 99, 98];
        MacCandleData? mac = Feed(highs, left: 2, right: 2);

        Assert.IsNotNull(mac);
        Assert.AreEqual(110.0, mac!.PivotHigh);
        // The newest candle is index 6, the peak index 2.
        Assert.AreEqual(4, mac.PivotHighAge);
    }


    /// <summary>A peak without its right-hand candles yet is not a level.</summary>
    [TestMethod]
    public void APeakWithoutItsRightHandCandles_IsNotALevelYet()
    {
        decimal[] highs = [100, 101, 110, 102];
        MacCandleData? mac = Feed(highs, left: 2, right: 2);

        Assert.IsNull(mac?.PivotHigh);
    }


    /// <summary>
    /// The four lengths are a set: EMA(20), EMA(40), SMA(50) and SMA(150) on the close together are
    /// what this strategy is, and a run that wants a faster or slower cloud scales all four in
    /// proportion. Changing one default on its own makes it a different strategy, so this test is
    /// here to make that a deliberate act.
    /// </summary>
    [TestMethod]
    public void TheFourLineLengthsAreTheDefaults()
    {
        MacSettings fresh = new();

        Assert.AreEqual(20, fresh.FastEmaLength, "fast line is EMA(20)");
        Assert.AreEqual(40, fresh.SecondEmaLength, "second line is EMA(40)");
        Assert.AreEqual(50, fresh.MediumSmaLength, "third line is SMA(50)");
        Assert.AreEqual(150, fresh.SlowSmaLength, "slow line is SMA(150)");
        Assert.AreEqual(MacSpeed.Standard, fresh.Speed, "and the speed they belong to");
    }


    /// <summary>
    /// The three speeds, each measured off its status line and fitted
    /// against our own candles to the cent. The first line does not move.
    /// </summary>
    [TestMethod]
    public void EachSpeedHasTheLengthsMeasuredOffMaCloud()
    {
        MacSettings settings = new() { Speed = MacSpeed.Standard };
        Assert.AreEqual((20, 40, 50, 150), settings.Lines(), "Standard");

        settings.Speed = MacSpeed.Fast;
        Assert.AreEqual((20, 30, 40, 80), settings.Lines(), "Fast");

        settings.Speed = MacSpeed.Slow;
        Assert.AreEqual((20, 50, 100, 200), settings.Lines(), "Slow");
    }


    /// <summary>
    /// Choosing a speed may NOT write the four numbers: a setting that quietly changes another one
    /// is how a strategy ends up with a state nobody set. Only Custom reads them.
    /// </summary>
    [TestMethod]
    public void TheSpeedLeavesTheFourNumbersAlone()
    {
        MacSettings settings = new()
        {
            Speed = MacSpeed.Slow,
            FastEmaLength = 9,
            SecondEmaLength = 21,
            MediumSmaLength = 34,
            SlowSmaLength = 55,
        };

        Assert.AreEqual((20, 50, 100, 200), settings.Lines(), "the preset decides");
        Assert.AreEqual(9, settings.FastEmaLength, "and the numbers are untouched");
        Assert.AreEqual(55, settings.SlowSmaLength, "all four of them");

        settings.Speed = MacSpeed.Custom;
        Assert.AreEqual((9, 21, 34, 55), settings.Lines(), "until the speed hands over to them");
    }


    /// <summary>
    /// The chart overlay computes the same lines a second time, over a whole candle list instead of
    /// one candle at a time. Two paths to the same numbers drift apart sooner or later, so this
    /// holds them together: feed one series through both and compare every candle.
    /// <para>
    /// The pivots have to match exactly - it is the same rule written twice. The moving averages are
    /// allowed a hair of difference, because one side is Skender's incremental hub and the other its
    /// batch calculation.
    /// </para>
    /// </summary>
    [TestMethod]
    public void TheOverlayAndTheStrategySeeTheSameLines()
    {
        // A wave with a rising floor, so there are pivots of both kinds and the averages move.
        var candles = new List<CryptoCandle>();
        for (int i = 0; i < 400; i++)
        {
            double wave = Math.Sin(i / 7.0) * 400 + Math.Sin(i / 3.0) * 120;
            decimal close = (decimal)(30000 + i * 25 + wave);
            candles.Add(new CryptoCandle
            {
                TickDecimals = 2,
                OpenTime = new CandleTime((uint)((i + 1) * 1440)),
                Open = close,
                High = close + 80m,
                Low = close - 80m,
                Close = close,
                Volume = 100m,
            });
        }

        MacLineValues[] overlay = MacLinesHelper.Compute(candles);

        MacIndicatorExtension extension = new();
        extension.Init(new IndicatorRegistry(500));
        for (int i = 0; i < candles.Count; i++)
        {
            extension.OnCandleAdded(candles[i]);
            CryptoData data = new();
            extension.FillData(data);
            MacCandleData? live = data.GetPluginData<MacCandleData>();

            Assert.AreEqual(overlay[i].PivotHigh, live?.PivotHigh, "pivot high at candle " + i);
            Assert.AreEqual(overlay[i].PivotLow, live?.PivotLow, "pivot low at candle " + i);

            if (overlay[i].HasCloud && live?.EmaFast != null)
            {
                Assert.AreEqual(overlay[i].EmaFast!.Value, live.EmaFast!.Value, 0.01, "fast ema at candle " + i);
                Assert.AreEqual(overlay[i].EmaSecond!.Value, live.EmaSecond!.Value, 0.01, "second ema at candle " + i);
                Assert.AreEqual(overlay[i].SmaMedium!.Value, live.SmaMedium!.Value, 0.01, "medium sma at candle " + i);
                Assert.AreEqual(overlay[i].SmaSlow!.Value, live.SmaSlow!.Value, 0.01, "slow sma at candle " + i);
            }
        }
    }


    /// <summary>A later, higher peak replaces the level; the older one is no longer the one to break.</summary>
    [TestMethod]
    public void ALaterPeakReplacesTheLevel()
    {
        decimal[] highs = [100, 101, 110, 102, 100, 105, 120, 106, 104];
        MacCandleData? mac = Feed(highs, left: 2, right: 2);

        Assert.AreEqual(120.0, mac?.PivotHigh);
    }


    /// <summary>
    /// The fast line's slope, read the same way the slow line's is: the value now against the one
    /// the lookback candles back, as a percentage of that older value. A steady rise reads positive.
    /// </summary>
    [TestMethod]
    public void TheFastLineSlopeIsThePercentMoveOverTheLookback()
    {
        MacPlugin.Settings.FastLineLookbackCandles = 5;
        MacIndicatorExtension extension = new();
        IndicatorRegistry registry = new(500);
        extension.Init(registry);

        DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        CryptoData? last = null;
        for (int i = 0; i < 200; i++)
        {
            Quote quote = new(start.AddMinutes(5 * i), 100m + i, 100m + i, 100m + i, 100m + i, 10m);
            // The EMA/SMA hubs chain off the registry's own QuoteHub, fed separately from the
            // extension's own bookkeeping - exactly how IntervalIndicatorHub.Add drives the two.
            registry.QuoteHub.Add(quote);
            extension.OnCandleAdded(quote);
            last = new CryptoData();
            extension.FillData(last);
        }

        MacCandleData? mac = last!.GetPluginData<MacCandleData>();
        Assert.IsNotNull(mac?.FastSlopePercentage);
        Assert.IsTrue(mac!.FastSlopePercentage > 0, "a steady rise should read as a positive slope");
    }
}
