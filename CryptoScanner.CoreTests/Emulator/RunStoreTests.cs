using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Dapper;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// RunStore (11-12-2026): during an emulator run every row of the run stays in memory and gets its Id
/// at the moment the database used to give it one. Together with RunStatisticsEquivalenceTests (the
/// totals) this pins down what the trader, the zones, the signals and the paper balances see.
/// </summary>
[TestClass]
public class RunStoreTests : TestBase
{
    private static readonly DateTime Opened = new(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc);

    private ThreadSaveObjects? savedQueue;
    private CryptoDatabase database = null!;
    private CryptoSymbol symbol = null!;
    private int runId;


    [TestInitialize]
    public void Init()
    {
        InitTestSession();
        GlobalData.Settings.Trading.TradeVia = CryptoTradeVia.PaperTrade;
        savedQueue = GlobalData.ThreadSaveObjects;
        RunStore.Clear();

        database = new CryptoDatabase();
        database.Open();
        symbol = CreateTestSymbol(database);
        DeleteAllPositionRelatedStuff(database);
        AssetSnapshotTools.Reset();
        runId = (int)database.Connection.Insert(new CryptoEmulatorRun { StartedAt = Opened, FromDate = Opened, ToDate = Opened.AddDays(2), ConfigJson = "{}" });
        GlobalData.CurrentEmulatorRunId = runId;
    }

    [TestCleanup]
    public void Cleanup()
    {
        RunStore.Clear();
        foreach (CryptoPosition position in GlobalData.ActiveExchange!.Data.PositionList.Values.ToList())
            PositionTools.RemovePosition(GlobalData.ActiveExchange, position, addToClosed: false);
        GlobalData.ThreadSaveObjects = savedQueue;
        GlobalData.CurrentEmulatorRunId = null;
        RunStatisticsEquivalenceTests.DeleteRuns(database, runId);
        database.Dispose();
    }


    /// <summary>Start a run the way ReplayRunner does.</summary>
    private void StartRun()
    {
        GlobalData.ThreadSaveObjects = new ThreadSaveObjects { DeferTradeWrites = true };
        RunStore.Start(database, runId);
    }


    private CryptoPosition NewPosition(decimal invested = 100m)
    {
        CryptoPosition position = PositionTools.CreatePosition(symbol, "stobb", CryptoTradeSide.Long, "Test",
            symbol.Data.SymbolIntervalList[0], Opened);
        position.EmulatorRunId = runId;
        position.Status = CryptoPositionStatus.Trading;
        position.Invested = invested;
        TradeWrites.InsertPositionRow(database, position);
        PositionTools.ExtendPosition(database, position, CryptoPartPurpose.Entry,
            symbol.Data.SymbolIntervalList[0].Interval, "stobb", 10m, Opened);
        return position;
    }


    private CryptoZone NewZone() => new()
    {
        Kind = CryptoZoneKind.DominantLevel,
        Strength = CryptoZoneStrength.Strong,
        ExchangeId = symbol.ExchangeId,
        Exchange = symbol.Exchange,
        SymbolId = symbol.Id,
        Symbol = symbol,
        IntervalId = symbol.Data.SymbolIntervalList[0].Interval.Id,
        Interval = symbol.Data.SymbolIntervalList[0].Interval,
        Side = CryptoTradeSide.Long,
        Bottom = 9m,
        Top = 10m,
        OpenTime = new CandleTime(1),
    };


    private CryptoSignal NewSignal() => new()
    {
        Exchange = symbol.Exchange,
        ExchangeId = symbol.ExchangeId,
        Symbol = symbol,
        SymbolId = symbol.Id,
        Interval = symbol.Data.SymbolIntervalList[0].Interval,
        IntervalId = symbol.Data.SymbolIntervalList[0].Interval.Id,
        Candle = null,
        Side = CryptoTradeSide.Long,
        Strategy = "stobb",
        OpenDate = Opened,
        CloseDate = Opened.AddMinutes(5),
        SignalPrice = 10m,
        EmulatorRunId = runId,
    };


