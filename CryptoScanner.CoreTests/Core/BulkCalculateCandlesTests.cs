using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using Exchange = CryptoScanner.Core.Model.CryptoExchange;

namespace CryptoScanner.CoreTests.Core;

/// <summary>
/// The derivation of a higher interval from the interval below it (CandleTools.BulkCalculateCandles),
/// at the start and the end of the source series.
/// <para>
/// Until 28-11-2026 the first target candle was skipped whenever the first source candle fell exactly
/// on its boundary: the start condition asked whether the source candle was the LAST one of its target
/// candle. Every new listing missed one candle per interval at its start (Kraken Perpetual AMDUSD: the
/// 1m candles 13:27, 13:28 and 13:29 were there, the 3m candle of 13:27 was not).
/// </para>
/// </summary>
[DoNotParallelize]
[TestClass]
public class BulkCalculateCandlesTests : TestBase
{
    [TestInitialize]
    public void Setup() => InitTestSession();


    private static CryptoSymbol MakeSymbol()
    {
        Exchange exchange = new() { Id = 1, Name = "TestExchange" };
        return new CryptoSymbol
        {
            Id = 1,
            Name = "TESTUSDT",
            Base = "TEST",
            Quote = "USDT",
            Exchange = exchange,
            ExchangeId = exchange.Id,
            ExchangeName = exchange.Name,
            QuoteData = GlobalData.AddQuoteData("USDT"),
            PriceTickSize = 0.01m,
        };
    }


    /// <summary>One 1m candle per minute from <paramref name="first"/>, the price rising one cent a minute.</summary>
    private static void AddMinutes(CryptoSymbol symbol, CandleTime first, int count)
    {
        for (int i = 0; i < count; i++)
        {
            decimal price = 100m + i * 0.01m;
            CandleTools.CreateCandle(symbol, GlobalData.IntervalList[0], (first + (uint)i).ToDateTime(), price, price + 0.05m, price - 0.05m, price, 1);
        }
    }


    private static CryptoCandleList Derive(CryptoSymbol symbol, CryptoIntervalPeriod target, CandleTime fetchEnd)
    {
        CryptoInterval targetInterval = GlobalData.IntervalListPeriod[target];
        CandleTools.BulkCalculateCandles(symbol, GlobalData.IntervalList[0], targetInterval, fetchEnd);
        return symbol.GetSymbolInterval(target).CandleList;
    }


    /// <summary>
    /// Binance took the tick size of BNB from 0.01 to 0.1 on 17-12-2026, and the daily candles that were
    /// built again after that day lost their second decimal. Built twice here: the second time updates
    /// the candle that is there already.
    /// </summary>
    [TestMethod]
    public void TickSizeBecameCoarser_TargetCandlesKeepTheDecimalsOfTheSource()
    {
        CryptoSymbol symbol = MakeSymbol();
        symbol.PriceTickSize = 0.1m;
        symbol.PriceDecimals = 1;
        CandleTime first = CandleTime.AlignFromDateTime(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc), 60);
        AddMinutes(symbol, first, 60);

        for (int i = 0; i < 2; i++)
        {
            CryptoCandle candle = Derive(symbol, CryptoIntervalPeriod.interval1h, first + 60)[first];
            Assert.AreEqual(100.00m, candle.Open);
            Assert.AreEqual(100.64m, candle.High);
            Assert.AreEqual(99.95m, candle.Low);
            Assert.AreEqual(100.59m, candle.Close);
        }
    }


    [TestMethod]
    public void FirstSourceCandleOnBoundary_FirstTargetCandleIsBuilt()
    {
        CryptoSymbol symbol = MakeSymbol();
        // Aligned to the hour, so to 3m, 5m, 15m and 1h at the same time
        CandleTime first = CandleTime.AlignFromDateTime(new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc), 60);
        AddMinutes(symbol, first, 180);
        CandleTime fetchEnd = first + 180;

        foreach (CryptoIntervalPeriod period in new[] { CryptoIntervalPeriod.interval3m, CryptoIntervalPeriod.interval5m,
            CryptoIntervalPeriod.interval15m, CryptoIntervalPeriod.interval1h })
        {
            CryptoInterval interval = GlobalData.IntervalListPeriod[period];
            CryptoCandleList candles = Derive(symbol, period, fetchEnd);

            Assert.IsTrue(candles.ContainsKey(first), $"{interval.Name}: the candle that starts on the first 1m candle is missing");
            Assert.AreEqual(180 / (int)interval.Duration, candles.Count, $"{interval.Name}: every complete candle of the three hours");

            // Open of the first minute, close of the last minute inside it
            CryptoCandle candle = candles[first];
            Assert.AreEqual(100m, candle.Open, $"{interval.Name}: open");
            Assert.AreEqual(100m + (interval.Duration - 1) * 0.01m, candle.Close, $"{interval.Name}: close");
        }
    }


    [TestMethod]
    public void FirstSourceCandleInsideTarget_PartialTargetCandleIsSkipped()
    {
        CryptoSymbol symbol = MakeSymbol();
        // One minute after a 3m boundary: the 3m candle around it would miss its first minute
        CandleTime boundary = CandleTime.AlignFromDateTime(new DateTime(2026, 10, 15, 13, 27, 0, DateTimeKind.Utc), 3);
        CandleTime first = boundary + 1;
        AddMinutes(symbol, first, 11);

        CryptoCandleList candles = Derive(symbol, CryptoIntervalPeriod.interval3m, first + 11);

        Assert.IsFalse(candles.ContainsKey(boundary), "the 3m candle that starts before the first 1m candle cannot be complete");
        Assert.IsTrue(candles.ContainsKey(boundary + 3), "the first complete 3m candle");
        Assert.AreEqual(3, candles.Count, "13:30, 13:33 and 13:36");
    }


    [TestMethod]
    public void LastTargetCandleNotClosedAtFetchEnd_IsNotBuilt()
    {
        CryptoSymbol symbol = MakeSymbol();
        CandleTime first = CandleTime.AlignFromDateTime(new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc), 60);
        AddMinutes(symbol, first, 10);

        // The 5m candle of 12:05 is complete in 1m but closes after the fetch end
        CryptoCandleList candles = Derive(symbol, CryptoIntervalPeriod.interval5m, first + 8);

        Assert.IsTrue(candles.ContainsKey(first), "12:00");
        Assert.IsFalse(candles.ContainsKey(first + 5), "12:05 closes after the fetch end");
    }
}
