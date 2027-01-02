using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;

namespace CryptoScanner.CoreTests.Exchanges;

/// <summary>
/// Bybit answers a kline window without any candle with the full page of candles before that window.
/// The fetch loops of CandleBase saw no progress and stopped, so a market halted for longer than one
/// page (GRAMUSDT spot, 16-06 up to 22-06-2026) kept LastCandleSynchronized at the start of the halt
/// for good. Since 03-12-2026 CandleBase.NextAfterEmptyWindow steps over such a window.
/// </summary>
[TestClass]
public class EmptyWindowTests
{
    private const int Limit = 10;

    [TestInitialize]
    public void Init() => TestBase.InitTestSession();


    private static CryptoSymbol CreateSymbol(string baseAsset)
    {
        var quoteData = GlobalData.AddQuoteData("USDT");
        return new CryptoSymbol
        {
            Status = 1,
            Exchange = GlobalData.ActiveExchange!,
            Base = baseAsset,
            Quote = "USDT",
            Name = baseAsset + "USDT",
            ExchangeName = baseAsset + "USDT",
            QuoteData = quoteData,
            PriceTickSize = 0.01m,
        };
    }

    private static DateTime Minute(int minute)
        => new DateTime(2026, 6, 16, 8, 0, 0, DateTimeKind.Utc).AddMinutes(minute);

    private static CandleTime Time(int minute)
        => CandleTime.AlignFromDateTime(Minute(minute), 1);

    /// <summary>The symbol with a 1m candle on every given minute (relative to 16-06-2026 08:00 UTC)</summary>
    private static (CryptoSymbolInterval symbolInterval, CryptoInterval interval) Prepare(string baseAsset, IEnumerable<int> minutes)
    {
        CryptoSymbol symbol = CreateSymbol(baseAsset);
        CryptoInterval interval = GlobalData.IntervalList[0];
        foreach (int minute in minutes)
            CandleTools.CreateCandle(symbol, interval, Minute(minute), 10m, 11m, 9m, 10m, 100);
        return (symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m), interval);
    }


    [TestMethod]
    public void FullPageBeforeTheWindowStepsOverTheWindow()
    {
        // The page held the 10 minutes before the window, nothing inside it
        var (symbolInterval, interval) = Prepare("EMPA", Enumerable.Range(-10, 10));

        CandleTime? next = CandleBase.NextAfterEmptyWindow(symbolInterval, interval, Time(0), true, Limit, Limit, Time(1000));

        Assert.AreEqual(Time(Limit), next, "the minute after the window of 10 candles");
    }


    [TestMethod]
    public void TheStepIsCappedAtTheLimit()
    {
        var (symbolInterval, interval) = Prepare("EMPB", Enumerable.Range(-10, 10));

        CandleTime? next = CandleBase.NextAfterEmptyWindow(symbolInterval, interval, Time(0), true, Limit, Limit, Time(4));

        Assert.AreEqual(Time(4), next, "never past the current time or the end of the requested range");
    }


    [TestMethod]
    public void NothingToStepWhenTheLimitIsNotAhead()
    {
        var (symbolInterval, interval) = Prepare("EMPC", Enumerable.Range(-10, 10));

        Assert.IsNull(CandleBase.NextAfterEmptyWindow(symbolInterval, interval, Time(0), true, Limit, Limit, Time(0)));
    }


    [TestMethod]
    public void AFailedRequestStopsAsBefore()
    {
        var (symbolInterval, interval) = Prepare("EMPD", Enumerable.Range(-10, 10));

        Assert.IsNull(CandleBase.NextAfterEmptyWindow(symbolInterval, interval, Time(0), false, Limit, Limit, Time(1000)));
    }


    [TestMethod]
    public void APageThatIsNotFullStopsAsBefore()
    {
        // A short page: the market may simply have no newer candles yet
        var (symbolInterval, interval) = Prepare("EMPE", Enumerable.Range(-3, 3));

        Assert.IsNull(CandleBase.NextAfterEmptyWindow(symbolInterval, interval, Time(0), true, 3, Limit, Time(1000)));
    }


    [TestMethod]
    public void ACandleInsideTheWindowStopsAsBefore()
    {
        // The page reached into the window (minute 7): this is not an empty window
        var (symbolInterval, interval) = Prepare("EMPF", Enumerable.Range(-10, 9).Append(7));

        Assert.IsNull(CandleBase.NextAfterEmptyWindow(symbolInterval, interval, Time(0), true, Limit, Limit, Time(1000)));
    }


    // PageAnsweredUpTo (since 04-12-2026): what one page of the gap recheck proves, window 100..109

    [TestMethod]
    public void AFullPageWithOnlyCandlesBeforeTheWindowProvesTheWindow()
    {
        // Bybit during a halt: the newest candles up to the end of the window, all of them before it
        long answered = CandleBase.PageAnsweredUpTo(100, 109, Limit, Limit, null, true, 1000);

        Assert.AreEqual(108, answered, "the whole window except its last minute, the next page asks that one again");
    }


    [TestMethod]
    public void AFullPageWithOnlyCandlesAfterTheWindowProvesNothing()
    {
        // Kraken answers a window it no longer keeps with its newest candles: no candle before the window
        long answered = CandleBase.PageAnsweredUpTo(100, 109, Limit, Limit, null, false, 1000);

        Assert.IsTrue(answered < 100, "skipped, left open");
    }


    [TestMethod]
    public void AFullPageWithOnlyCandlesAfterTheWindowProvesItWhenThePageStartsAtTheWindow()
    {
        // Kraken Perpetual (CATIUSD 02-01-2026): the first candles at or after the start, all after the window
        long answered = CandleBase.PageAnsweredUpTo(100, 109, Limit, Limit, null, false, 1000, true);
        Assert.AreEqual(108, answered);

        // A candle inside the window still limits what is proven
        Assert.AreEqual(104, CandleBase.PageAnsweredUpTo(100, 109, Limit, Limit, 104, false, 1000, true));
    }


    [TestMethod]
    public void OnlyKrakenPerpetualSaysThatAPageStartsAtTheWindow()
    {
        ICandle kraken = new CryptoScanner.Core.Exchange.Kraken.Perpetual.Candle(null!);
        ICandle bybit = new CryptoScanner.Core.Exchange.BybitApi.Perpetual.Candle(null!);

        Assert.IsTrue(kraken.PageStartsAtWindow);
        Assert.IsFalse(bybit.PageStartsAtWindow);
    }


    [TestMethod]
    public void AFullPageProvesUpToItsNewestCandleInTheWindow()
    {
        long answered = CandleBase.PageAnsweredUpTo(100, 109, Limit, Limit, 104, true, 1000);

        Assert.AreEqual(104, answered);
    }


    [TestMethod]
    public void APageThatIsNotFullProvesTheWindowAsBefore()
    {
        Assert.AreEqual(108, CandleBase.PageAnsweredUpTo(100, 109, 3, Limit, 102, false, 1000));
        Assert.AreEqual(108, CandleBase.PageAnsweredUpTo(100, 109, 0, Limit, null, false, 1000));
    }


    [TestMethod]
    public void NeverPastTheLastCompleteMinute()
    {
        Assert.AreEqual(105, CandleBase.PageAnsweredUpTo(100, 109, Limit, Limit, null, true, 105));
        Assert.AreEqual(105, CandleBase.PageAnsweredUpTo(100, 109, 3, Limit, null, false, 105));
    }
}
