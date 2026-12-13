using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// The DCAs, stop-loss and take profit of the trading settings in Bollinger band terms (DcaUnit,
/// StopLossUnit, TakeProfitUnit), converted to the percentages the trader and Altrady place.
/// </summary>
[TestClass]
public class BandLevelsTests
{
    private static SettingsTrading Trading(CryptoLevelUnit dcaUnit, params (decimal Percentage, decimal Factor)[] dcas)
    {
        var trading = new SettingsTrading { DcaUnit = dcaUnit };
        trading.DcaList.Clear();
        foreach (var (percentage, factor) in dcas)
            trading.DcaList.Add(new CryptoDcaEntry { Percentage = percentage, Factor = factor });
        return trading;
    }


    [TestMethod]
    public void PercentageLadderStaysAsItIs()
    {
        SettingsTrading trading = Trading(CryptoLevelUnit.Percentage, (3m, 100m), (6m, 200m));
        Assert.AreSame(trading.DcaList, BandLevels.TradingDcaList(trading, 2.5));
    }


    [TestMethod]
    public void BandWidthLadderIsMultipliedByTheBandWidth()
    {
        // 1 band width on a band of 2.5% is 2.5%, 1.5 band widths 3.75%; the factors stay
        SettingsTrading trading = Trading(CryptoLevelUnit.BandWidths, (1m, 100m), (1.5m, 200m));
        List<CryptoDcaEntry> list = BandLevels.TradingDcaList(trading, 2.5);
        Assert.HasCount(2, list);
        Assert.AreEqual(2.5m, list[0].Percentage);
        Assert.AreEqual(100m, list[0].Factor);
        Assert.AreEqual(3.75m, list[1].Percentage);
        Assert.AreEqual(200m, list[1].Factor);
    }


    [TestMethod]
    public void BandWidthLadderWithoutABandIsEmpty()
    {
        SettingsTrading trading = Trading(CryptoLevelUnit.BandWidths, (1m, 100m));
        Assert.IsEmpty(BandLevels.TradingDcaList(trading, null));
        Assert.IsEmpty(BandLevels.TradingDcaList(trading, 0));
    }


    [TestMethod]
    public void GlobalStopLossIsZeroInBandWidths()
    {
        var trading = new SettingsTrading { StopLossPercentage = 3m, StopLossUnit = CryptoLevelUnit.Percentage };
        Assert.AreEqual(3m, BandLevels.GlobalStopLossPercentage(trading));
        trading.StopLossUnit = CryptoLevelUnit.BandWidths;
        Assert.AreEqual(0m, BandLevels.GlobalStopLossPercentage(trading));
    }


    /// <summary>
    /// Entry 1, fee 0.05% (twice: 0.1%), band 2%, one DCA of 100 one band width under the break-even
    /// price, stop 3 band widths under the break-even price after it:
    /// break-even after the entry 1.001, DCA at 1.001 x 0.98 = 0.98098, average 0.990399, break-even
    /// 0.991389, stop 0.991389 x 0.94 = 0.931906, so 6.8094% under the entry.
    /// </summary>
    [TestMethod]
    public void LongStopLossBeyondTheBreakEvenAfterTheDca()
    {
        List<CryptoDcaEntry> dcas = [new() { Percentage = 2m, Factor = 100m }];
        decimal? stop = BandLevels.StopLossPercentage(CryptoTradeSide.Long, 2m, 3m, dcas, true, 0.05m);
        Assert.AreEqual(6.8094m, stop);
    }


    /// <summary>The same mirrored: DCA at 0.999 x 1.02, stop 6 % above the break-even price after it.</summary>
    [TestMethod]
    public void ShortStopLossIsMirrored()
    {
        List<CryptoDcaEntry> dcas = [new() { Percentage = 2m, Factor = 100m }];
        decimal? stop = BandLevels.StopLossPercentage(CryptoTradeSide.Short, 2m, 3m, dcas, true, 0.05m);
        Assert.AreEqual(6.8895m, stop);
    }


    [TestMethod]
    public void StopLossWithoutDcasIsMeasuredFromTheBreakEvenAfterTheEntry()
    {
        // 1.001 x (1 - 0.06) = 0.94094
        decimal? stop = BandLevels.StopLossPercentage(CryptoTradeSide.Long, 2m, 3m, [], true, 0.05m);
        Assert.AreEqual(5.906m, stop);
    }


    [TestMethod]
    public void StopLossWithAnOwnLadderMeasuresTheDcasFromTheEntry()
    {
        // DCA at 0.98 (from the entry, not from 1.001): average 0.989899, break-even 0.990889, stop x 0.94
        List<CryptoDcaEntry> dcas = [new() { Percentage = 2m, Factor = 100m }];
        decimal? stop = BandLevels.StopLossPercentage(CryptoTradeSide.Long, 2m, 3m, dcas, false, 0.05m);
        Assert.AreEqual(6.8564m, stop);
    }


    [TestMethod]
    public void StopLossNeedsABandAndADistance()
    {
        Assert.IsNull(BandLevels.StopLossPercentage(CryptoTradeSide.Long, 0m, 3m, [], true, 0.05m));
        Assert.IsNull(BandLevels.StopLossPercentage(CryptoTradeSide.Long, 2m, 0m, [], true, 0.05m));
    }


    [TestMethod]
    public void TakeProfitOnTheSma20()
    {
        // Band 96..104, 50% is 100: from 98 that is 2.0408% (long), from 102 1.9608% (short)
        Assert.AreEqual(2.0408m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 98m, 96m, 104m, 50m, 0.5m));
        Assert.AreEqual(1.9608m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Short, 102m, 96m, 104m, 50m, 0.5m));
    }


    [TestMethod]
    public void TakeProfitNeverCloserThanTheMinimum()
    {
        // 99.8 to 100 is 0.2%, the minimum lifts it to 0.5%; past the level it is the minimum too
        Assert.AreEqual(0.5m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 99.8m, 96m, 104m, 50m, 0.5m));
        Assert.AreEqual(0.5m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 101m, 96m, 104m, 50m, 0.5m));
    }


    /// <summary>
    /// The maximum (12-12-2026): a band of 80..120 puts 75% at 110, 12.5% above an entry of 97.78. With a
    /// maximum of 2% the take profit is 2%; a level under the maximum is left alone, 0 means no maximum,
    /// and where minimum and maximum cross the maximum wins.
    /// </summary>
    [TestMethod]
    public void TakeProfitNeverFurtherThanTheMaximum()
    {
        Assert.AreEqual(12.4974m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 97.78m, 80m, 120m, 75m, 0.5m, 0m));
        Assert.AreEqual(2m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 97.78m, 80m, 120m, 75m, 0.5m, 2m));
        Assert.AreEqual(2m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Short, 102m, 80m, 120m, 75m, 0.5m, 2m));
        Assert.AreEqual(2.0408m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 98m, 96m, 104m, 50m, 0.5m, 3m));
        Assert.AreEqual(0.4m, BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 99.8m, 96m, 104m, 50m, 0.5m, 0.4m));
    }


    [TestMethod]
    public void TakeProfitWithoutABandOrLevelIsNull()
    {
        Assert.IsNull(BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 98m, 96m, 104m, 0m, 0.5m));
        Assert.IsNull(BandLevels.TakeProfitPercentage(CryptoTradeSide.Long, 98m, 104m, 96m, 50m, 0.5m));
    }
}
