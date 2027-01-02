using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The verdict of the nightly candle report: whether the stored days are the ones of the exchange, and from which
/// day on a run is possible. The cases are the faults that stood in the report as OK in December 2026.
/// </summary>
[TestClass]
public class CandleUsabilityTests
{
    private static readonly DateTime From = new(2026, 1, 1);
    private static readonly DateTime Until = new(2026, 10, 1);
    private static readonly HashSet<string> Reference = ["BTCUSDT"];

    private static Dictionary<string, List<DateTime>> Coins(int count)
    {
        Dictionary<string, List<DateTime>> coins = new() { ["BTCUSDT"] = [] };
        for (int i = 1; i < count; i++)
            coins[$"C{i:000}USDT"] = [];
        return coins;
    }

    private static List<DateTime> Days(DateTime first, DateTime last)
        => Enumerable.Range(0, (int)(last - first).TotalDays + 1).Select(i => first.AddDays(i)).ToList();


    [TestMethod]
    public void Judge_SameDay_IsRight()
        => Assert.AreEqual(DayProblem.None, CandleUsability.Judge(new DayTotal(110, 90, 100, 5_000_000, 1440), new DayTotal(110, 90, 100, 5_050_000, 1)));

    [TestMethod]
    public void Judge_NothingStored_IsMissing()
        => Assert.AreEqual(DayProblem.Missing, CandleUsability.Judge(null, new DayTotal(110, 90, 100, 5_000_000, 1)));

    [TestMethod]
    public void Judge_FlatWhileTheExchangeTraded_IsFlat()
        => Assert.AreEqual(DayProblem.Flat, CandleUsability.Judge(new DayTotal(100, 100, 100, 0, 1440), new DayTotal(110, 90, 100, 5_000_000, 1)));

    [TestMethod]
    public void Judge_FlatAndTheExchangeDidNotTrade_IsRight()
        => Assert.AreEqual(DayProblem.None, CandleUsability.Judge(new DayTotal(100, 100, 100, 0, 1440), new DayTotal(100, 100, 100, 0, 1)));

    [TestMethod]
    public void Judge_PricesOfAnotherCoin_IsPrice()
        => Assert.AreEqual(DayProblem.Price, CandleUsability.Judge(new DayTotal(112, 108, 110, 5_000, 1440), new DayTotal(0.061, 0.059, 0.06, 5_000, 1)));

    [TestMethod]
    public void Judge_HalfADayFlat_IsVolume()
        => Assert.AreEqual(DayProblem.Volume, CandleUsability.Judge(new DayTotal(110, 90, 100, 2_500_000, 1440), new DayTotal(110, 90, 100, 5_000_000, 1)));


    [TestMethod]
    public void Judge_HalfADayFlatAndThePeakInThatHalf_IsVolume()
        => Assert.AreEqual(DayProblem.Volume, CandleUsability.Judge(new DayTotal(101, 99, 100, 1_000_000, 1440), new DayTotal(110, 90, 100, 5_000_000, 1)));

    [TestMethod]
    public void Judge_VolumeInTheBase_IsTooMuchVolume()
        => Assert.AreEqual(DayProblem.TooMuchVolume, CandleUsability.Judge(new DayTotal(0.0049, 0.0048, 0.0048, 37_310_615, 1440), new DayTotal(0.0049, 0.0048, 0.0048, 215_180, 1)));


    [TestMethod]
    public void Judge_ListingDayWithAHugeRange_IsNotJudgedOnItsVolume()
        => Assert.AreEqual(DayProblem.None, CandleUsability.Judge(new DayTotal(3.8, 0.16667, 0.38627, 2_326_392, 1440), new DayTotal(3.8, 0.16667, 0.38627, 13_228_183, 1)));


    [TestMethod]
    public void Determine_EverythingRight_StartsOnTheFirstDay()
    {
        UsableResult result = CandleUsability.Determine(Coins(100), Reference, From, Until);
        Assert.IsTrue(result.Usable);
        Assert.AreEqual(From, result.From);
        Assert.AreEqual(0, result.Without.Count);
    }

    [TestMethod]
    public void Determine_AFewWrongCoins_AreLeftOut()
    {
        Dictionary<string, List<DateTime>> coins = Coins(100);
        coins["C001USDT"] = Days(new(2026, 8, 2), new(2026, 9, 30));
        coins["C002USDT"] = Days(new(2026, 3, 1), new(2026, 3, 1));
        UsableResult result = CandleUsability.Determine(coins, Reference, From, Until);
        Assert.IsTrue(result.Usable);
        Assert.AreEqual(From, result.From);
        CollectionAssert.AreEqual(new List<string> { "C001USDT", "C002USDT" }, result.Without);
    }

    [TestMethod]
    public void Determine_AllCoinsStartOnTheSeventh_StartsThere()
    {
        Dictionary<string, List<DateTime>> coins = Coins(100);
        foreach (string name in coins.Keys.ToList())
            coins[name] = Days(From, new(2026, 1, 6));
        UsableResult result = CandleUsability.Determine(coins, Reference, From, Until);
        Assert.IsTrue(result.Usable);
        Assert.AreEqual(new DateTime(2026, 1, 7), result.From);
        Assert.AreEqual(0, result.Without.Count);
    }

    [TestMethod]
    public void Determine_AllCoinsStartInSeptember_IsNotUsable()
    {
        Dictionary<string, List<DateTime>> coins = Coins(100);
        foreach (string name in coins.Keys.ToList())
            coins[name] = Days(From, new(2026, 9, 28));
        UsableResult result = CandleUsability.Determine(coins, Reference, From, Until);
        Assert.IsFalse(result.Usable);
        Assert.AreEqual(new DateTime(2026, 9, 29), result.From);
    }

    [TestMethod]
    public void Determine_BitcoinWrong_IsNotUsable()
    {
        Dictionary<string, List<DateTime>> coins = Coins(100);
        coins["BTCUSDT"] = [new(2026, 8, 23)];
        UsableResult result = CandleUsability.Determine(coins, Reference, From, Until);
        Assert.IsFalse(result.Usable);
        Assert.AreEqual(new DateTime(2026, 8, 24), result.From);
    }

    [TestMethod]
    public void Determine_WrongDaysAfterThePeriod_DoNotCount()
    {
        Dictionary<string, List<DateTime>> coins = Coins(100);
        foreach (string name in coins.Keys.ToList())
            coins[name] = Days(new(2026, 12, 29), new(2026, 12, 30));
        Assert.IsTrue(CandleUsability.Determine(coins, Reference, From, Until).Usable);
    }

    [TestMethod]
    public void Determine_NothingChecked_IsNotUsable()
        => Assert.IsFalse(CandleUsability.Determine(new Dictionary<string, List<DateTime>>(), Reference, From, Until).Usable);
}
