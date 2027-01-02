using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>The recognition of prices that lost decimals when the tick size of a coin was made coarser</summary>
[TestClass]
public class CandleRoundingTests
{
    [TestMethod]
    public void Decimals_TrailingZeros_DoNotCount()
    {
        Assert.AreEqual(1, CandleRounding.Decimals(652.3000m));
        Assert.AreEqual(0, CandleRounding.Decimals(650.00m));
        Assert.AreEqual(5, CandleRounding.Decimals(0.00021m));
    }

    [TestMethod]
    public void IsRounded_LostADecimal_IsRecognised()
    {
        Assert.IsTrue(CandleRounding.IsRounded(652.3m, 652.34m));
        Assert.IsTrue(CandleRounding.IsRounded(652.30m, 652.34m), "the decimals of the price count, not the noted ones");
        // A half, rounded either way
        Assert.IsTrue(CandleRounding.IsRounded(652.4m, 652.35m));
        Assert.IsTrue(CandleRounding.IsRounded(652.3m, 652.35m));
    }

    [TestMethod]
    public void IsRounded_SamePriceOrAnotherPrice_IsNot()
    {
        Assert.IsFalse(CandleRounding.IsRounded(652.3m, 652.30m));
        Assert.IsFalse(CandleRounding.IsRounded(652.3m, 652.4m), "both one decimal: another price");
        Assert.IsFalse(CandleRounding.IsRounded(652.3m, 652.36m), "rounds to 652.4");
        Assert.IsFalse(CandleRounding.IsRounded(652.34m, 652.3m), "ours is the finer one");
    }

    [TestMethod]
    public void IsRoundedDay_OnePriceRoundedOtherTheSame_IsRounded()
        => Assert.IsTrue(CandleRounding.IsRoundedDay(652.3m, 640.1m, 652.34m, 640.1m));

    [TestMethod]
    public void IsRoundedDay_OnePriceOffForAnotherReason_IsNot()
    {
        Assert.IsFalse(CandleRounding.IsRoundedDay(652.3m, 640.1m, 652.34m, 639.2m));
        Assert.IsFalse(CandleRounding.IsRoundedDay(652.3m, 640.1m, 652.3m, 640.1m));
    }

    [TestMethod]
    public void IsRoundedCandle_FinestPriceDecides()
    {
        // 652 is 651.96 rounded to one decimal, not to none
        Assert.IsTrue(CandleRounding.IsRoundedCandle((652.3m, 652.5m, 652m, 652.1m), (652.34m, 652.46m, 651.96m, 652.1m)));
        Assert.IsFalse(CandleRounding.IsRoundedCandle((652.3m, 652.5m, 652m, 652.1m), (652.34m, 652.46m, 651.7m, 652.1m)));
        Assert.IsFalse(CandleRounding.IsRoundedCandle((652.3m, 652.5m, 652m, 652.1m), (652.3m, 652.5m, 652m, 652.1m)));
    }
}
