using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using SettingsPauseRule = CryptoScanner.Core.Settings.PauseTradingRule;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// A pause rule with a direction pauses only one side (04-12-2026). Until then every rule measured the
/// range between high and low and paused long and short together, so a fast fall also stopped the
/// shorts and a fast rise the longs. Down measures the fall to the latest close and pauses long, Up
/// the rise to the latest close and pauses short; Both is the original rule.
/// </summary>
[TestClass]
[DoNotParallelize]
public class TradingRulesDirectionTests : TestBase
{
    private List<SettingsPauseRule> _savedRules = [];
    private CryptoSymbol _symbol = null!;
    private CandleTime _lastOpenTime;

    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        _savedRules = GlobalData.Settings.Trading.PauseTradingRules;
        CryptoDatabase database = new();
        database.Open();
        _symbol = CreateTestSymbol(database);
    }

    [TestCleanup]
    public void Restore()
    {
        GlobalData.Settings.Trading.PauseTradingRules = _savedRules;
        _symbol.ClearCandles();
    }


    private static void UseRule(CryptoPauseDirection direction) =>
        GlobalData.Settings.Trading.PauseTradingRules =
        [
            new SettingsPauseRule
            {
                Symbol = "TESTUSDT",
                Percentage = 2.5,
                Candles = 5,
                Interval = CryptoIntervalPeriod.interval1m,
                CoolDown = 20,
                Direction = direction,
            }
        ];

    /// <summary>Five 1m candles, (open, high, low, close) each.</summary>
    private void Candles(params (decimal o, decimal h, decimal l, decimal c)[] candles)
    {
        CryptoInterval interval1m = GlobalData.IntervalList.First(x => x.IntervalPeriod == CryptoIntervalPeriod.interval1m);
        CandleTime start = CandleTime.AlignFromDateTime(new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc), 1);
        for (int i = 0; i < candles.Length; i++)
        {
            var (o, h, l, c) = candles[i];
            CandleTools.CreateCandle(_symbol, interval1m, (start + (uint)i).ToDateTime(), o, h, l, c, 1);
        }
        _lastOpenTime = start + (uint)(candles.Length - 1);
    }

    // From 100 to 97: a fall of 3% from the high, a range of 3.1%
    private void Fall() => Candles((100, 100, 100, 100), (100, 100, 100, 100), (100, 100, 100, 100), (100, 100, 98, 98), (98, 98, 97, 97));

    // From 97 to 100: a rise of 3.1% from the low, a range of 3.1%
    private void Rise() => Candles((97, 97, 97, 97), (97, 97, 97, 97), (97, 97, 97, 97), (97, 99, 97, 99), (99, 100, 99, 100));

    private (bool longMayEnter, bool shortMayEnter) Check()
    {
        var data = new CryptoExchangeData();
        bool longOk = TradingRules.CheckTradingRules(data, CryptoTradeSide.Long, _lastOpenTime, 1);
        bool shortOk = TradingRules.CheckTradingRules(data, CryptoTradeSide.Short, _lastOpenTime, 1);
        return (longOk, shortOk);
    }


    [TestMethod]
    public void Down_OnAFall_PausesOnlyLong()
    {
        UseRule(CryptoPauseDirection.Down);
        Fall();

        var (longOk, shortOk) = Check();

        Assert.IsFalse(longOk, "a fall of 3% is above the 2.5% of the rule");
        Assert.IsTrue(shortOk, "a falling market is no reason to stop the shorts");
    }


    [TestMethod]
    public void Down_OnARise_PausesNothing()
    {
        UseRule(CryptoPauseDirection.Down);
        Rise();

        var (longOk, shortOk) = Check();

        Assert.IsTrue(longOk, "the range is 3.1%, but the close stands at the high: no fall");
        Assert.IsTrue(shortOk);
    }


    [TestMethod]
    public void Up_OnARise_PausesOnlyShort()
    {
        UseRule(CryptoPauseDirection.Up);
        Rise();

        var (longOk, shortOk) = Check();

        Assert.IsTrue(longOk);
        Assert.IsFalse(shortOk, "a rise of 3.1% is above the 2.5% of the rule");
    }


    [TestMethod]
    public void Up_OnAFall_PausesNothing()
    {
        UseRule(CryptoPauseDirection.Up);
        Fall();

        var (longOk, shortOk) = Check();

        Assert.IsTrue(longOk);
        Assert.IsTrue(shortOk, "the close stands at the low: no rise");
    }


    [TestMethod]
    public void Both_OnAFall_PausesLongAndShort_AsBefore()
    {
        UseRule(CryptoPauseDirection.Both);
        Fall();

        var (longOk, shortOk) = Check();

        Assert.IsFalse(longOk);
        Assert.IsFalse(shortOk, "the original rule: the range pauses both sides");
    }


    [TestMethod]
    public void Both_OnARise_PausesLongAndShort_AsBefore()
    {
        UseRule(CryptoPauseDirection.Both);
        Rise();

        var (longOk, shortOk) = Check();

        Assert.IsFalse(longOk);
        Assert.IsFalse(shortOk);
    }


    [TestMethod]
    public void BelowThePercentage_PausesNothing()
    {
        UseRule(CryptoPauseDirection.Down);
        // From 100 to 98: a fall of 2%, below the 2.5% of the rule
        Candles((100, 100, 100, 100), (100, 100, 100, 100), (100, 100, 100, 100), (100, 100, 99, 99), (99, 99, 98, 98));

        var (longOk, shortOk) = Check();

        Assert.IsTrue(longOk);
        Assert.IsTrue(shortOk);
    }


    [TestMethod]
    public void ARuleWithoutDirection_ReadsAsBoth()
    {
        // A settings file or a run from before 04-12-2026 has no Direction
        var rule = System.Text.Json.JsonSerializer.Deserialize<SettingsPauseRule>(
            """{"Symbol":"","Percentage":1.5,"Candles":5,"Interval":2,"CoolDown":20}""")!;

        Assert.AreEqual(CryptoPauseDirection.Both, rule.Direction);
    }
}
