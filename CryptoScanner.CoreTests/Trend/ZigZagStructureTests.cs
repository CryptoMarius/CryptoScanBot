using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.CoreTests.Trend;

/// <summary>
/// Does the ZigZag put its points where they belong? The other ZigZag tests pin what the indicator
/// gives today; these state what it should give, worked out by hand or by an independent check:
/// a swing has two less extreme candles on both sides, highs and lows alternate, of several highs (lows)
/// in a row only the highest (lowest) counts, and one candle may be both a high and a low.
/// <para>
/// Tests in the category "ZigZagDefect" fail on the indicator as it is on 30-12-2026: they are the proof
/// of a defect, not a broken test. See point 165 in .claude/analyse/openstaande-punten.md. None are left
/// since 31-12-2026, when the long flat top was solved as the last one.
/// </para>
/// </summary>
[TestClass]
public class ZigZagStructureTests : TestBase
{
    //private const string Defect = "ZigZagDefect";
    private const uint Start = 60_000;


    private static CryptoCandle Bar(int index, double high, double low) => new()
    {
        TickDecimals = 4,
        OpenTime = new CandleTime(Start + (uint)index * 60),
        Open = (decimal)(high + low) / 2,
        High = (decimal)high,
        Low = (decimal)low,
        Close = (decimal)(high + low) / 2,
        Volume = 1,
    };


    /// <summary>Straight legs between the given prices, <paramref name="steps"/> candles per leg: turning point n is candle n * steps.</summary>
    private static List<CryptoCandle> Path(int steps, params double[] prices) => Path(steps, 0.05, prices);

    private static List<CryptoCandle> Path(int steps, double halfRange, double[] prices)
    {
        List<CryptoCandle> candles = [Bar(0, prices[0] + halfRange, prices[0] - halfRange)];
        for (int leg = 1; leg < prices.Length; leg++)
        {
            for (int k = 1; k <= steps; k++)
            {
                double price = prices[leg - 1] + (prices[leg] - prices[leg - 1]) * k / steps;
                candles.Add(Bar(candles.Count, price + halfRange, price - halfRange));
            }
        }
        return candles;
    }

    private static void Add(List<CryptoCandle> candles, params double[] prices)
    {
        foreach (double price in prices)
            candles.Add(Bar(candles.Count, price + 0.05, price - 0.05));
    }


    /// <summary>One candle at a time and settled after each, as the live scanner does.</summary>
    private static ZigZagIndicator FeedLive(IEnumerable<CryptoCandle> candles, TrendType trendType, bool optimize = true)
    {
        ZigZagIndicator indicator = new(trendType, useHighLow: true) { UseOptimizing = optimize };
        foreach (CryptoCandle candle in candles)
        {
            indicator.Calculate(candle, batchProcess: true);
            indicator.FinishBatch();
        }
        return indicator;
    }

    private static int IndexOf(ZigZagResult point) => (int)((point.Candle.OpenTime.Minutes - Start) / 60);

    /// <summary>The points that present themselves as confirmed, e.g. "H5 L10 H15".</summary>
    private static string Points(ZigZagIndicator indicator)
        => string.Join(" ", indicator.ZigZagList.Where(p => !p.Dummy).Select(p => $"{p.PointType}{IndexOf(p)}"));

    /// <summary>What the strategies and the entry condition on the trend read as the last two confirmed pivots.</summary>
    private static CryptoTrendData Confirmed(ZigZagIndicator indicator)
    {
        CryptoTrendData data = new();
        TrendCalculator.WritePivotData(indicator, data);
        return data;
    }

    private static int IndexOf(CandleTime? time) => (int)((time!.Value.Minutes - Start) / 60);

    /// <summary>The last two confirmed pivots, oldest first, e.g. "L10 104.05 H15 112.05".</summary>
    private static string LastTwo(ZigZagIndicator indicator)
    {
        CryptoTrendData data = Confirmed(indicator);
        return FormattableString.Invariant($"{data.PrevPivotType}{IndexOf(data.PrevPivotTime)} {data.PrevPivotValue:0.00} ")
            + FormattableString.Invariant($"{data.LastPivotType}{IndexOf(data.LastPivotTime)} {data.LastPivotValue:0.00}");
    }