    [TestMethod]
    public void TheIdsContinueAboveTheRowsInTheTables()
    {
        // A row from before the run (the live scanner writes directly)
        GlobalData.ThreadSaveObjects = new ThreadSaveObjects();
        CryptoPosition before = NewPosition();
        Assert.IsTrue(before.Id > 0);

        StartRun();
        CryptoPosition first = NewPosition();
        CryptoPosition second = NewPosition();

        // Above the table; the counter only grows within the process, so an earlier run of this
        // session may have taken a few numbers in between
        Assert.IsTrue(first.Id > before.Id);
        Assert.AreEqual(first.Id + 1, second.Id);
        Assert.IsTrue(first.PartList.Values.Single().Id > before.PartList.Values.Single().Id);
        Assert.AreEqual(0, database.Connection.ExecuteScalar<int>("select count(*) from Position where Id > @id", new { id = before.Id }));
    }


    [TestMethod]
    public void NothingOfTheRunReachesTheTables()
    {
        StartRun();
        Dictionary<string, int> before = RunStatisticsEquivalenceTests.CountRows(database);

        CryptoPosition position = NewPosition();
        CryptoOrder order = new()
        {
            Exchange = symbol.Exchange, ExchangeId = symbol.ExchangeId, Symbol = symbol, SymbolId = symbol.Id,
            OrderId = "store-" + Guid.NewGuid().ToString("N"), CreateTime = Opened, UpdateTime = Opened,
        };
        TradeWrites.Insert(database, order);
        TradeWrites.Update(database, position);
        GlobalData.ThreadSaveObjects!.AddToQueue(NewSignal());
        GlobalData.ThreadSaveObjects.AddToQueue(NewZone());
        PaperAssets.CreateAsset(GlobalData.ActiveExchange!, "STORECOIN", 50m);
        GlobalData.ThreadSaveObjects.Flush();
        AssetSnapshotTools.Capture(GlobalData.ActiveExchange!, Opened);
        AssetAdjustmentTools.Record(GlobalData.ActiveExchange!, "USDT", 100m, 200m, CryptoAssetAdjustmentReason.ManualCorrection);

        Assert.IsTrue(order.Id > 0, "the order got its Id at the flush, as from the insert");
        Assert.IsTrue(GlobalData.ActiveExchange!.Data.AssetList["STORECOIN"].Id > 0);
        Dictionary<string, int> after = RunStatisticsEquivalenceTests.CountRows(database);
        foreach ((string table, int count) in before)
            Assert.AreEqual(count, after[table], table);
    }


    [TestMethod]
    public void ANewZoneGetsItsIdAndRunAtTheFlushAndADeleteMarkerItsIdBack()
    {
        StartRun();
        CryptoZone zone = NewZone();
        GlobalData.ThreadSaveObjects!.AddToQueue(zone);
        Assert.AreEqual(0, zone.Id, "not before the flush, as with the database");
        GlobalData.ThreadSaveObjects.Flush();
        Assert.IsTrue(zone.Id > 0);
        Assert.AreEqual(runId, zone.EmulatorRunId);

        int id = zone.Id;
        zone.Id = -id;
        GlobalData.ThreadSaveObjects.AddToQueue(zone);
        GlobalData.ThreadSaveObjects.Flush();
        Assert.AreEqual(id, zone.Id, "a delete gives the zone its Id back (WriteObject did Math.Abs)");
    }


    [TestMethod]
    public void ASignalIsCountedOnceHoweverOftenItIsQueued()
    {
        StartRun();
        CryptoSignal signal = NewSignal();
        GlobalData.ThreadSaveObjects!.AddToQueue(signal);
        GlobalData.ThreadSaveObjects.AddToQueue(signal);
        GlobalData.ThreadSaveObjects.Flush();
        GlobalData.ThreadSaveObjects.AddToQueue(signal);
        GlobalData.ThreadSaveObjects.AddToQueue(NewSignal());
        GlobalData.ThreadSaveObjects.Flush();

        Assert.AreEqual(2, RunStore.TakeResult(runId)!.SignalCount);
    }


