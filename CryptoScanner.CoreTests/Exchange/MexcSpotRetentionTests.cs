using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

namespace CryptoScanner.CoreTests.Exchanges;

/// <summary>
/// Mexc Spot keeps about 30 days of 1m, so the fetch starts there and does not ask for the months before.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MexcSpotRetentionTests : TestBase
{
    [TestMethod]
    public void OneMinuteEndsTwentyNineDaysBackAndTheOthersAreOpen()
    {
        InitTestSession();
        var candle = new CryptoScanner.Core.Exchange.Mexc.Spot.Candle(null!);

        CandleTime? oldest = candle.OldestAvailable(GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1m]);

        Assert.IsNotNull(oldest);
        Assert.AreEqual(29.0, (DateTime.UtcNow - oldest.Value.ToDateTime()).TotalDays, 0.01);
        //Assert.IsNull(candle.OldestAvailable(GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval5m]));
        // Since 01-01-2027 5m up to 30m end 360 days back; 1h and higher stay open
        CandleTime? oldest5m = candle.OldestAvailable(GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval5m]);
        Assert.IsNotNull(oldest5m);
        Assert.AreEqual(360.0, (DateTime.UtcNow - oldest5m.Value.ToDateTime()).TotalDays, 0.01);
        Assert.IsNull(candle.OldestAvailable(GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1h]));
        Assert.IsNull(candle.OldestAvailable(GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1d]));
    }
}