    // ─── Easy: textbook moves ────────────────────────────────────────────

    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Easy_CleanSwingsGiveEveryTurningPoint(TrendType trendType)
    {
        ZigZagIndicator indicator = FeedLive(Path(5, 100, 110, 104, 112, 106, 114, 108), trendType);
        Assert.AreEqual("H5 L10 H15 L20 H25", Points(indicator));
        Assert.AreEqual(CryptoTrendIndicator.Bullish, TrendInterval.InterpretZigZagPoints(indicator, null));
    }

    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Easy_TheMirrorImageGivesTheMirroredPoints(TrendType trendType)
    {
        ZigZagIndicator indicator = FeedLive(Path(5, 100, 90, 96, 88, 94, 86, 92), trendType);
        Assert.AreEqual("L5 H10 L15 H20 L25", Points(indicator));
        Assert.AreEqual(CryptoTrendIndicator.Bearish, TrendInterval.InterpretZigZagPoints(indicator, null));
    }

    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Easy_AStraightMoveAndAFlatMarketHaveNoPoints(TrendType trendType)
    {
        Assert.AreEqual("", Points(FeedLive(Path(30, 100, 130), trendType)), "straight up");
        Assert.AreEqual("", Points(FeedLive(Path(30, 130, 100), trendType)), "straight down");
        Assert.AreEqual("", Points(FeedLive(Path(30, 100, 100), trendType)), "flat");
        Assert.AreEqual("", Points(FeedLive(Path(6, 100, 106), trendType)), "fewer candles than the buffer holds");
    }

    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Easy_AHighNeedsTwoLowerCandlesAfterIt(TrendType trendType)
    {
        List<CryptoCandle> candles = Path(10, 100, 110);
        Add(candles, 109);
        Assert.AreEqual("", Points(FeedLive(candles, trendType)), "one lower candle is not enough");
        Add(candles, 108);
        Assert.AreEqual("H10", Points(FeedLive(candles, trendType)), "two lower candles confirm it");
    }


    // ─── Hard: allowed, but easy to get wrong ────────────────────────────

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public void Hard_EqualHighsAreOneHigh(int equal) => EqualHighsAreOneHigh(equal);

    private static void EqualHighsAreOneHigh(int equal)
    {
        List<CryptoCandle> candles = Path(10, 100, 109);
        for (int i = 0; i < equal; i++)
            Add(candles, 110);
        Add(candles, 109, 108, 107, 106);
        ZigZagIndicator indicator = FeedLive(candles, TrendType.Secondary);
        Assert.AreEqual(1, indicator.ZigZagList.Count, $"{equal} equal highs, points: {Points(indicator)}");
        Assert.AreEqual('H', indicator.ZigZagList[0].PointType);
        Assert.AreEqual(110.05, indicator.ZigZagList[0].Value, 1e-9);
    }

    /// <summary>The exception: a candle with long wicks to both sides is a high and a low at once.</summary>
    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Hard_OneCandleCanBeBothAHighAndALow(TrendType trendType)
    {
        List<CryptoCandle> candles = Path(5, 100, 110, 104, 112, 108);
        candles.Add(Bar(candles.Count, 116, 98)); // candle 21
        Add(candles, 108, 107.5, 107, 106.5);
        Assert.AreEqual("H5 L10 H15 L21 H21", Points(FeedLive(candles, trendType)));
    }

    /// <summary>Higher and higher highs without a low in between: only the last, highest one stays.</summary>
    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Hard_HighsInARowBecomeTheHighestOne(TrendType trendType)
    {
        List<CryptoCandle> candles = [];
        for (int i = 0; i < 24; i++)
        {
            double spike = i switch { 10 => 4, 14 => 6, 18 => 9, _ => 0 };
            candles.Add(Bar(i, 101 + i + spike, 100 + i));
        }
        Assert.AreEqual("H18", Points(FeedLive(candles, trendType)));
    }

    /// <summary>A small move back and forth (under 1%) just below the top is left out: the top itself is the highest and stays.</summary>
    [TestMethod]
    public void Hard_ASmallMoveBelowTheTopIsRemoved()
    {
        List<CryptoCandle> candles = Path(5, 100, 110, 109.5, 109.9, 104, 107);
        Assert.AreEqual("H5 L20", Points(FeedLive(candles, TrendType.Secondary)));
    }

