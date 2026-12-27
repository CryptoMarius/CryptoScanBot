using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;
using CryptoScanner.Emulator.Engine;
using CryptoScanner.Emulator.ViewModels;

using System.Text.Json;

using Dapper;
using Dapper.Contrib.Extensions;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// A run that goes on from its stored state (12-12-2026): an extension to a later end date, or a resume
/// after a crash past an interim state. What is pinned down here:
/// <list type="bullet">
/// <item>the totals of a run counted in two parts (the tally of the first part through its stored state,
/// then the second part on top) are those of the run counted in one go;</item>
/// <item>the digest rows of the closed positions come back from the digest on the run row, without the
/// rows of the positions that come back from the state;</item>
/// <item>the stored state puts the positions with their parts, steps, orders and trades, the balances,
/// pauses, cooldowns and signals back as they were, and the Ids go on above the stored ones.</item>
/// </list>
/// Whether a replay in two parts trades the same as one in one go is the test after a build (F2 on the
/// checklist): the indicators start from a warmup there.
/// </summary>
[TestClass]
public class RunContinuationTests : TestBase
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Boundary = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);


    /// <summary>
    /// Positions over four months: some closed before the boundary, some across it, some after it, and a
    /// few still open at the end. Timeouts and cancels among them, both sides, DCA's.
    /// </summary>
    private static List<RunPosition> Positions()
    {
        Random random = new(12);
        List<RunPosition> list = [];
        for (int id = 1; id <= 60; id++)
        {
            DateTime open = Start.AddMinutes(random.Next(0, (int)(End - Start).TotalMinutes - 60 * 24));
            int status = id % 13 == 0 ? (int)CryptoPositionStatus.Timeout : id % 17 == 0 ? (int)CryptoPositionStatus.Cancelled
                : id % 11 == 0 ? (int)CryptoPositionStatus.Expired : (int)CryptoPositionStatus.Ready;
            bool stillOpen = id % 19 == 0;
            DateTime? close = stillOpen ? null : open.AddMinutes(random.Next(5, 60 * 24 * 20));
            if (close > End)
                close = End.AddMinutes(-1);
            bool traded = status != (int)CryptoPositionStatus.Timeout && status != (int)CryptoPositionStatus.Cancelled;
            int parts = traded ? random.Next(1, 4) : 0;
            decimal invested = traded ? 100m * parts : 0m;
            List<RunPosition.RunFill> fills = [];
            for (int part = 0; part < parts; part++)
                fills.Add(new RunPosition.RunFill(open.AddMinutes(part * 37), 100m));
            list.Add(new RunPosition
            {
                Id = id,
                SymbolId = 1 + id % 7,
                Quote = "USDT",
                Base = "C" + (id % 7),
                Side = id % 3 == 0 ? (int)CryptoTradeSide.Short : (int)CryptoTradeSide.Long,
                Status = stillOpen ? (int)CryptoPositionStatus.Trading : status,
                Strategy = "stobb",
                IntervalId = 3,
                CreateTime = open,
                CloseTime = close,
                PartCount = parts,
                Invested = invested,
                Profit = traded ? Math.Round((decimal)(random.NextDouble() * 12 - 5), 6) : 0m,
                Returned = invested,
                Rsi = random.NextDouble() * 100,
                SignalPrice = 1.2345m,
                OpenPnl = stillOpen ? -3.25m : null,
                Fills = fills,
            });
        }
        return list;
    }


    private static CryptoEmulatorRun NewRow() => new() { FromDate = Start, ToDate = End, ConfigJson = "{}" };


    private static List<string> SortedRows(string? packedDigest)
    {
        using JsonDocument digest = JsonDocument.Parse(PositionDigest.Unpack(packedDigest)!);
        return digest.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetRawText()).Order(StringComparer.Ordinal).ToList();
    }


    [TestMethod]
    public void ATallyCountedInTwoPartsGivesTheTotalsOfOneGo()
    {
        List<RunPosition> positions = Positions();
        List<RunPosition> open = positions.Where(p => p.CloseTime == null).ToList();
        Assert.IsTrue(open.Count > 0);

        // In one go
        (RunTally whole, List<RunPosition> wholeOpen) = RunTally.Of(positions);
        CryptoEmulatorRun oneGo = NewRow();
        RunStatistics.Apply(oneGo, whole, wholeOpen, 5, []);

        // The first part closed before the boundary, through its stored state and the digest rows
        RunTally first = new();
        foreach (RunPosition position in positions.Where(p => p.CloseTime < Boundary))
            first.Add(position);
        string json = JsonSerializer.Serialize(first.ToState());
        List<string> rows = SortedRows(PositionDigest.Pack(first.Digest([])));
        RunTally resumed = RunTally.FromState(JsonSerializer.Deserialize<RunTally.State>(json)!, rows);
        foreach (RunPosition position in positions.Where(p => p.CloseTime >= Boundary))
            resumed.Add(position);
        CryptoEmulatorRun twoParts = NewRow();
        RunStatistics.Apply(twoParts, resumed, open, 5, []);

        RunStatisticsEquivalenceTests.AssertSameRow(oneGo, twoParts, "two parts", nameof(CryptoEmulatorRun.PositionDigestJson));
        // The rows of the digest are the same; the order differs (the period before goes first)
        CollectionAssert.AreEqual(SortedRows(oneGo.PositionDigestJson), SortedRows(twoParts.PositionDigestJson));
    }


    [TestMethod]
    public void TheRowsCountedAreCheckedAgainstTheState()
    {
        RunTally tally = new();
        foreach (RunPosition position in Positions().Where(p => p.CloseTime < Boundary))
            tally.Add(position);
        RunTally.State state = tally.ToState();
        Assert.ThrowsExactly<InvalidOperationException>(() => RunTally.FromState(state, ["[1]"]));
    }


    private CryptoPosition PositionOf(CryptoSymbol symbol, int id, DateTime created) => new()
    {
        Id = id,
        Exchange = symbol.Exchange,
        Symbol = symbol,
        SymbolId = symbol.Id,
        Interval = symbol.Data.SymbolIntervalList[0].Interval,
        Side = CryptoTradeSide.Long,
        CreateTime = created,
    };


    [TestMethod]
    public void TheDigestRowsOfThePositionsThatComeBackAreLeftOut()
    {
        InitTestSession();
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);

        DateTime openedA = Start.AddDays(3), openedB = Start.AddDays(9);
        List<RunPosition> lines =
        [
            new() { Id = 1, SymbolId = symbol.Id, Side = (int)CryptoTradeSide.Long, CreateTime = Start.AddDays(1), CloseTime = Start.AddDays(2), Invested = 10m, Profit = 1m },
            new() { Id = 2, SymbolId = symbol.Id, Side = (int)CryptoTradeSide.Long, CreateTime = openedA, CloseTime = Start.AddDays(4), Invested = 10m, Profit = 2m },
            new() { Id = 3, SymbolId = symbol.Id, Side = (int)CryptoTradeSide.Long, CreateTime = openedB, Invested = 10m },
        ];
        (RunTally closed, List<RunPosition> open) = RunTally.Of(lines.Take(1));
        // Position 2 closed in the last minute and is still listed, 3 is open: both come back
        RunTally withListed = closed;
        (withListed, _) = closed.With([lines[1]]);
        string? digest = PositionDigest.Pack(withListed.Digest([lines[2]]));

        List<string> rows = RunStateRestore.DigestRowsOfClosedPositions(digest,
            [PositionOf(symbol, 2, openedA), PositionOf(symbol, 3, openedB)]);
        Assert.AreEqual(1, rows.Count);
        CollectionAssert.AreEqual(SortedRows(PositionDigest.Pack(closed.Digest([]))), rows);

        // A position of the state without a row is an error, not a silent count
        Assert.ThrowsExactly<InvalidOperationException>(() => RunStateRestore.DigestRowsOfClosedPositions(digest,
            [PositionOf(symbol, 4, Start.AddDays(30))]));
    }


    [TestMethod]
    public void TheStoredStateComesBackAsItWas()
    {
        InitTestSession();
        GlobalData.Settings.Trading.TradeVia = CryptoTradeVia.PaperTrade;
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoScanner.Core.Model.CryptoExchange exchange = GlobalData.ActiveExchange!;
        RunStore.Clear();
        foreach (CryptoPosition old in exchange.Data.PositionList.Values.ToList())
            PositionTools.RemovePosition(exchange, old, addToClosed: false);
        exchange.Data.AssetList.Clear();

        // A position with a part, a step, an order and a trade, a balance, a pause, a cooldown, a signal
        CryptoInterval interval = symbol.Data.SymbolIntervalList[0].Interval;
        CryptoPosition position = new()
        {
            Id = 7001,
            Exchange = exchange,
            ExchangeId = exchange.Id,
            Symbol = symbol,
            SymbolId = symbol.Id,
            Interval = interval,
            IntervalId = interval.Id,
            Side = CryptoTradeSide.Long,
            Status = CryptoPositionStatus.Trading,
            CreateTime = Boundary.AddHours(-3),
            Invested = 100m,
            Quantity = 9.5m,
            TakeProfitMoves = true,
        };
        Assert.AreSame(position, PositionTools.AddPosition(position));
        CryptoPositionPart part = new() { Id = 8001, PositionId = position.Id, Position = position, Exchange = exchange, Symbol = symbol, Purpose = CryptoPartPurpose.Entry, IntervalId = interval.Id };
        PositionTools.AddPositionPart(position, part);
        CryptoPositionStep step = new()
        {
            Id = 9001, PositionId = position.Id, PositionPartId = part.Id, Side = CryptoOrderSide.Sell, OrderType = CryptoOrderType.Limit,
            Status = CryptoOrderStatus.New, Price = 10.5m, Quantity = 9.5m, CreateTime = position.CreateTime, OrderId = "555",
        };
        PositionTools.AddPositionPartStep(part, step);
        position.OrderList.AddOrder(new CryptoOrder
        {
            Id = 3001, Exchange = exchange, ExchangeId = exchange.Id, Symbol = symbol, SymbolId = symbol.Id, OrderId = "554",
            Price = 10m, Quantity = 9.5m, CreateTime = position.CreateTime, Status = CryptoOrderStatus.Filled,
        }, false);
        position.TradeList.AddTrade(new CryptoTrade
        {
            Id = 4001, Exchange = exchange, ExchangeId = exchange.Id, Symbol = symbol, SymbolId = symbol.Id, TradeId = "77", OrderId = "554",
            Price = 10m, Quantity = 9.5m, TradeTime = position.CreateTime, Commission = 0.05m,
        }, false);
        exchange.Data.AssetList.TryAdd("USDT", new CryptoAsset { Id = 5001, Name = "USDT", Total = 99_900m, Free = 99_900m });
        exchange.Data.PauseTradingLong.Until = Boundary.AddHours(1);
        exchange.Data.PauseTradingLong.Text = "BTC dropped";
        symbol.LastLossDate = Boundary.AddHours(-1);
        symbol.Data.SymbolIntervalList[0].SignalList.Clear();
        symbol.Data.SymbolIntervalList[0].SignalList.Add(new CryptoSignal
        {
            Id = 6001, Exchange = exchange, ExchangeId = exchange.Id, Symbol = symbol, SymbolId = symbol.Id, Interval = interval,
            IntervalId = interval.Id, Candle = null, Side = CryptoTradeSide.Long, Strategy = "stobb", OpenDate = Boundary.AddMinutes(-5),
            CloseDate = Boundary, SignalPrice = 10m,
        });

        RunStore.State store = new() { SignalCount = 12, LastIds = new() { ["CryptoPosition"] = 7500 } };
        string first = RunStateSnapshot.Build(exchange, [symbol], Boundary, stopped: false, store, target: End)!;

        // Everything away, the way ResetRunState leaves it
        foreach (CryptoPosition old in exchange.Data.PositionList.Values.ToList())
            PositionTools.RemovePosition(exchange, old, addToClosed: false);
        exchange.Data.AssetList.Clear();
        exchange.Data.PauseTradingLong.Clear();
        symbol.LastLossDate = null;
        symbol.Data.SymbolIntervalList[0].SignalList.Clear();

        using RunStateRestore restore = RunStateRestore.Parse(first);
        Assert.AreEqual(Boundary, restore.Time);
        Assert.AreEqual(End, restore.Target);
        Assert.AreEqual(12, restore.Store.SignalCount);
        restore.RestoreAssets(exchange);
        List<CryptoPosition> back = restore.RestoreTrading(exchange, [symbol]);

        Assert.AreEqual(1, back.Count);
        Assert.AreEqual(7001, restore.HighestIds[typeof(CryptoPosition)]);
        Assert.AreEqual(6001, restore.HighestIds[typeof(CryptoSignal)]);
        CryptoPosition again = back[0];
        Assert.AreSame(again, exchange.Data.PositionList.Values.Single());
        Assert.AreSame(again, again.PartList.Values.Single().Position);
        Assert.AreSame(again.PartList.Values.Single().StepList.Values.Single(), again.StepOrderList["555"]);
        Assert.IsTrue(again.TakeProfitMoves);

        // Taken again, the state is the same text
        string second = RunStateSnapshot.Build(exchange, [symbol], Boundary, stopped: false, restore.Store, target: End)!;
        Assert.AreEqual(PositionDigest.Unpack(first), PositionDigest.Unpack(second));

        foreach (CryptoPosition old in exchange.Data.PositionList.Values.ToList())
            PositionTools.RemovePosition(exchange, old, addToClosed: false);
        exchange.Data.AssetList.Clear();
        exchange.Data.PauseTradingLong.Clear();
        symbol.Data.SymbolIntervalList[0].SignalList.Clear();
        symbol.LastLossDate = null;
    }


    /// <summary>
    /// What runs over a longer period than a warmup reaches (format 3, 12-12-2026): the zones of all three
    /// kinds with the state of their calculation, the CHoCH event a choch strategy fired on, the entry
    /// hours the market exit remembers and the entries of the last hour. Wiped the way ResetRunState
    /// wipes them and put back, the state taken again is the same text, and the zones are marked as
    /// loaded for the run so the first zone calculation does not throw them away again.
    /// </summary>
    [TestMethod]
    public void TheZonesAndWhatRunsLongerComeBackAsTheyWere()
    {
        InitTestSession();
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoScanner.Core.Model.CryptoExchange exchange = GlobalData.ActiveExchange!;
        foreach (CryptoPosition old in exchange.Data.PositionList.Values.ToList())
            PositionTools.RemovePosition(exchange, old, addToClosed: false);
        exchange.Data.AssetList.Clear();
        CryptoScanner.Core.Barometer.MarketMove.Reset();
        CryptoScanner.Core.Signal.EntryFilters.Reset();
        symbol.Data.ResetDlzData();
        symbol.Data.ResetFvgData();
        symbol.Data.ResetSmcData();
        symbol.Data.ResetZoneCalculationCursors();
        symbol.Data.ResetTrendDataAndCaches();

        CryptoInterval interval = GlobalData.IntervalListPeriodName["1h"];
        CryptoSymbolInterval symbolInterval = symbol.Data.Get(interval.IntervalPeriod);
        CandleTime boundary = CandleTime.FromDateTime(Boundary);
        CryptoZone Zone(int id, CryptoZoneKind kind, CryptoTradeSide side, uint hoursBack, decimal bottom, decimal top) => new()
        {
            Id = id, ExchangeId = exchange.Id, Exchange = exchange, SymbolId = symbol.Id, Symbol = symbol,
            IntervalId = interval.Id, Interval = interval, Kind = kind, Side = side, Strength = CryptoZoneStrength.Strong,
            EmulatorRunId = 42, OpenTime = boundary - hoursBack * 60, Top = top, Bottom = bottom, Description = $"zone {id}",
        };
        // A DLZ zone of four months ago that is still open: far older than any warmup reaches
        CryptoZone oldDlz = Zone(11, CryptoZoneKind.DominantLevel, CryptoTradeSide.Long, 2900, 8m, 8.5m);
        oldDlz.TouchCount = 2;
        symbolInterval.Dlz.Zones.Add(oldDlz);
        CryptoZone closedFvg = Zone(12, CryptoZoneKind.FairValueGap, CryptoTradeSide.Short, 40, 11m, 11.2m);
        closedFvg.CloseTime = boundary - 600;
        symbolInterval.Fvg.Zones.Add(closedFvg);
        CryptoZone smc = Zone(13, CryptoZoneKind.OrderBlock, CryptoTradeSide.Long, 20, 9.5m, 9.7m);
        smc.LastInsideCandle = boundary - 120;
        smc.TouchCountingFrom = boundary - 180;
        smc.VisitCounted = true;
        symbolInterval.Smc.Zones.Add(smc);
        symbolInterval.Dlz.CommittedPivotMarker = boundary - 2000 * 60;
        symbolInterval.Dlz.ApplySwingRange(9m, 10.5m);
        symbolInterval.Dlz.TimeLastSwingPoint = boundary - 300;
        symbolInterval.Fvg.ProcessedCandleMarker = boundary - 60;
        symbolInterval.Smc.ProcessedCandleMarker = boundary - 60;
        symbolInterval.Smc.CachedAverageWindow = 20;
        symbolInterval.Smc.CachedBaseMaxCandles = 5;
        symbolInterval.TrendBosPrimary.LastFiredStructureEventTimes["choch.primary"] = boundary - 240;

        CryptoScanner.Core.Barometer.MarketMove.RestoreState([new CryptoScanner.Core.Barometer.MarketMove.QuoteState
        {
            Quote = "USDT",
            EntryHours = [new() { Hour = (boundary - 300 * 60).Minutes, LastUsed = (boundary - 60).Minutes, Closes = new() { ["ABCUSDT"] = 10.25, ["XYZUSDT"] = 0.1 } }],
        }]);
        CryptoScanner.Core.Signal.EntryFilters.RecordEntry(CryptoTradeSide.Long, Boundary.AddMinutes(-20));

        RunStore.State store = new() { SignalCount = 0, LastIds = [] };
        string first = RunStateSnapshot.Build(exchange, [symbol], Boundary, stopped: false, store, target: End)!;

        // Everything away, the way ResetRunState leaves it
        symbol.Data.ResetDlzData();
        symbol.Data.ResetFvgData();
        symbol.Data.ResetSmcData();
        symbol.Data.ResetZoneCalculationCursors();
        symbol.Data.ResetTrendDataAndCaches();
        symbol.Data.ZonesLoaded = false;
        symbolInterval.Smc.ResetParameterCache();
        CryptoScanner.Core.Barometer.MarketMove.Reset();
        CryptoScanner.Core.Signal.EntryFilters.Reset();
        Assert.AreEqual(0, CryptoScanner.Core.Signal.EntryFilters.EntriesInLastHour(CryptoTradeSide.Long, Boundary));

        using RunStateRestore restore = RunStateRestore.Parse(first);
        string text = restore.RestoreMemory([symbol], 42);
        StringAssert.Contains(text, "3 zone(s) of 1 symbol(s)");

        Assert.AreEqual(13, restore.HighestIds[typeof(CryptoZone)]);
        Assert.IsTrue(symbol.Data.ZonesLoaded);
        Assert.AreEqual(42, symbol.Data.ZonesLoadedRunId);
        CryptoZone dlzBack = symbolInterval.Dlz.Zones.LongOpen.Single();
        Assert.AreEqual(oldDlz.OpenTime, dlzBack.OpenTime);
        Assert.AreEqual(2, dlzBack.TouchCount);
        Assert.AreSame(symbol, dlzBack.Symbol);
        Assert.AreEqual(closedFvg.CloseTime, symbolInterval.Fvg.Zones.ShortClosed.Single().CloseTime);
        Assert.AreEqual(smc.LastInsideCandle, symbolInterval.Smc.Zones.Single().LastInsideCandle);
        // The DLZ calculation starts with a full pass over its window, the way a restart does; the
        // committed store holds what lies up to its marker
        Assert.IsNull(symbolInterval.Dlz.ProcessedCandleMarker);
        Assert.AreEqual(symbolInterval.Fvg.ProcessedCandleMarker, boundary - 60);
        Assert.AreEqual(boundary - 240, symbolInterval.TrendBosPrimary.LastFiredStructureEventTimes["choch.primary"]);
        Assert.AreEqual(1, CryptoScanner.Core.Signal.EntryFilters.EntriesInLastHour(CryptoTradeSide.Long, Boundary));

        // Taken again, the state is the same text
        string second = RunStateSnapshot.Build(exchange, [symbol], Boundary, stopped: false, restore.Store, target: End)!;
        Assert.AreEqual(PositionDigest.Unpack(first), PositionDigest.Unpack(second));

        symbol.Data.ResetDlzData();
        symbol.Data.ResetFvgData();
        symbol.Data.ResetSmcData();
        symbol.Data.ResetZoneCalculationCursors();
        symbol.Data.ResetTrendDataAndCaches();
        symbol.Data.ZonesLoaded = false;
        symbol.Data.ZonesLoadedRunId = null;
        CryptoScanner.Core.Barometer.MarketMove.Reset();
        CryptoScanner.Core.Signal.EntryFilters.Reset();
    }


    [TestMethod]
    public void TheIdsGoOnAboveTheStoredOnes()
    {
        InitTestSession();
        using CryptoDatabase database = new();
        database.Open();
        int runId = (int)database.Connection.Insert(new CryptoEmulatorRun { StartedAt = Start, FromDate = Start, ToDate = End, ConfigJson = "{}" });
        try
        {
            RunStore.Start(database, runId);
            RunStore.Resume(new RunStore.State { LastIds = new() { [nameof(CryptoPosition)] = 900_000 } }, [], [],
                new Dictionary<Type, long> { [typeof(CryptoOrder)] = 800_000 });
            CryptoPosition position = new() { Exchange = null!, Symbol = null!, Interval = null! };
            RunStore.Insert(position);
            Assert.AreEqual(900_001, position.Id);
            CryptoOrder order = new() { Exchange = null!, Symbol = null! };
            RunStore.Save(order);
            Assert.AreEqual(800_001, order.Id);
        }
        finally
        {
            RunStore.Clear();
            RunStatisticsEquivalenceTests.DeleteRuns(database, runId);
        }
    }


    [TestMethod]
    public void InterimStatesFallOnFixedMonths()
    {
        Assert.AreEqual(new DateTime(2026, 3, 1), ReplayRunner.NextCheckpoint(new DateTime(2026, 1, 1), 2));
        Assert.AreEqual(new DateTime(2026, 3, 1), ReplayRunner.NextCheckpoint(new DateTime(2026, 2, 14, 10, 0, 0), 2));
        Assert.AreEqual(new DateTime(2026, 5, 1), ReplayRunner.NextCheckpoint(new DateTime(2026, 3, 1), 2));
        Assert.AreEqual(new DateTime(2027, 1, 1), ReplayRunner.NextCheckpoint(new DateTime(2026, 11, 1), 2));
        Assert.AreEqual(new DateTime(2026, 4, 1), ReplayRunner.NextCheckpoint(new DateTime(2026, 1, 9), 3));
        Assert.IsNull(ReplayRunner.NextCheckpoint(new DateTime(2026, 1, 9), 0));
    }


    [TestMethod]
    public void ADifferentSettingIsOnlyReported()
    {
        string stored = """{"Trading":{"DcaList":[1,2],"Gone":true},"Signal":{"Rsi":30}}""";
        string now = """{"Trading":{"DcaList":[1,3],"New":5},"Signal":{"Rsi":30}}""";
        List<string> lines = MainWindowViewModel.SettingsDifferences(stored, now);
        CollectionAssert.AreEqual(new[]
        {
            "Trading.DcaList: [1,2] → [1,3]",
            "Trading.Gone: gone (was true)",
            "Trading.New: new (5)",
        }, lines);
    }


}
