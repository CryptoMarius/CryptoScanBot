using CryptoScanner.Config.ViewModels;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// Trading.ProfitExitAfterHours and ProfitExitPercentage: after that many hours a position leaves on the
/// first close that far beyond break-even (PositionMonitor.ProfitExitDue). The way out itself is the one of
/// ExitRequested (StrategyExitTests); the whole trade on real candles is in StobbScenarioTests.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ProfitExitTests
{
    private static readonly DateTime Opened = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private SettingsTrading _saved = null!;

    [TestInitialize]
    public void Setup()
    {
        _saved = GlobalData.Settings.Trading;
        GlobalData.Settings.Trading = new SettingsTrading { ProfitExitAfterHours = 4m, ProfitExitPercentage = 0.1m };
    }

    [TestCleanup]
    public void Cleanup() => GlobalData.Settings.Trading = _saved;

    private static CryptoPosition Position(CryptoTradeSide side = CryptoTradeSide.Long) => new()
    {
        Exchange = null!,
        Symbol = null!,
        Interval = null!,
        CreateTime = Opened,
        Side = side,
        Status = CryptoPositionStatus.Trading,
        TpGridBreakEvenPrice = 100m,
        BreakEvenPrice = 100m,
    };


    [TestMethod]
    public void OffByDefault()
    {
        GlobalData.Settings.Trading = new SettingsTrading();
        Assert.AreEqual(0m, GlobalData.Settings.Trading.ProfitExitAfterHours);
        Assert.AreEqual(0.1m, GlobalData.Settings.Trading.ProfitExitPercentage);
        Assert.IsFalse(PositionMonitor.ProfitExitDue(Position(), 200m, Opened.AddDays(30)));
    }


    [TestMethod]
    [DataRow(CryptoTradeSide.Long, 239, 110.0, false, "one minute too early, however large the profit")]
    [DataRow(CryptoTradeSide.Long, 240, 100.1, true, "on the minute and on the level")]
    [DataRow(CryptoTradeSide.Long, 240, 100.09, false, "just under the level")]
    [DataRow(CryptoTradeSide.Long, 9000, 99.0, false, "at a loss it stays, however old")]
    [DataRow(CryptoTradeSide.Short, 239, 90.0, false, "one minute too early, however large the profit")]
    [DataRow(CryptoTradeSide.Short, 240, 99.9, true, "on the minute and on the level")]
    [DataRow(CryptoTradeSide.Short, 240, 99.91, false, "just above the level")]
    [DataRow(CryptoTradeSide.Short, 9000, 101.0, false, "at a loss it stays, however old")]
    public void DueFromTheDeadlineAndTheLevelOn(CryptoTradeSide side, int minutes, double close, bool expected, string why)
        => Assert.AreEqual(expected, PositionMonitor.ProfitExitDue(Position(side), (decimal)close, Opened.AddMinutes(minutes)), why);


    /// <summary>A take profit that is trailing keeps the position; with the trailing switched off it does not.</summary>
    [TestMethod]
    public void ATrailingTakeProfitIsLeftAlone()
    {
        CryptoPosition position = Position();
        position.TakeProfitTrailStopPrice = 101m;
        GlobalData.Settings.Trading.TakeProfitTrailPercentage = 0.5m;
        Assert.IsFalse(PositionMonitor.ProfitExitDue(position, 102m, Opened.AddHours(5)));

        position.TakeProfitTrailStopPrice = 0m;
        Assert.IsTrue(PositionMonitor.ProfitExitDue(position, 102m, Opened.AddHours(5)), "trailing on, but not started yet");

        position.TakeProfitTrailStopPrice = 101m;
        GlobalData.Settings.Trading.TakeProfitTrailPercentage = 0m;
        Assert.IsTrue(PositionMonitor.ProfitExitDue(position, 102m, Opened.AddHours(5)), "trailing switched off");
    }


    /// <summary>
    /// After TP1 filled the BreakEvenPrice of what is left has dropped far under the price that was paid;
    /// the rule keeps measuring from the break-even price of the fills.
    /// </summary>
    [TestMethod]
    public void APartialTakeProfitDoesNotMoveTheLevel()
    {
        CryptoPosition position = Position();
        position.BreakEvenPrice = 95m;
        Assert.IsFalse(PositionMonitor.ProfitExitDue(position, 97m, Opened.AddHours(5)));
        Assert.IsTrue(PositionMonitor.ProfitExitDue(position, 100.1m, Opened.AddHours(5)));
    }


    [TestMethod]
    public void NothingFilledYet_NeverDue()
    {
        CryptoPosition position = Position();
        position.TpGridBreakEvenPrice = 0m;
        Assert.IsFalse(PositionMonitor.ProfitExitDue(position, 200m, Opened.AddHours(5)));
    }


    /// <summary>
    /// The replay on a coarser base interval only walks the minutes of a candle that can move the position.
    /// A candle inside the trigger prices is one once its best price reaches the level after the deadline.
    /// </summary>
    [TestMethod]
    [DataRow(CryptoTradeSide.Long)]
    [DataRow(CryptoTradeSide.Short)]
    public void TheReplayLooksAtAQuietCandleThatReachesTheLevel(CryptoTradeSide side)
    {
        CryptoPosition position = Position(side);
        position.TriggerPriceTop = 110m;
        position.TriggerPriceBottom = 90m;
        bool isLong = side == CryptoTradeSide.Long;
        var reaches = new CryptoCandle { TickDecimals = 2, Open = 100m, High = isLong ? 100.2m : 100m, Low = isLong ? 100m : 99.8m, Close = 100m };
        var quiet = new CryptoCandle { TickDecimals = 2, Open = 100m, High = 100.05m, Low = 99.95m, Close = 100m };
        CandleTime before = CandleTime.FromDateTime(Opened.AddHours(3));
        CandleTime after = CandleTime.FromDateTime(Opened.AddHours(4));

        Assert.IsTrue(PositionMonitor.CandleCanMovePosition(position, reaches, after));
        Assert.IsFalse(PositionMonitor.CandleCanMovePosition(position, quiet, after));
        Assert.IsFalse(PositionMonitor.CandleCanMovePosition(position, reaches, before));
    }


    /// <summary>The settings screen of the Avalonia scanner: read, save, and the percentage grey while the rule is off.</summary>
    [TestMethod]
    public void SettingsScreen_KeepsBothValues()
    {
        var source = new SettingsTrading { ProfitExitAfterHours = 4.5m, ProfitExitPercentage = 0.2m };
        var target = new SettingsTrading();
        var general = new SettingsGeneral();
        var screen = new TraderMiscSettingsViewModel();
        Assert.IsFalse(screen.ProfitExitEnabled);
        screen.LoadConfig(source, general);
        Assert.IsTrue(screen.ProfitExitEnabled);
        screen.SaveConfig(target, general);
        Assert.AreEqual(4.5m, target.ProfitExitAfterHours);
        Assert.AreEqual(0.2m, target.ProfitExitPercentage);
    }
}
