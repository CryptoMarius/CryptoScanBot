using Coinbase.Net.Enums;

using CryptoScanner.Core.Exchange.Coinbase.Spot;

namespace CryptoScanner.CoreTests.Exchanges;

/// <summary>
/// Coinbase answers a candle without a trade with empty prices, which Coinbase.Net cannot read
/// (GNO-USD from 30-01-2026, found in the night run of 03-12-2026). CoinbaseCandleClient reads such an
/// answer itself.
/// </summary>
[TestClass]
public class CoinbaseCandleClientTests
{
    // Taken from the real answer of GNO-USD, 30-01-2026, shortened to three candles
    private const string Answer = """
        {"candles":[
         {"start":"1769807820","low":"129.06","high":"129.56","open":"129.56","close":"129.06","volume":"0.1878"},
         {"start":"1769806320","low":"","high":"","open":"129.53","close":"","volume":"0"},
         {"start":"1769806020","low":"","high":"","open":"","close":"","volume":""}
        ]}
        """;


    [TestMethod]
    public void ACandleWithPricesIsReadAsItIs()
    {
        List<CoinbaseKline> klines = CoinbaseCandleClient.Parse(Answer)!;

        CoinbaseKline first = klines[0];
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1769807820).UtcDateTime, first.OpenTime);
        Assert.AreEqual(129.56m, first.OpenPrice);
        Assert.AreEqual(129.56m, first.HighPrice);
        Assert.AreEqual(129.06m, first.LowPrice);
        Assert.AreEqual(129.06m, first.ClosePrice);
        Assert.AreEqual(0.1878m, first.Volume);
    }


    [TestMethod]
    public void EmptyPricesTakeTheOpen()
    {
        CoinbaseKline flat = CoinbaseCandleClient.Parse(Answer)![1];

        Assert.AreEqual(129.53m, flat.OpenPrice);
        Assert.AreEqual(129.53m, flat.HighPrice);
        Assert.AreEqual(129.53m, flat.LowPrice);
        Assert.AreEqual(129.53m, flat.ClosePrice);
        Assert.AreEqual(0m, flat.Volume);
    }


    [TestMethod]
    public void ACandleWithoutAnOpenIsLeftOut()
    {
        List<CoinbaseKline> klines = CoinbaseCandleClient.Parse(Answer)!;

        Assert.AreEqual(2, klines.Count);
        Assert.IsFalse(klines.Any(k => k.OpenTime == DateTimeOffset.FromUnixTimeSeconds(1769806020).UtcDateTime));
    }


    [TestMethod]
    public void AnAnswerOfAnotherShapeIsNotRead()
    {
        Assert.IsNull(CoinbaseCandleClient.Parse("""{"error":"NOT_FOUND","message":"product not found"}"""));
    }


    [TestMethod]
    public void EveryIntervalOfTheScannerHasAGranularity()
    {
        foreach (KlineInterval interval in new[] { KlineInterval.OneMinute, KlineInterval.FiveMinutes, KlineInterval.FifteenMinutes,
            KlineInterval.ThirtyMinutes, KlineInterval.OneHour, KlineInterval.TwoHours, KlineInterval.SixHours, KlineInterval.OneDay })
            Assert.IsNotNull(CoinbaseCandleClient.Granularity(interval), interval.ToString());
        Assert.AreEqual("ONE_MINUTE", CoinbaseCandleClient.Granularity(KlineInterval.OneMinute));
    }
}