    /// <summary>After a crash the last high is out of reach; the primary trend has to pick up the new, lower range.</summary>
    [TestMethod]
    public void Hard_AfterACrashThePrimaryTrendFollowsTheNewRange()
    {
        List<CryptoCandle> candles = Path(5, 100, 112, 104, 114, 70, 78, 72, 80, 75);
        Assert.AreEqual("H5 L10 H15 L20 H25 L30 H35", Points(FeedLive(candles, TrendType.Primary)));
    }

    /// <summary>
    /// The provisional breakout ("unnoticed BOS") may move the last high, but the next candle has to
    /// start from the confirmed one again. That is what ZigZagResult.Backup and Restore are for.
    /// </summary>
    [TestMethod]
    [DataRow(TrendType.Primary, "H5 L10 H15")]
    [DataRow(TrendType.Secondary, "H5 L10 H15 L17")] // that candle also confirms the low of candle 17
    public void Hard_AProvisionalHighIsTakenBackOnTheNextCandle(TrendType trendType, string expected)
    {
        List<CryptoCandle> candles = Path(5, 100, 110, 104, 112);
        Add(candles, 111, 110, 113);
        ZigZagIndicator indicator = FeedLive(candles, trendType);
        Assert.AreEqual(18, IndexOf(indicator.LastSwingHigh!), "the breakout has to count for the trend at once");

        indicator.Calculate(Bar(candles.Count, 111.05, 110.95), batchProcess: true);
        Assert.AreEqual(expected, Points(indicator), "before the edge is looked at again");
    }


    // ─── Unhappy flow: what goes wrong ───────────────────────────────────

    /// <summary>
    /// Until 30-12-2026 OptimizeList dropped the last two points of a small H-L-H (or L-H-L) and always
    /// kept the FIRST, also when the third was the more extreme one. The real top (bottom) disappeared.
    /// </summary>
    [TestMethod]
    public void Unhappy_ASmallMoveThatEndsHigherKeepsTheHighestHigh()
    {
        List<CryptoCandle> candles = Path(5, 100, 110, 109.5, 110.4, 104, 107);
        Assert.AreEqual("H15 L20", Points(FeedLive(candles, TrendType.Secondary)));
    }

    [TestMethod]
    public void Unhappy_ASmallMoveThatEndsLowerKeepsTheLowestLow()
    {
        List<CryptoCandle> candles = Path(5, 100, 90, 90.4, 89.7, 96, 93);
        Assert.AreEqual("L15 H20", Points(FeedLive(candles, TrendType.Secondary)));
    }

    /// <summary>The point in between can be the extreme one as well: here the high of candle 10 is the highest.</summary>
    [TestMethod]
    public void Unhappy_TheHighestHighInTheMiddleOfSmallMovesStays()
    {
        List<CryptoCandle> candles = Path(5, 105, 100, 100.8, 100.2, 100.7, 96, 99);
        Assert.AreEqual("L5 H10 L25", Points(FeedLive(candles, TrendType.Secondary)));
    }

    /// <summary>
    /// The same loss, now with a consequence: a lower low (103.45 after 103.55) and a lower high make a
    /// bearish trend, but with the lower low gone the trend stayed bullish.
    /// </summary>
    [TestMethod]
    public void Unhappy_ALostLowerLowHidesATrendChange()
    {
        List<CryptoCandle> candles = Path(5, 105, 110, 100, 112, 103.6, 114, 103.9, 104.4, 103.5, 110, 106);
        ZigZagIndicator indicator = FeedLive(candles, TrendType.Secondary);
        Assert.AreEqual(CryptoTrendIndicator.Bearish, TrendInterval.InterpretZigZagPoints(indicator, null), $"points: {Points(indicator)}");
    }

