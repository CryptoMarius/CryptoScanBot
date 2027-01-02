using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CryptoScanner.CoreTests;

[TestClass]
public class ChartSignalMarkerTests
{
    /// <summary>
    /// A 15m signal on the candle of 14:00 closes at 14:15, which is the open time of the next
    /// candle. The line belongs on the candle of the signal itself.
    /// </summary>
    [TestMethod]
    [DataRow(15u, 14, 0)]   // the signal's own interval
    [DataRow(5u, 14, 10)]   // lower interval: the last candle inside the signal candle
    [DataRow(60u, 14, 0)]   // higher interval: the candle that contains the signal candle
    [DataRow(240u, 12, 0)]
    public void LineStandsOnTheSignalCandle(uint chartDuration, int hour, int minute)
    {
        var marker = new ChartSignalMarker("BTC", "USDT", new DateTime(2026, 5, 4, 14, 15, 0, DateTimeKind.Utc),
            100m, CryptoTradeSide.Long);

        Assert.AreEqual(new DateTime(2026, 5, 4, hour, minute, 0, DateTimeKind.Utc),
            marker.GetCandleOpenTime(chartDuration).ToDateTime());
    }

    /// <summary>A signal that closes on the hour must not move to the next 1h candle.</summary>
    [TestMethod]
    public void CloseOnTheHourStaysOnTheSignalCandle()
    {
        var marker = new ChartSignalMarker("BTC", "USDT", new DateTime(2026, 5, 4, 15, 0, 0, DateTimeKind.Utc),
            100m, CryptoTradeSide.Short);

        Assert.AreEqual(new DateTime(2026, 5, 4, 14, 0, 0, DateTimeKind.Utc),
            marker.GetCandleOpenTime(60).ToDateTime());
    }
}
