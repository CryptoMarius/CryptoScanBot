using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.CoreTests.Trend;

/// <summary>
/// A candle that is both a high and a low (31-12-2026): its direction decides which of the two comes
/// first. Both pivots stay, only the order differs.
/// </summary>
[TestClass]
public class ZigZagSameCandleOrderTests : TestBase
{
    private const uint Start = 60_000;
    private const int Lead = 2; // candles in front, a pivot needs five candles before it in the buffer

    private static ZigZagIndicator Feed(params (double Open, double High, double Low, double Close)[] bars)
    {
        ZigZagIndicator indicator = new(TrendType.Secondary, useHighLow: true);
        for (int i = 0; i < bars.Length; i++)
        {
            indicator.Calculate(new CryptoCandle
            {
                TickDecimals = 2,
                OpenTime = new CandleTime(Start + (uint)i * 3),
                Open = (decimal)bars[i].Open,
                High = (decimal)bars[i].High,
                Low = (decimal)bars[i].Low,
                Close = (decimal)bars[i].Close,
                Volume = 1,
            }, batchProcess: true);
        }
        indicator.FinishBatch();
        return indicator;
    }

    private static string Text(IEnumerable<ZigZagResult> points)
        => string.Join(" ", points.Where(p => !p.Dummy).Select(p => $"{p.PointType}{(int)(p.Candle.OpenTime.Minutes - Start) / 3 - Lead}"));

    /// <summary>A low on 3, a high on 6, an outside candle on 10, and from there down to 15 or up to 15.</summary>
    private static ZigZagIndicator Outside(bool red, bool down)
    {
        List<(double, double, double, double)> bars =
        [
            (107, 108, 106, 107), (106, 107, 105, 106),
            (105, 106, 104, 105), (104, 105, 103, 104), (103, 104, 102, 103), (101, 102, 100, 101),
            (103, 104, 102, 103), (105, 107, 104, 106), (107, 110, 106, 108), (107, 108, 105, 106),
            (106, 107, 104, 105), (106, 108, 104.5, 107),
            red ? (111, 113, 102, 103) : (103, 113, 102, 111),
        ];
        double[] rest = down ? [106, 104, 101, 98, 95, 97, 99, 101] : [108, 110, 112, 115, 118, 116, 114, 112];
        foreach (double price in rest)
            bars.Add((price, price + 1, price - 1, price));
        return Feed([.. bars]);
    }

    [TestMethod]
    public void ARedCandleHasItsHighFirst()
    {
        ZigZagIndicator indicator = Outside(red: true, down: true);
        Assert.AreEqual("L3 H6 H10 L10 L15", Text(indicator.PivotList), "both pivots of candle 10");
        Assert.AreEqual("L3 H10 L15", Text(indicator.ZigZagList), "no extra low and high on the way down");
    }

    [TestMethod]
    public void AGreenCandleHasItsLowFirst()
    {
        ZigZagIndicator indicator = Outside(red: false, down: true);
        Assert.AreEqual("L3 H6 L10 H10 L15", Text(indicator.PivotList), "both pivots of candle 10");
        Assert.AreEqual("L3 H6 L10 H10 L15", Text(indicator.ZigZagList));
    }

    [TestMethod]
    public void ARedCandleKeepsBothPointsWhenThePriceTurnsUpAfterIt()
        => Assert.AreEqual("L3 H10 L10 H15", Text(Outside(red: true, down: false).ZigZagList));
}