    /// <summary>
    /// BTCUSDT.PERP 1h, 22/23-04-2024 (UTC), the chart Marius rejected: the low before the high of
    /// 23-04 14:00 is 65750.0 at 12:00, not 65900.7 at 08:00.
    /// </summary>
    [TestMethod]
    public void Unhappy_TheBitcoinChartOf23April2024()
    {
        (double High, double Low)[] bars =
        [
            (66819.6, 66100.0), (66656.2, 66261.0), (66585.4, 66094.6), (66731.0, 66356.0), (66540.0, 66300.1), // 22-04 17:00
            (67200.0, 66490.9), (67222.0, 66750.4), (67000.0, 66669.2), (67158.9, 66735.6), (66889.5, 66513.2), // 22-04 22:00
            (66730.0, 66383.5), (66559.2, 66142.6), (66591.7, 66153.5), (66627.6, 66270.0), (66423.5, 65988.0), // 23-04 03:00
            (66229.2, 65900.7), (66276.8, 66009.9), (66297.0, 66039.9), (66218.1, 65812.0), (66140.2, 65750.0), // 23-04 08:00
            (66538.2, 66006.6), (67099.7, 66370.2), (66901.1, 66283.6), (66784.0, 66311.4), (66887.0, 66543.2), // 23-04 13:00
            (66826.8, 66551.5), (66756.4, 66351.1),                                                             // 23-04 18:00
        ];
        List<CryptoCandle> candles = [.. bars.Select((b, i) => Bar(i, b.High, b.Low))];
        ZigZagIndicator indicator = FeedLive(candles, TrendType.Secondary);

        ZigZagResult low = indicator.ZigZagList.Last(p => !p.Dummy && p.PointType == 'L' && IndexOf(p) < 21);
        Assert.AreEqual(65750.0, low.Value, 1e-9, $"points: {Points(indicator)}");
    }

    /// <summary>
    /// WritePivotData skips Dummy points because "using them would let the pullback signal fire on an
    /// unconfirmed swing point". A provisional breakout that moves an existing point is not marked as a
    /// dummy, and until 30-12-2026 it did get through: here the newest candle, with nothing after it yet.
    /// </summary>
    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Unhappy_AProvisionalHighIsNotHandedOutAsConfirmed(TrendType trendType)
    {
        List<CryptoCandle> candles = Path(5, 100, 110, 104, 112);
        Add(candles, 111, 110, 113);
        ZigZagIndicator indicator = FeedLive(candles, trendType);
        Assert.AreEqual("L10 103.95 H15 112.05", LastTwo(indicator), "candle 18 is the newest one, two lower candles have yet to follow");
        Assert.AreEqual(18, IndexOf(indicator.LastSwingHigh!), "the trend and the charts keep the breakout");
    }

    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Unhappy_AProvisionalLowIsNotHandedOutAsConfirmed(TrendType trendType)
    {
        List<CryptoCandle> candles = Path(5, 113, 103, 109, 101);
        Add(candles, 102, 103, 100);
        ZigZagIndicator indicator = FeedLive(candles, trendType);
        Assert.AreEqual("H10 109.05 L15 100.95", LastTwo(indicator), "candle 18 is the newest one, two higher candles have yet to follow");
        Assert.AreEqual(18, IndexOf(indicator.LastSwingLow!), "the trend and the charts keep the breakout");
    }

    /// <summary>Two lower candles after the breakout: from then on it is the confirmed high.</summary>
    [TestMethod]
    public void Hard_AProvisionalHighIsHandedOutOnceItIsConfirmed()
    {
        List<CryptoCandle> candles = Path(5, 100, 110, 104, 112);
        Add(candles, 111, 110, 113, 112);
        Assert.AreEqual(15, IndexOf(Confirmed(FeedLive(candles, TrendType.Primary)).LastPivotTime), "one lower candle");
        Add(candles, 111);
        Assert.AreEqual(18, IndexOf(Confirmed(FeedLive(candles, TrendType.Primary)).LastPivotTime), "two lower candles");
    }

    /// <summary>
    /// The buffer knows patterns up to four equal highs; until 31-12-2026 a longer flat top was not seen
    /// at all. Seven and more no longer fit in the buffer of 8 candles.
    /// </summary>
    [TestMethod]
    //[TestCategory(Defect)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(30)]
    public void Unhappy_ALongFlatTopIsStillAHigh(int equal) => EqualHighsAreOneHigh(equal);