    [TestMethod]
    public void AnAssetThatLeftTheListGetsNoId()
    {
        StartRun();
        CryptoAsset gone = new() { ExchangeId = GlobalData.ActiveExchange!.Id, Name = "GONECOIN" };
        GlobalData.ThreadSaveObjects!.Defer(gone);
        GlobalData.ThreadSaveObjects.Flush();
        Assert.AreEqual(0, gone.Id, "not in the asset list: the flush deleted it instead of inserting it");
    }


    /// <summary>
    /// A position that closed but is still in the position list can be reopened (TradeTools). Its line
    /// is only made once it has left the list, so the line has the end state.
    /// </summary>
    [TestMethod]
    public void AClosedPositionThatIsStillListedIsReducedOnlyWhenItLeaves()
    {
        StartRun();
        CryptoPosition position = NewPosition();
        PositionTools.AddPosition(position);
        position.CloseTime = Opened.AddHours(1);
        position.Profit = 1m;
        position.Status = CryptoPositionStatus.Ready;
        GlobalData.ThreadSaveObjects!.Flush();

        // Reopened, and closed again later with another result
        position.CloseTime = null;
        position.Status = CryptoPositionStatus.Trading;
        GlobalData.ThreadSaveObjects.Flush();
        position.CloseTime = Opened.AddHours(5);
        position.Profit = 7.5m;
        position.Status = CryptoPositionStatus.Ready;
        PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, addToClosed: false);
        GlobalData.ThreadSaveObjects.Flush();

