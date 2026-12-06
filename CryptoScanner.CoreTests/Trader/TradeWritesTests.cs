using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.CoreTests;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Trader.Tests;

/// <summary>
/// The emulator writes the rows of the trader at the end of the minute (TradeWrites,
/// ThreadSaveObjects.DeferTradeWrites). What the trader does in memory must be exactly the same as
/// with direct writes; only the moment the row reaches the database moves, and after the flush the
/// row holds the latest state.
/// </summary>
[TestClass]
public class TradeWritesTests : TestBase
{
    private ThreadSaveObjects? savedQueue;

    [TestInitialize]
    public void Init()
    {
        InitTestSession();
        GlobalData.Settings.Trading.TradeVia = CryptoTradeVia.PaperTrade;
        savedQueue = GlobalData.ThreadSaveObjects;
        GlobalData.ThreadSaveObjects = new ThreadSaveObjects { DeferTradeWrites = true };
    }

    [TestCleanup]
    public void Cleanup()
    {
        GlobalData.ThreadSaveObjects = savedQueue;
    }

    [TestMethod]
    public void Update_Reaches_The_Database_At_The_Flush_With_The_Latest_State()
    {
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoPosition position = PositionTools.CreatePosition(symbol, "stobb", CryptoTradeSide.Long, "Test",
            symbol.Data.SymbolIntervalList[0], new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        database.Connection.Insert(position);
        Assert.IsTrue(position.Id > 0, "a position is inserted directly, its Id is needed at once");

        position.Profit = 1.5m;
        TradeWrites.Update(database, position);
        position.Profit = 2.5m;
        TradeWrites.Update(database, position);

        Assert.AreEqual(0m, database.Connection.Get<CryptoPosition>(position.Id).Profit, "nothing written before the flush");

        GlobalData.ThreadSaveObjects!.Flush();
        Assert.AreEqual(2.5m, database.Connection.Get<CryptoPosition>(position.Id).Profit, "the latest state is written");
    }

    [TestMethod]
    public void Asset_Change_Is_The_Same_In_Memory_And_Written_At_The_Flush()
    {
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        DeleteAllPositionRelatedStuff(database);

        var assets = GlobalData.ActiveExchange!.Data.AssetList;
        assets.TryRemove(symbol.Base, out _);
        CryptoAsset quote = assets.GetOrAdd(symbol.Quote, _ => new CryptoAsset { Name = symbol.Quote });
        quote.Total = 1000m;
        quote.Locked = 0m;
        quote.Free = 1000m;
        quote.ExchangeId = GlobalData.ActiveExchange.Id;
        if (quote.Id == 0)
            database.Connection.Insert(quote);
        else
            database.Connection.Update(quote);

        // A long entry fill: 2 TEST for 100 USDT
        PaperAssets.Change(GlobalData.ActiveExchange, symbol, CryptoTradeSide.Long, CryptoOrderSide.Buy,
            CryptoOrderStatus.Filled, 2m, 100m, "test");

        Assert.AreEqual(900m, quote.Total, "the balance in memory changes at once, as before");
        Assert.IsTrue(assets.TryGetValue(symbol.Base, out CryptoAsset? baseAsset));
        Assert.AreEqual(2m, baseAsset!.Total);
        Assert.AreEqual(0, baseAsset.Id, "the new base asset is not inserted before the flush");
        Assert.AreEqual(1000m, database.Connection.Get<CryptoAsset>(quote.Id).Total, "the row waits for the flush");

        // The take profit sells it all again: the base asset is dropped from the list before the
        // flush, so it must not be inserted at all.
        PaperAssets.Change(GlobalData.ActiveExchange, symbol, CryptoTradeSide.Long, CryptoOrderSide.Sell,
            CryptoOrderStatus.Filled, 2m, 110m, "test");
        Assert.IsFalse(assets.ContainsKey(symbol.Base), "nothing left of the base asset");

        GlobalData.ThreadSaveObjects!.Flush();
        Assert.AreEqual(1010m, database.Connection.Get<CryptoAsset>(quote.Id).Total, "the quote row holds the latest balance");
        Assert.AreEqual(0, baseAsset.Id, "a base asset that came and went within the minute never reaches the database");
    }
}
