using CryptoScanner.Core.Context;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The "adverse" column of the position digest (appended 03-10-2026): how far the price went against
/// a position at its worst, so a report can say what sat under water and for how long after the
/// positions themselves are dropped.
/// </summary>
[TestClass]
public class PositionDigestAdverseTests
{
    [TestMethod]
    public void ALong_ReadsTheLowestLow()
    {
        Assert.AreEqual(-12.35, PositionDigest.Adverse((int)CryptoTradeSide.Long, priceMinPerc: -12.346, priceMaxPerc: 30));
    }


    /// <summary>A short goes against you when the price rises, so its highest high counts, as a negative number.</summary>
    [TestMethod]
    public void AShort_ReadsTheHighestHigh_AsANegativeNumber()
    {
        Assert.AreEqual(-149.2, PositionDigest.Adverse((int)CryptoTradeSide.Short, priceMinPerc: -30, priceMaxPerc: 149.2));
    }


    [TestMethod]
    public void NothingMeasured_IsNull_NotZero()
    {
        Assert.IsNull(PositionDigest.Adverse((int)CryptoTradeSide.Long, priceMinPerc: null, priceMaxPerc: null));
    }


    [TestMethod]
    public void TheColumnIsAppended_SoOlderDigestsKeepTheirLayout()
    {
        //Assert.AreEqual("event", CryptoPositionDigest.Columns[^2]);
        //Assert.AreEqual("adverse", CryptoPositionDigest.Columns[^1]);
        // "funding" was appended behind it on 24-11-2026
        //Assert.AreEqual("event", CryptoPositionDigest.Columns[^3]);
        //Assert.AreEqual("adverse", CryptoPositionDigest.Columns[^2]);
        //Assert.AreEqual("funding", CryptoPositionDigest.Columns[^1]);
        // "price", "sl" and "openPnl" were appended behind it on 26-11-2026
        //Assert.AreEqual("event", CryptoPositionDigest.Columns[^6]);
        //Assert.AreEqual("adverse", CryptoPositionDigest.Columns[^5]);
        //Assert.AreEqual("funding", CryptoPositionDigest.Columns[^4]);
        //Assert.AreEqual("price", CryptoPositionDigest.Columns[^3]);
        //Assert.AreEqual("sl", CryptoPositionDigest.Columns[^2]);
        //Assert.AreEqual("openPnl", CryptoPositionDigest.Columns[^1]);
        // "exit", "tp", "stop" and "fills" were appended behind it on 14-12-2026
        Assert.AreEqual("event", CryptoPositionDigest.Columns[^10]);
        Assert.AreEqual("adverse", CryptoPositionDigest.Columns[^9]);
        Assert.AreEqual("funding", CryptoPositionDigest.Columns[^8]);
        Assert.AreEqual("price", CryptoPositionDigest.Columns[^7]);
        Assert.AreEqual("sl", CryptoPositionDigest.Columns[^6]);
        Assert.AreEqual("openPnl", CryptoPositionDigest.Columns[^5]);
        Assert.AreEqual("exit", CryptoPositionDigest.Columns[^4]);
        Assert.AreEqual("tp", CryptoPositionDigest.Columns[^3]);
        Assert.AreEqual("stop", CryptoPositionDigest.Columns[^2]);
        Assert.AreEqual("fills", CryptoPositionDigest.Columns[^1]);
    }
}
