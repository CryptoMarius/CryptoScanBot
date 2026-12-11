using CryptoScanner.Core.Trader;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// The account figures shared by both dashboards and the emulator: the Ulcer Index of an account
/// line and the recovery factor.
/// </summary>
[TestClass]
public class AccountReturnTests
{
    [TestMethod]
    public void UlcerIndex_IsRootOfMeanSquaredDropBelowTop()
    {
        // Drops below the running top: 0, 0, 25, 0, 50 -> sqrt((625 + 2500) / 5) = 25
        Assert.AreEqual(25.0, (double)AccountReturn.UlcerIndex([100m, 120m, 90m, 130m, 65m]), 0.0001);
    }

    [TestMethod]
    public void UlcerIndex_RisingLineIsZero()
    {
        Assert.AreEqual(0m, AccountReturn.UlcerIndex([100m, 110m, 120m]));
        Assert.AreEqual(0m, AccountReturn.UlcerIndex([]));
    }

    [TestMethod]
    public void UlcerIndex_FromStoredEquityCurve()
    {
        string json = """{"v":1,"cols":["date","value"],"rows":[["2026-01-01",100],["2026-01-02",120],["2026-01-03",90],["2026-01-04",130],["2026-01-05",65]]}""";
        Assert.AreEqual(25.0, (double)AccountReturn.UlcerIndex(json)!.Value, 0.0001);
        Assert.IsNull(AccountReturn.UlcerIndex((string?)null));
    }

    [TestMethod]
    public void RecoveryFactor_IsNetPnlOverDrawdown()
    {
        Assert.AreEqual(2m, AccountReturn.RecoveryFactor(6m, 3m));
        Assert.IsNull(AccountReturn.RecoveryFactor(6m, 0m));
    }
}
