using CryptoScanner.Analyzers.StobbBand;
using CryptoScanner.Core.Enums;

namespace CryptoScanner.CoreTests.Analyzer.StobbBand;

/// <summary>
/// The levels of stobb.band against the rules written out by hand: DCA 1 one band width from the
/// entry, DCA 2 one band width from the average after DCA 1, the stop-loss four band widths from the
/// average after DCA 2, all expressed as a percentage from the entry; the take profit at three
/// quarters of the band, at least 0.5%.
/// </summary>
[TestClass]
public class StobbBandLevelsTests
{
    private const double Tolerance = 0.0001;


    [TestMethod]
    public void LongLevelsFollowTheAverages()
    {
        // entry 100, band width 2%: amounts 1, 1 and 2 units of quote
        double entry = 100, b = 0.02;
        double d1 = entry * (1 - b);
        double avg1 = 2 / (1 / entry + 1 / d1);
        double d2 = avg1 * (1 - b);
        double avg2 = 4 / (1 / entry + 1 / d1 + 2 / d2);
        double stop = avg2 * (1 - 4 * b);

        var result = StobbBandLevels.Calculate(CryptoTradeSide.Long, 100m, 2m, 1m, 100m, 200m, 4m);

        Assert.AreEqual(2, result.DcaList.Count);
        Assert.AreEqual((1 - d1 / entry) * 100, (double)result.DcaList[0].Percentage, Tolerance);
        Assert.AreEqual(100m, result.DcaList[0].Factor);
        Assert.AreEqual((1 - d2 / entry) * 100, (double)result.DcaList[1].Percentage, Tolerance);
        Assert.AreEqual(200m, result.DcaList[1].Factor);
        Assert.AreEqual((1 - stop / entry) * 100, (double)result.StopLossPercentage!.Value, Tolerance);
    }


    [TestMethod]
    public void ShortLevelsAreMirrored()
    {
        double entry = 50, b = 0.03;
        double d1 = entry * (1 + b);
        double avg1 = 2 / (1 / entry + 1 / d1);
        double d2 = avg1 * (1 + b);
        double avg2 = 4 / (1 / entry + 1 / d1 + 2 / d2);
        double stop = avg2 * (1 + 4 * b);

        var result = StobbBandLevels.Calculate(CryptoTradeSide.Short, 50m, 3m, 1m, 100m, 200m, 4m);

        Assert.AreEqual(2, result.DcaList.Count);
        Assert.AreEqual((d1 / entry - 1) * 100, (double)result.DcaList[0].Percentage, Tolerance);
        Assert.AreEqual((d2 / entry - 1) * 100, (double)result.DcaList[1].Percentage, Tolerance);
        Assert.AreEqual((stop / entry - 1) * 100, (double)result.StopLossPercentage!.Value, Tolerance);
    }


    [TestMethod]
    public void WithoutDcasTheStopIsMeasuredFromTheEntry()
    {
        var result = StobbBandLevels.Calculate(CryptoTradeSide.Long, 100m, 2m, 0m, 100m, 200m, 4m);

        Assert.AreEqual(0, result.DcaList.Count);
        Assert.AreEqual(8.0, (double)result.StopLossPercentage!.Value, Tolerance);
    }


    [TestMethod]
    public void NoStopLossBandWidthsLeavesTheStopToTheTrader()
    {
        var result = StobbBandLevels.Calculate(CryptoTradeSide.Long, 100m, 2m, 1m, 100m, 200m, 0m);

        Assert.AreEqual(2, result.DcaList.Count);
        Assert.IsNull(result.StopLossPercentage);
    }


    [TestMethod]
    public void TakeProfitAtThreeQuartersOfTheBand()
    {
        // band 95..105: three quarters from the lower band is 102.5
        decimal? longTp = StobbBandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 96m, 95m, 105m, 75m, 0.5m);
        Assert.AreEqual((102.5 / 96 - 1) * 100, (double)longTp!.Value, Tolerance);

        // for a short three quarters from the upper band is 97.5
        decimal? shortTp = StobbBandLevels.TakeProfitPercentage(CryptoTradeSide.Short, 104m, 95m, 105m, 75m, 0.5m);
        Assert.AreEqual((1 - 97.5 / 104) * 100, (double)shortTp!.Value, Tolerance);
    }


    [TestMethod]
    public void TakeProfitNeverCloserThanTheMinimum()
    {
        // the level 102.5 lies under an entry of 103: the minimum applies
        decimal? tp = StobbBandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 103m, 95m, 105m, 75m, 0.5m);
        Assert.AreEqual(0.5m, tp);
    }


    [TestMethod]
    public void TakeProfitZeroLeavesItToTheTrader()
    {
        Assert.IsNull(StobbBandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 96m, 95m, 105m, 0m, 0.5m));
    }
}
