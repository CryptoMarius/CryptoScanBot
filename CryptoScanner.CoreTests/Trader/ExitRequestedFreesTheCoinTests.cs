using CryptoScanner.Analyzers.XsMom;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// A position its strategy already asked out of (ExitRequested) no longer makes the coin full
/// (PositionTools.OccupyingPositionsOf, 01-12-2026). xsmom asks a long out at the rebalance moment and
/// wants the short on the same candle; the long closes a minute later, so with the old count the short
/// signal was skipped and the next chance came a week later (150 entries in run 2384). Everything that
/// manages or closes positions keeps seeing the leaving position.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ExitRequestedFreesTheCoinTests : TestBase
{
    private const string Strategy = "xsmom";

    private static int _nextId = 9100;
    private int _savedMaxPerCoin;

    private static CryptoSymbol Setup()
    {
        InitTestSession();
        RegisterPlugin(new XsMomPlugin());
        CryptoDatabase database = new();
        database.Open();
        DeleteAllPositionRelatedStuff(database);
        GlobalData.ActiveExchange!.Data.PositionList.Clear();
        GlobalData.Settings.Trading.TradeVia = CryptoTradeVia.PaperTrade;
        return CreateTestSymbol(database);
    }

    private static CryptoPosition AddPosition(CryptoSymbol symbol, CryptoTradeSide side, CryptoPositionStatus status = CryptoPositionStatus.Trading)
    {
        CryptoPosition position = PositionTools.CreatePosition(symbol, Strategy, side, "ExitRequestedFreesTheCoinTest",
            symbol.Data.SymbolIntervalList[0], DateTime.UtcNow.AddDays(-7));
        position.Id = Interlocked.Increment(ref _nextId);
        position.Status = status;
        GlobalData.ActiveExchange!.Data.PositionList[PositionTools.PositionListKey(position)] = position;
        return position;
    }

    private CryptoTradeVia _savedTradeVia;

    [TestInitialize]
    public void SaveSettings()
    {
        _savedMaxPerCoin = GlobalData.Settings.Trading.MaxPositionsPerCoin;
        _savedTradeVia = GlobalData.Settings.Trading.TradeVia;
    }

    [TestCleanup]
    public void RestoreSettings()
    {
        GlobalData.Settings.Trading.MaxPositionsPerCoin = _savedMaxPerCoin;
        GlobalData.Settings.Trading.TradeVia = _savedTradeVia;
        GlobalData.ActiveExchange?.Data.PositionList.Clear();
    }


    /// <summary>
    /// Via Altrady (one position per market) the leaving position keeps the coin full as before: an
    /// order of the other side would shrink it there, and Altrady's close would take the new one along.
    /// </summary>
    [TestMethod]
    public void ViaAltrady_ALeavingPosition_StillMakesTheCoinFull()
    {
        CryptoSymbol symbol = Setup();
        GlobalData.Settings.Trading.MaxPositionsPerCoin = 1;
        CryptoPosition leaving = AddPosition(symbol, CryptoTradeSide.Long);
        leaving.ExitRequested = true;

        foreach (CryptoTradeVia via in new[] { CryptoTradeVia.Altrady, CryptoTradeVia.PaperTradingAndAltrady, CryptoTradeVia.RealTrading })
        {
            GlobalData.Settings.Trading.TradeVia = via;
            Assert.AreEqual(1, PositionTools.OccupyingPositionsOf(GlobalData.ActiveExchange!, symbol).Count, via.ToString());
            Assert.IsFalse(SymbolTools.CheckAvailableSlotsSymbol(GlobalData.ActiveExchange!, symbol, PositionTools.MaxPositionsPerCoin, out _), via.ToString());
        }
    }


    /// <summary>The ordinary rule is untouched: an open position fills the coin (one per coin).</summary>
    [TestMethod]
    public void AnOpenPosition_StillMakesTheCoinFull()
    {
        CryptoSymbol symbol = Setup();
        GlobalData.Settings.Trading.MaxPositionsPerCoin = 1;
        AddPosition(symbol, CryptoTradeSide.Long);

        Assert.AreEqual(1, PositionTools.OccupyingPositionsOf(GlobalData.ActiveExchange!, symbol).Count);
        Assert.IsFalse(SymbolTools.CheckAvailableSlotsSymbol(GlobalData.ActiveExchange!, symbol, PositionTools.MaxPositionsPerCoin, out _));
    }


    /// <summary>
    /// The long its strategy asked out of leaves the slot free for the short of the same candle, while
    /// the lists that manage and close positions still hold it.
    /// </summary>
    [TestMethod]
    public void ALeavingPosition_FreesTheCoin_ButStaysInTheOrdinaryList()
    {
        CryptoSymbol symbol = Setup();
        GlobalData.Settings.Trading.MaxPositionsPerCoin = 1;
        CryptoPosition leaving = AddPosition(symbol, CryptoTradeSide.Long);
        leaving.ExitRequested = true;

        Assert.AreEqual(0, PositionTools.OccupyingPositionsOf(GlobalData.ActiveExchange!, symbol).Count);
        Assert.IsTrue(SymbolTools.CheckAvailableSlotsSymbol(GlobalData.ActiveExchange!, symbol, PositionTools.MaxPositionsPerCoin, out string reaction), reaction);

        CollectionAssert.AreEqual(new[] { leaving }, PositionTools.OrdinaryPositionsOf(GlobalData.ActiveExchange!, symbol));
        Assert.AreSame(leaving, PositionTools.HasPosition(GlobalData.ActiveExchange!, symbol));
    }


    /// <summary>
    /// Once the short of the flip is open the coin is full again: a leaving long plus a new short is
    /// one occupying position, so no third position can come in on the same candle.
    /// </summary>
    [TestMethod]
    public void AfterTheFlip_TheNewPositionFillsTheCoinAgain()
    {
        CryptoSymbol symbol = Setup();
        GlobalData.Settings.Trading.MaxPositionsPerCoin = 1;
        CryptoPosition leaving = AddPosition(symbol, CryptoTradeSide.Long);
        leaving.ExitRequested = true;
        CryptoPosition flipped = AddPosition(symbol, CryptoTradeSide.Short);

        List<CryptoPosition> occupying = PositionTools.OccupyingPositionsOf(GlobalData.ActiveExchange!, symbol);
        CollectionAssert.AreEqual(new[] { flipped }, occupying);
        Assert.IsFalse(SymbolTools.CheckAvailableSlotsSymbol(GlobalData.ActiveExchange!, symbol, PositionTools.MaxPositionsPerCoin, out _));
        Assert.AreEqual(2, PositionTools.OrdinaryPositionsOf(GlobalData.ActiveExchange!, symbol).Count);
    }
}