        RunStore.Close();
        RunStore.RunResult result = RunStore.TakeResult(runId)!;
        Assert.AreEqual(0, result.Open.Count);
        Assert.AreEqual(1, result.Closed.Count, "counted once, with its end state");
        Assert.AreEqual(7.5m, result.Closed.Profit);
        Assert.AreEqual(5 * 3600.0, result.Closed.DurationMax);
    }


    [TestMethod]
    public void AnOpenPositionIsValuedAtThePriceOfTheLastDayWhenTheRunCloses()
    {
        StartRun();
        CryptoPosition position = NewPosition(invested: 100m);
        position.Quantity = 10m;
        position.Returned = 0m;
        position.Commission = 0.1m;
        position.Funding = -0.05m;
        foreach ((DateTime day, decimal price) in new[] { (Opened.Date, 9m), (Opened.Date.AddDays(1), 12m) })
            RunStore.ReplaceSnapshotDay(day, [new CryptoAssetSnapshot { EmulatorRunId = runId, ExchangeId = symbol.ExchangeId,
                SnapshotDate = day, Name = symbol.Base, ReferenceCoin = "USDT", Price = price }]);

        RunStore.Close();
        RunPosition line = RunStore.TakeResult(runId)!.Open.Single();

        // 0 + 10 x 12 - 100 - 0,1 - 0,05
        Assert.AreEqual(19.85m, line.OpenPnl);
    }


    [TestMethod]
    public void TheCapitalLineOfTheRunIsReadFromMemory()
    {
        StartRun();
        CryptoAsset usdt = PaperAssets.FindOrCreateAsset(GlobalData.ActiveExchange!, "USDT");
        usdt.Total = 1000m;
        usdt.Free = 1000m;
        AssetSnapshotTools.Capture(GlobalData.ActiveExchange!, Opened);
        usdt.Total = 1100m;
        usdt.Free = 1100m;
        AssetSnapshotTools.Capture(GlobalData.ActiveExchange!, Opened);
        AssetSnapshotTools.Capture(GlobalData.ActiveExchange!, Opened.AddDays(1));

        List<AssetSnapshotTools.AssetSnapshotDay> days = AssetSnapshotTools.LoadDailyTotals(runId);
        Assert.AreEqual(2, days.Count, "a second capture of a day replaces it");
        Assert.AreEqual(1100m, days[0].Value);
        Assert.AreEqual(0, database.Connection.ExecuteScalar<int>("select count(*) from AssetSnapshot where EmulatorRunId = @runId", new { runId }));

        // After the run the result is handed out once; then the store is empty again
        RunStore.Close();
        Assert.AreEqual(2, AssetSnapshotTools.LoadDailyTotals(runId).Count, "still there until it is taken");
        Assert.IsNotNull(RunStore.TakeResult(runId));
        Assert.IsNull(RunStore.TakeResult(runId));
        Assert.AreEqual(0, AssetSnapshotTools.LoadDailyTotals(runId).Count);
    }


    [TestMethod]
    public void WhileTheRunGoesTheResultCanBeReadWithoutEmptyingTheStore()
    {
        StartRun();
        NewPosition();
        Assert.AreEqual(1, RunStore.TakeResult(runId)!.Open.Count);
        Assert.AreEqual(1, RunStore.TakeResult(runId)!.Open.Count, "the Results grid reads it every few minutes");
        Assert.IsNull(RunStore.TakeResult(runId + 1), "another run is not held");
    }


    /// <summary>
    /// A position counts the moment it has closed and left the position list; until then (closed but
    /// still listed) the interim numbers count it on a copy, so it is never counted twice.
    /// </summary>
    [TestMethod]
    public void AClosedPositionIsCountedOnceAndTheInterimNumbersDoNotCountItTwice()
    {
        StartRun();
        CryptoPosition position = NewPosition(invested: 100m);
        PositionTools.AddPosition(position);
        position.CloseTime = Opened.AddHours(2);
        position.Profit = 3m;
        position.Status = CryptoPositionStatus.Ready;
        GlobalData.ThreadSaveObjects!.Flush();

        // Closed, still listed: not counted yet, but the interim numbers see it as closed
        RunStore.RunResult interim = RunStore.TakeResult(runId)!;
        Assert.AreEqual(0, interim.Closed.Count);
        Assert.AreEqual(1, interim.Open.Count);
        CryptoEmulatorRun run = new() { FromDate = Opened, ToDate = Opened.AddDays(2), ConfigJson = "{}" };
        CryptoScanner.Emulator.Engine.RunStatistics.Apply(run, interim.Closed, interim.Open, 0, []);
        Assert.AreEqual(0, run.PositionsOpen);
        Assert.AreEqual(1, run.PositionsWon);
        Assert.AreEqual(3m, run.Profit);
        Assert.AreEqual(0, interim.Closed.Count, "counted on a copy, the tally itself is untouched");

        // Gone from the list: counted for good, and only once
        PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, addToClosed: false);
        GlobalData.ThreadSaveObjects.Flush();
        GlobalData.ThreadSaveObjects.Flush();
        RunStore.RunResult after = RunStore.TakeResult(runId)!;
        Assert.AreEqual(1, after.Closed.Count);
        Assert.AreEqual(0, after.Open.Count);
        Assert.AreEqual(3m, after.Closed.Profit);
    }


    [TestMethod]
    public void AfterTheRunEverythingGoesToTheTablesAgain()
    {
        StartRun();
        NewPosition();
        RunStore.Close();
        GlobalData.ThreadSaveObjects!.DeferTradeWrites = false;

        CryptoPosition later = NewPosition();
        Assert.AreEqual(1, database.Connection.ExecuteScalar<int>("select count(*) from Position where Id = @id", new { id = later.Id }));
    }


    [TestMethod]
    public void TheLiveScannerStillInsertsDirectly()
    {
        GlobalData.ThreadSaveObjects = new ThreadSaveObjects();
        GlobalData.CurrentEmulatorRunId = null;
        CryptoPosition position = NewPosition();
        Assert.AreEqual(1, database.Connection.ExecuteScalar<int>("select count(*) from Position where Id = @id", new { id = position.Id }));
        Assert.AreEqual(1, database.Connection.ExecuteScalar<int>("select count(*) from PositionPart where PositionId = @id", new { id = position.Id }));
    }
}
