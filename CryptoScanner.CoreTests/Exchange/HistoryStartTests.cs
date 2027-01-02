using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;

namespace CryptoScanner.CoreTests.Exchanges;

/// <summary>
/// CandleBase.StartOfHistory: a long fetch starts at the first week the exchange has candles of, so the
/// time before a listing is not walked through page by page.
/// </summary>
[TestClass]
public class HistoryStartTests
{
    private static CandleTime Time(int year, int month, int day, int hour = 0, int minute = 0)
        => CandleTime.AlignFromDateTime(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc), 1);

    private static readonly CandleTime From = Time(2024, 12, 30, 23, 50);
    private static readonly CandleTime Until = Time(2026, 12, 31);


    [TestMethod]
    public void ACoinListedLaterStartsAtItsFirstWeek()
    {
        // PNUT-USDC: listed 12-03-2026, its first week opens on Monday 09-03-2026
        Assert.AreEqual(Time(2026, 3, 9), CandleBase.StartOfHistory(Time(2026, 3, 9), From, Until, 1));
    }


    [TestMethod]
    public void ACoinThatExistedAlreadyStartsWhereItWasAsked()
    {
        Assert.AreEqual(From, CandleBase.StartOfHistory(Time(2024, 12, 30), From, Until, 1));
        Assert.AreEqual(From, CandleBase.StartOfHistory(From, From, Until, 1));
    }


    [TestMethod]
    public void WithoutAnAnswerNothingIsSkipped()
    {
        Assert.AreEqual(From, CandleBase.StartOfHistory(null, From, Until, 1));
    }


    [TestMethod]
    public void NeverPastTheEndOfTheFetch()
    {
        CandleTime until = Time(2026, 1, 1);
        Assert.AreEqual(until, CandleBase.StartOfHistory(Time(2026, 3, 9), From, until, 1));
    }


    [TestMethod]
    public void TheStartLiesOnTheGridOfTheInterval()
    {
        CandleTime start = CandleBase.StartOfHistory(Time(2026, 3, 9), From, Until, 3 * 24 * 60);

        Assert.AreEqual(0u, start.Minutes % (3 * 24 * 60));
        Assert.IsTrue(start <= Time(2026, 3, 9), "rounded down, no candle is lost");
    }
}