    [TestMethod]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(30)]
    public void Unhappy_ALongFlatBottomIsStillALow(int equal)
    {
        List<CryptoCandle> candles = Path(10, 100, 91);
        for (int i = 0; i < equal; i++)
            Add(candles, 90);
        Add(candles, 91, 92, 93, 94);
        ZigZagIndicator indicator = FeedLive(candles, TrendType.Secondary);
        Assert.AreEqual(1, indicator.ZigZagList.Count, $"{equal} equal lows, points: {Points(indicator)}");
        Assert.AreEqual('L', indicator.ZigZagList[0].PointType);
        Assert.AreEqual(89.95, indicator.ZigZagList[0].Value, 1e-9);
    }

    /// <summary>A flat stretch halfway a rise or a fall is no turning point, however long it lasts.</summary>
    [TestMethod]
    public void Hard_ALongPauseInAMoveIsNoPoint()
    {
        foreach (int direction in new[] { 1, -1 })
        {
            List<CryptoCandle> candles = Path(10, 100, 100 + 9 * direction);
            for (int i = 0; i < 12; i++)
                Add(candles, 100 + 10 * direction);
            for (int i = 11; i < 20; i++)
                Add(candles, 100 + i * direction);
            Assert.AreEqual("", Points(FeedLive(candles, TrendType.Secondary)), $"direction {direction}");
        }
    }

    /// <summary>
    /// An emulator run that is stored in the middle of a long flat top, or whose first remembered point is
    /// one, goes on from its state with the same points as a run in one go.
    /// </summary>
    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Hard_ALongFlatTopSurvivesStoringTheIndicator(TrendType trendType)
    {
        List<CryptoCandle> candles = Path(5, 100, 109);
        for (int i = 0; i < 25; i++)
            Add(candles, 110);
        Add(candles, 108, 106, 104, 102, 100, 98, 101, 104, 107, 110, 113);
        for (int i = 0; i < 25; i++)
            Add(candles, 116);
        Add(candles, 113, 110, 107, 104, 101, 105, 109);

        for (int split = 40; split < candles.Count; split++)
        {
            ZigZagIndicator original = FeedLive(candles.Take(split), trendType);
            original.LastFedCandleTime = candles[split - 1].OpenTime;
            string? why = null;
            ZigZagIndicator restored = ZigZagIndicator.LoadState(original.SaveState()!, 60,
                (from, to) => [.. candles.Where(c => c.OpenTime >= from && c.OpenTime <= to)], reason => why = reason)
                ?? throw new AssertFailedException($"split {split}: not loaded ({why})");
            foreach (CryptoCandle candle in candles.Skip(split))
            {
                foreach (ZigZagIndicator indicator in new[] { original, restored })
                {
                    indicator.Calculate(candle, batchProcess: true);
                    indicator.FinishBatch();
                }
            }
            Assert.AreEqual(Points(original), Points(restored), $"split {split}");
            StringAssert.Contains(Points(restored), "H66", $"split {split}: the second flat top");
        }
    }


    // ─── The same rules on 3315 real candles ─────────────────────────────

    private static List<CryptoCandle> LoadEth()
    {
        InitTestSession();
        CryptoCandleList list = [];
        string path = System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)
            ?? throw new Exception("Error assembly");
        LoadCandleDataFromDisk(list, System.IO.Path.Combine(path, "Trend", "ETHUSDT", "ETHUSDT-1h.json"));
        return [.. list.Values];
    }

    private static double Extreme(CryptoCandle candle, char type) => (double)(type == 'H' ? candle.High : candle.Low);

    /// <summary>
    /// The rule itself, written apart from ZigZagLanceBeggs: going left and going right, the first two
    /// candles with another value have to be less extreme (equal values are skipped).
    /// </summary>
    private static bool IsSwing(List<CryptoCandle> candles, int index, char type)
    {
        double value = Extreme(candles[index], type);
        foreach (int step in new[] { -1, 1 })
        {
            int found = 0;
            for (int i = index + step; found < 2; i += step)
            {
                if (i < 0 || i >= candles.Count)
                    return false;
                double other = Extreme(candles[i], type);
                if (other == value)
                    continue;
                if (type == 'H' ? other > value : other < value)
                    return false;
                found++;
            }
        }
        return true;
    }

    private static (List<ZigZagResult> Points, Dictionary<CandleTime, int> Index) Settled(List<CryptoCandle> candles, TrendType trendType, bool optimize = true)
    {
        ZigZagIndicator indicator = FeedLive(candles, trendType, optimize);
        Dictionary<CandleTime, int> index = [];
        for (int i = 0; i < candles.Count; i++)
            index[candles[i].OpenTime] = i;
        return ([.. indicator.ZigZagList.Take(indicator.SettledCount)], index);
    }

    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Real_HighsAndLowsAlternateInTime(TrendType trendType)
    {
        var (points, _) = Settled(LoadEth(), trendType);
        Assert.IsTrue(points.Count > 50);
        for (int i = 1; i < points.Count; i++)
        {
            Assert.AreNotEqual(points[i - 1].PointType, points[i].PointType, $"{points[i].Candle.Date:u}");
            Assert.IsTrue(points[i - 1].Candle.OpenTime <= points[i].Candle.OpenTime, $"{points[i].Candle.Date:u} is before the point it follows");
        }
    }

    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Real_EveryPointHasTwoLessExtremeCandlesOnBothSides(TrendType trendType)
    {
        List<CryptoCandle> candles = LoadEth();
        var (points, index) = Settled(candles, trendType);
        List<string> wrong = [.. points.Where(p => !IsSwing(candles, index[p.Candle.OpenTime], p.PointType))
            .Select(p => $"{p.PointType} {p.Candle.Date:u} {p.Value}")];
        Assert.AreEqual(0, wrong.Count, $"{wrong.Count} of {points.Count} points: {string.Join(", ", wrong.Take(5))}");
    }

    /// <summary>Between two points no swing may be higher than the high or lower than the low of the two.</summary>
    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Real_NoMoreExtremeSwingIsSkipped(TrendType trendType) => NoMoreExtremeSwingIsSkipped(trendType, optimize: true);

    /// <summary>The control for the test above: the same candles without OptimizeList.</summary>
    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Real_WithoutOptimizeListNoSwingIsSkipped(TrendType trendType) => NoMoreExtremeSwingIsSkipped(trendType, optimize: false);

    private static void NoMoreExtremeSwingIsSkipped(TrendType trendType, bool optimize)
    {
        List<CryptoCandle> candles = LoadEth();
        var (points, index) = Settled(candles, trendType, optimize);
        List<string> wrong = [];
        for (int i = 1; i < points.Count; i++)
        {
            ZigZagResult high = points[i].PointType == 'H' ? points[i] : points[i - 1];
            ZigZagResult low = points[i].PointType == 'H' ? points[i - 1] : points[i];
            for (int k = index[points[i - 1].Candle.OpenTime] + 1; k < index[points[i].Candle.OpenTime]; k++)
            {
                if ((Extreme(candles[k], 'H') > high.Value && IsSwing(candles, k, 'H')) || (Extreme(candles[k], 'L') < low.Value && IsSwing(candles, k, 'L')))
                {
                    wrong.Add($"{points[i - 1].PointType} {points[i - 1].Candle.Date:u} -> {points[i].PointType} {points[i].Candle.Date:u} skips {candles[k].Date:u}");
                    break;
                }
            }
        }
        Assert.AreEqual(0, wrong.Count, $"{wrong.Count} of {points.Count - 1} legs: {string.Join(", ", wrong.Take(5))}");
    }

    /// <summary>What the trend strategy reads after every candle has to be a swing with two candles after it.</summary>
    [TestMethod]
    [DataRow(TrendType.Primary)]
    [DataRow(TrendType.Secondary)]
    public void Real_TheLastConfirmedPivotIsAtLeastTwoCandlesOld(TrendType trendType)
    {
        List<CryptoCandle> candles = LoadEth();
        ZigZagIndicator indicator = new(trendType, useHighLow: true);
        int reads = 0, tooYoung = 0;
        for (int i = 0; i < candles.Count; i++)
        {
            indicator.Calculate(candles[i], batchProcess: true);
            indicator.FinishBatch();
            CryptoTrendData last = Confirmed(indicator);
            if (last.LastPivotTime == null)
                continue;
            reads++;
            if (candles[i].OpenTime.Minutes - last.LastPivotTime.Value.Minutes < 2 * 60)
                tooYoung++;
        }
        Assert.AreEqual(0, tooYoung, $"{tooYoung} of {reads} candles");
    }
}
