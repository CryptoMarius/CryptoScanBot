using System.Globalization;
using System.Reflection;
using System.Text.Json;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;
using CryptoScanner.Emulator.Engine;

using Dapper;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// Since 11-12-2026 an emulator run keeps its rows in memory (RunStore) and its totals are computed
/// by RunStatistics from RunPosition lines. Until then they were SQL queries on the tables. This test
/// builds one run twice through the trader's own write paths - once into the tables, once into
/// memory - and checks that every column of the run row comes out the same as the old queries gave.
/// The old queries are kept here as the reference (<see cref="OldQueries"/>).
/// </summary>
[TestClass]
public class RunStatisticsEquivalenceTests : TestBase
{
    private static readonly DateTime From = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(3);

    private ThreadSaveObjects? savedQueue;

    [TestInitialize]
    public void Init()
    {
        InitTestSession();
        GlobalData.Settings.Trading.TradeVia = CryptoTradeVia.PaperTrade;
        savedQueue = GlobalData.ThreadSaveObjects;
        RunStore.Clear();
    }

    [TestCleanup]
    public void Cleanup()
    {
        RunStore.Clear();
        GlobalData.ThreadSaveObjects = savedQueue;
        GlobalData.CurrentEmulatorRunId = null;
    }


    private static CryptoEmulatorRun NewRun(CryptoDatabase database)
    {
        CryptoEmulatorRun run = new() { StartedAt = From, FromDate = From, ToDate = To, ConfigJson = "{}" };
        run.Id = (int)database.Connection.Insert(run);
        return run;
    }


    /// <summary>
    /// The same run, written the way the trader writes: positions, parts and steps through TradeWrites,
    /// the signal through the save queue, the capital line and one booking. Into the tables or into
    /// memory, depending on whether RunStore is active.
    /// </summary>
    private static void WriteRun(CryptoDatabase database, CryptoSymbol symbol, int runId)
    {
        int n = 0;
        void Add(CryptoTradeSide side, CryptoPositionStatus status, decimal invested, decimal profit, int parts,
            int fillMinutes, int? closeMinutes, decimal funding = 0m)
        {
            n++;
            DateTime created = From.AddHours(n * 7);
            CryptoPosition position = PositionTools.CreatePosition(symbol, "stobb", side, "equivalence",
                symbol.Data.SymbolIntervalList[0], created);
            position.EmulatorRunId = runId;
            TradeWrites.InsertPositionRow(database, position);

            CryptoPositionPart part = PositionTools.ExtendPosition(database, position, CryptoPartPurpose.Entry,
                symbol.Data.SymbolIntervalList[0].Interval, "stobb", 10m, created);
            CryptoOrderSide entrySide = side == CryptoTradeSide.Long ? CryptoOrderSide.Buy : CryptoOrderSide.Sell;
            CryptoPositionStep Step(CryptoOrderSide orderSide, CryptoOrderStatus stepStatus, decimal quote, int minutes)
            {
                CryptoPositionStep step = PositionTools.CreatePositionStep(position, part, new TradeParams
                {
                    Purpose = CryptoPartPurpose.Entry,
                    OrderSide = orderSide,
                    OrderType = CryptoOrderType.Limit,
                    OrderId = $"eq-{runId}-{n}-{minutes}-{orderSide}",
                    Price = 10m,
                    Quantity = quote / 10m,
                    QuoteQuantity = quote,
                    CreateTime = created,
                });
                TradeWrites.InsertPositionRow(database, step);
                PositionTools.AddPositionPartStep(part, step);
                step.Status = stepStatus;
                step.CloseTime = created.AddMinutes(minutes);
                step.QuoteQuantityFilled = quote;
                TradeWrites.Update(database, step);
                return step;
            }

            if (invested > 0)
            {
                // The entry, and for a DCA position a second buy; a cancelled step that carries a fill
                // amount and the take profit on the other side do not count for the capital use
                Step(entrySide, CryptoOrderStatus.Filled, parts > 1 ? invested / 3m : invested, fillMinutes);
                if (parts > 1)
                    Step(entrySide, CryptoOrderStatus.PartiallyAndClosed, invested - invested / 3m, fillMinutes + 45);
                Step(entrySide, CryptoOrderStatus.Canceled, 12.5m, fillMinutes + 50);
                if (closeMinutes != null)
                    Step(side == CryptoTradeSide.Long ? CryptoOrderSide.Sell : CryptoOrderSide.Buy, CryptoOrderStatus.Filled,
                        invested + profit, closeMinutes.Value);
            }

            position.Status = status;
            position.Invested = invested;
            position.Returned = closeMinutes == null ? invested * 0.25m : invested + profit;
            position.Quantity = closeMinutes == null ? invested * 0.075m : 0;
            position.Commission = invested * 0.0005m;
            position.Profit = profit;
            position.PartCount = parts;
            position.Funding = funding;
            position.SlPercentage = 3.5m;
            position.SignalPrice = 10.123456789m;
            position.Rsi = 31.4159;
            position.StochOscillator = 12.3456;
            position.StochSignal = 23.4567;
            position.BollingerBandsPercentage = 1.875;
            position.MacdHistogram = 0.000123456;
            position.TrendPercentagePrimary = 12.5f;
            position.TrendPercentageSecondary = -7.25f;
            position.Barometer1h = -1.25f;
            position.Trend1h = CryptoTrendIndicator.Bullish;
            position.PriceMinPerc = -2.5f;
            position.PriceMaxPerc = 3.75f;
            position.EventText = n % 2 == 0 ? "tp" : null;
            position.CloseTime = closeMinutes == null ? null : created.AddMinutes(closeMinutes.Value);
            TradeWrites.Update(database, position);
        }

        Add(CryptoTradeSide.Long, CryptoPositionStatus.Ready, 100m, 4.25m, 1, 2, 300);
        Add(CryptoTradeSide.Long, CryptoPositionStatus.Ready, 300m, -12.5m, 3, 1, 900, funding: -0.4m);
        Add(CryptoTradeSide.Short, CryptoPositionStatus.Ready, 100m, 2.1m, 1, 5, 120);
        Add(CryptoTradeSide.Long, CryptoPositionStatus.Expired, 200m, -3.3m, 2, 1, 480);
        Add(CryptoTradeSide.Long, CryptoPositionStatus.Timeout, 0m, 0m, 0, 0, 15);
        Add(CryptoTradeSide.Short, CryptoPositionStatus.Cancelled, 0m, 0m, 0, 0, 3);
        Add(CryptoTradeSide.Short, CryptoPositionStatus.Ready, 150m, 0m, 1, 3, 60);
        Add(CryptoTradeSide.Long, CryptoPositionStatus.Trading, 150m, 0m, 2, 4, null, funding: 0.2m);
        Add(CryptoTradeSide.Short, CryptoPositionStatus.Trading, 100m, 0m, 1, 1, null);

        // Two signals through the save queue
        for (int i = 0; i < 2; i++)
        {
            GlobalData.ThreadSaveObjects!.AddToQueue(new CryptoSignal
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
                OpenDate = From,
                CloseDate = From.AddMinutes(5),
                SignalPrice = 10m,
                EmulatorRunId = runId,
            });
        }
        GlobalData.ThreadSaveObjects!.Flush();

        // The capital line: three days, the open positions valued at the price of the last one; a
        // deposit on the second day
        foreach ((DateTime day, decimal value, decimal price) in new[] { (From, 100000m, 10m), (From.AddDays(1), 99950.5m, 9.5m), (From.AddDays(2), 100110.25m, 11m) })
        {
            List<CryptoAssetSnapshot> rows =
            [
                new() { EmulatorRunId = runId, ExchangeId = symbol.ExchangeId, SnapshotDate = day, Name = "USDT", Total = value, Free = value, ReferenceCoin = "USDT", Price = 1m, Value = value },
                new() { EmulatorRunId = runId, ExchangeId = symbol.ExchangeId, SnapshotDate = day, Name = symbol.Base, Total = 0, Free = 0, ReferenceCoin = "USDT", Price = price, Value = 0 },
            ];
            if (RunStore.Active)
                RunStore.ReplaceSnapshotDay(day, rows);
            else
            {
                foreach (CryptoAssetSnapshot row in rows)
                    database.Connection.Insert(row);
            }
        }
        CryptoAssetAdjustment deposit = new()
        {
            EmulatorRunId = runId, ExchangeId = symbol.ExchangeId, EventTime = From.AddDays(1).AddHours(5), Name = "USDT",
            Reason = CryptoAssetAdjustmentReason.ManualCorrection, OldTotal = 99000m, NewTotal = 99500m, Quantity = 500m,
            ReferenceCoin = "USDT", Price = 1m, Value = 500m,
        };
        if (RunStore.Active)
            RunStore.AddAdjustment(deposit);
        else
            database.Connection.Insert(deposit);
    }


    [TestMethod]
    public void TheRunRowIsTheSameFromMemoryFromTheTablesAndFromTheOldQueries()
    {
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        DeleteAllPositionRelatedStuff(database);

        // Into the tables, as before 11-12-2026
        CryptoEmulatorRun runOld = NewRun(database);
        GlobalData.CurrentEmulatorRunId = runOld.Id;
        GlobalData.ThreadSaveObjects = new ThreadSaveObjects();
        WriteRun(database, symbol, runOld.Id);
        CryptoEmulatorRun runTable = database.Connection.Get<CryptoEmulatorRun>(runOld.Id);
        OldQueries.Compute(database, runOld);
        // The same way FinishRun gets its data (EmulatorDb.LoadRunData): no store, so the tables
        EmulatorDb.RunData tableData = EmulatorDb.LoadRunData(database, runTable.Id);
        Assert.IsTrue(tableData.FromTables);
        RunStatistics.Apply(runTable, tableData.Closed, tableData.Open, tableData.SignalCount, tableData.Days);

        // Into memory, as the emulator does now
        CryptoEmulatorRun runMemory = NewRun(database);
        GlobalData.CurrentEmulatorRunId = runMemory.Id;
        GlobalData.ThreadSaveObjects = new ThreadSaveObjects { DeferTradeWrites = true };
        Dictionary<string, int> before = CountRows(database);
        RunStore.Start(database, runMemory.Id);
        WriteRun(database, symbol, runMemory.Id);
        GlobalData.ThreadSaveObjects.Flush();
        RunStore.Close();
        Assert.AreEqual(0, CountRows(database).Count(c => c.Value != before[c.Key]),
            "nothing of the run in memory reached the tables: " + string.Join(", ", CountRows(database).Where(c => c.Value != before[c.Key]).Select(c => c.Key)));
        EmulatorDb.RunData memoryData = EmulatorDb.LoadRunData(database, runMemory.Id);
        Assert.IsFalse(memoryData.FromTables, "FinishRun takes the run from the store");
        Assert.AreEqual(2, memoryData.SignalCount);
        Assert.IsNull(RunStore.TakeResult(runMemory.Id), "handed out once");
        RunStatistics.Apply(runMemory, memoryData.Closed, memoryData.Open, memoryData.SignalCount, memoryData.Days);

        // The scenario touches what it should
        Assert.AreEqual(9, runOld.PositionCount);
        Assert.AreEqual(2, runOld.PositionsOpen);
        Assert.AreEqual(1, runOld.PositionsExpired);
        Assert.AreNotEqual(0m, runOld.UnrealizedPnlLong ?? 0m);
        Assert.AreNotEqual(0m, runOld.UnrealizedPnlShort ?? 0m);
        Assert.IsNotNull(runOld.AvgInvested);
        Assert.IsNotNull(runOld.DcaBreakdownJson);

        int compared = AssertSameRow(runOld, runTable, "tables");
        AssertSameRow(runOld, runMemory, "memory");
        Console.WriteLine($"{compared} columns compared");

        // The columns appended on 14-12-2026 are not in the old queries: the tables and the memory
        // against each other on every column, and the new ones filled
        AssertSameJson(PositionDigest.Unpack(runTable.PositionDigestJson), PositionDigest.Unpack(runMemory.PositionDigestJson), "tables against memory: digest");
        using (JsonDocument digest = JsonDocument.Parse(PositionDigest.Unpack(runMemory.PositionDigestJson)!))
        {
            List<string> columns = [.. digest.RootElement.GetProperty("cols").EnumerateArray().Select(c => c.GetString()!)];
            int exit = columns.IndexOf("exit"), fills = columns.IndexOf("fills");
            JsonElement first = digest.RootElement.GetProperty("rows")[0], second = digest.RootElement.GetProperty("rows")[1];
            Assert.AreEqual(10.0, first[exit].GetDouble(), 1e-9, "the price of the sell that closed it");
            Assert.AreEqual(1, first[fills].GetArrayLength());
            Assert.AreEqual(2, second[fills].GetArrayLength(), "the entry and the DCA");
            Assert.AreEqual(10.0, second[fills][1][1].GetDouble(), 1e-9, "the price of the DCA");
        }

        DeleteRuns(database, runOld.Id, runMemory.Id);
    }


    /// <summary>The rows these tests leave behind, and their run rows (a foreign key holds them otherwise).</summary>
    internal static void DeleteRuns(CryptoDatabase database, params int[] runIds)
    {
        DeleteAllPositionRelatedStuff(database);
        foreach (string table in new[] { "Signal", "Zone", "AssetSnapshot", "AssetAdjustment" })
            database.Connection.Execute($"delete from {table} where EmulatorRunId in @runIds", new { runIds });
        database.Connection.Execute("delete from EmulatorRun where Id in @runIds", new { runIds });
    }


    /// <summary>The tables a run fills, with their row count.</summary>
    internal static Dictionary<string, int> CountRows(CryptoDatabase database) =>
        new[] { "Position", "PositionPart", "PositionStep", "[Order]", "Trade", "Signal", "Zone", "Asset", "AssetSnapshot", "AssetAdjustment" }
            .ToDictionary(t => t, t => database.Connection.ExecuteScalar<int>($"select count(*) from {t}"));


    private static readonly string[] NotCompared = ["Id", "StartedAt"];

    internal static int AssertSameRow(CryptoEmulatorRun expected, CryptoEmulatorRun actual, string source, params string[] alsoSkipped)
    {
        int compared = 0;
        foreach (PropertyInfo property in typeof(CryptoEmulatorRun).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || NotCompared.Contains(property.Name) || property.GetIndexParameters().Length > 0
                || alsoSkipped.Contains(property.Name))
                continue;
            object? a = property.GetValue(expected), b = property.GetValue(actual);
            string what = $"{source}: {property.Name}";
            compared++;

            if (property.Name == nameof(CryptoEmulatorRun.PositionDigestJson))
                //AssertSameJson(PositionDigest.Unpack((string?)a), PositionDigest.Unpack((string?)b), what);
                AssertSameDigest(PositionDigest.Unpack((string?)a), PositionDigest.Unpack((string?)b), what);
            else if (property.Name == nameof(CryptoEmulatorRun.DcaBreakdownJson))
                AssertSameJson((string?)a, (string?)b, what);
            else if (a is decimal || b is decimal || a is double || b is double)
            {
                if (a == null || b == null)
                    Assert.AreEqual(a, b, what);
                else
                {
                    // The old queries summed doubles, and took durations from julianday: a day number
                    // of 2,46 million in a double, about 5e-5 seconds of noise
                    double x = Convert.ToDouble(a), y = Convert.ToDouble(b);
                    double delta = property.Name.EndsWith("DurationSec", StringComparison.Ordinal) ? 1e-3 : Math.Max(1e-6, Math.Abs(x) * 1e-9);
                    Assert.AreEqual(x, y, delta, what);
                }
            }
            else
                Assert.AreEqual(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture), what);
        }
        return compared;
    }


    /// <summary>
    /// Two digests the same on the columns of <paramref name="expected"/>: a digest of the old queries
    /// has no columns appended since (14-12-2026), so <paramref name="actual"/> may have more.
    /// </summary>
    private static void AssertSameDigest(string? expected, string? actual, string what)
    {
        if (expected == null || actual == null)
        {
            Assert.AreEqual(expected, actual, what);
            return;
        }
        using JsonDocument a = JsonDocument.Parse(expected), b = JsonDocument.Parse(actual);
        AssertSameElement(a.RootElement.GetProperty("v"), b.RootElement.GetProperty("v"), $"{what}.v");
        List<string?> ca = [.. a.RootElement.GetProperty("cols").EnumerateArray().Select(c => c.GetString())];
        List<string?> cb = [.. b.RootElement.GetProperty("cols").EnumerateArray().Select(c => c.GetString())];
        Assert.IsTrue(cb.Count >= ca.Count, $"{what}: fewer columns");
        CollectionAssert.AreEqual(ca, cb.Take(ca.Count).ToList(), $"{what}.cols");
        JsonElement ra = a.RootElement.GetProperty("rows"), rb = b.RootElement.GetProperty("rows");
        Assert.AreEqual(ra.GetArrayLength(), rb.GetArrayLength(), $"{what}.rows");
        // The old queries write the column names of today with the values of then: the length of
        // their rows says how many columns they have
        for (int i = 0; i < ra.GetArrayLength(); i++)
        {
            int count = ra[i].GetArrayLength();
            Assert.IsTrue(rb[i].GetArrayLength() >= count, $"{what}.rows[{i}]: fewer values");
            for (int j = 0; j < count; j++)
                AssertSameElement(ra[i][j], rb[i][j], $"{what}.rows[{i}].{(j < cb.Count ? cb[j] : j.ToString())}");
        }
    }


    /// <summary>Two JSON documents with the same shape and the same values; numbers to 1e-9.</summary>
    private static void AssertSameJson(string? expected, string? actual, string what)
    {
        if (expected == null || actual == null)
        {
            Assert.AreEqual(expected, actual, what);
            return;
        }
        using JsonDocument a = JsonDocument.Parse(expected), b = JsonDocument.Parse(actual);
        AssertSameElement(a.RootElement, b.RootElement, what);
    }

    private static void AssertSameElement(JsonElement a, JsonElement b, string what)
    {
        Assert.AreEqual(a.ValueKind, b.ValueKind, $"{what}: {a} against {b}");
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                List<JsonProperty> pa = [.. a.EnumerateObject()], pb = [.. b.EnumerateObject()];
                CollectionAssert.AreEqual(pa.Select(p => p.Name).ToList(), pb.Select(p => p.Name).ToList(), what);
                for (int i = 0; i < pa.Count; i++)
                    AssertSameElement(pa[i].Value, pb[i].Value, $"{what}.{pa[i].Name}");
                break;
            case JsonValueKind.Array:
                Assert.AreEqual(a.GetArrayLength(), b.GetArrayLength(), what);
                for (int i = 0; i < a.GetArrayLength(); i++)
                    AssertSameElement(a[i], b[i], $"{what}[{i}]");
                break;
            case JsonValueKind.Number:
                Assert.AreEqual(a.GetDouble(), b.GetDouble(), 1e-9, what);
                break;
            default:
                Assert.AreEqual(a.ToString(), b.ToString(), what);
                break;
        }
    }


    /// <summary>
    /// The totals as EmulatorDb.ComputeRunStats, ComputeRunSummary, PositionDigest.Build and
    /// RunCapitalUse.FromFills computed them in SQL until 11-12-2026, copied as they were.
    /// </summary>
    private static class OldQueries
    {
        private const string TradedPositions =
            "EmulatorRunId = @id and CloseTime is not null and CAST(Invested as REAL) > 0";

        private const string PeakExposureSql =
            "select max(Money) as Money, max(Positions) as Positions from (" +
            "  select sum(Amount) over (order by At, Amount rows between unbounded preceding and current row) as Money, " +
            "         sum(One) over (order by At, Amount rows between unbounded preceding and current row) as Positions " +
            "  from (" +
            "    select CreateTime as At, CAST(Invested as REAL) as Amount, 1 as One from position where " + TradedPositions +
            "    union all " +
            "    select CloseTime as At, -CAST(Invested as REAL) as Amount, -1 as One from position where " + TradedPositions +
            "  )" +
            ")";

        private const string OpenPositionValueSql =
            "select p.Side as Side, count(*) as Trades, sum(case when p.Side = @longSide " +
            "  then CAST(p.Returned as REAL) + CAST(p.Quantity as REAL) * CAST(a.Price as REAL) - CAST(p.Invested as REAL) - CAST(p.Commission as REAL) " +
            "  else CAST(p.Invested as REAL) - CAST(p.Returned as REAL) - CAST(p.Commission as REAL) - CAST(p.Quantity as REAL) * CAST(a.Price as REAL) " +
            "  end + coalesce(CAST(p.Funding as REAL), 0)) as Profit " +
            "from position p " +
            "join symbol s on s.Id = p.SymbolId " +
            "join AssetSnapshot a on a.EmulatorRunId = @id and a.Name = s.Base " +
            "  and a.SnapshotDate = (select max(SnapshotDate) from AssetSnapshot where EmulatorRunId = @id) " +
            "where p.EmulatorRunId = @id and p.CloseTime is null and CAST(p.Invested as REAL) > 0 " +
            "group by p.Side";

        private const string DigestSql =
            "select q.*, " +
            "       case when q.CloseTime is null and CAST(q.Invested as REAL) > 0 and q.EndPrice is not null then " +
            "         (case when q.Side = @longSide " +
            "            then CAST(q.Returned as REAL) + CAST(q.Quantity as REAL) * q.EndPrice - CAST(q.Invested as REAL) - CAST(q.Commission as REAL) " +
            "            else CAST(q.Invested as REAL) - CAST(q.Returned as REAL) - CAST(q.Commission as REAL) - CAST(q.Quantity as REAL) * q.EndPrice " +
            "          end) + coalesce(CAST(q.Funding as REAL), 0) " +
            "       end as OpenPnl " +
            "from (" +
            "  select p.Id, p.SymbolId, p.Side, p.CreateTime, p.CloseTime, p.Profit, p.Invested, p.PartCount, p.Status, " +
            "         p.Strategy, p.IntervalId, p.TrendPercentagePrimary, p.TrendPercentageSecondary, " +
            "         p.StochOscillator, p.StochSignal, p.Rsi, p.BollingerBandsPercentage, p.MacdHistogram, " +
            "         p.Barometer1h, p.Trend1h, p.EventText, p.PriceMinPerc, p.PriceMaxPerc, p.Funding, " +
            "         p.SignalPrice, p.SlPercentage, p.Returned, p.Quantity, p.Commission, a.Price as EndPrice " +
            "  from position p " +
            "  left join symbol s on s.Id = p.SymbolId " +
            "  left join (select Name, max(CAST(Price as REAL)) as Price from AssetSnapshot " +
            "             where EmulatorRunId = @id " +
            "               and SnapshotDate = (select max(SnapshotDate) from AssetSnapshot where EmulatorRunId = @id) " +
            "             group by Name) a on a.Name = s.Base " +
            "  where p.EmulatorRunId = @id" +
            ") q order by q.Id";

        private const string FilledEntriesSql =
            "select s.CloseTime as FilledAt, p.CloseTime as PositionClosedAt, CAST(s.QuoteQuantityFilled as REAL) as Quote " +
            "from PositionStep s join Position p on p.Id = s.PositionId " +
            "where p.EmulatorRunId = @id and CAST(p.Invested as REAL) > 0 " +
            "  and s.Status in (@partiallyAndClosed, @filled) and CAST(s.QuoteQuantityFilled as REAL) > 0 " +
            "  and ((p.Side = @longSide and s.Side = @buy) or (p.Side = @shortSide and s.Side = @sell))";


        public static void Compute(CryptoDatabase database, CryptoEmulatorRun run)
        {
            var c = database.Connection;
            int id = run.Id;
            int timeoutStatus = (int)CryptoPositionStatus.Timeout, cancelledStatus = (int)CryptoPositionStatus.Cancelled,
                expiredStatus = (int)CryptoPositionStatus.Expired;

            run.PositionCount = c.ExecuteScalar<int>("select count(*) from position where EmulatorRunId = @id", new { id });
            int count = c.ExecuteScalar<int>("select count(*) from signal where EmulatorRunId = @id", new { id });
            if (count > 0)
                run.SignalCount = count;
            run.PositionsOpen = c.ExecuteScalar<int>("select count(*) from position where EmulatorRunId = @id and CloseTime is null", new { id });
            run.PositionsTimeout = c.ExecuteScalar<int>("select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status = @timeoutStatus", new { id, timeoutStatus });
            run.PositionsCancelled = c.ExecuteScalar<int>("select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status = @cancelledStatus", new { id, cancelledStatus });
            run.PositionsExpired = c.ExecuteScalar<int>("select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status = @expiredStatus", new { id, expiredStatus });
            run.PositionsWon = c.ExecuteScalar<int>("select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status not in (@timeoutStatus, @cancelledStatus) and CAST(Profit as REAL) > 0", new { id, timeoutStatus, cancelledStatus });
            run.PositionsLost = c.ExecuteScalar<int>("select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status not in (@timeoutStatus, @cancelledStatus) and (Profit is null or CAST(Profit as REAL) <= 0)", new { id, timeoutStatus, cancelledStatus });
            run.Profit = (decimal)(c.ExecuteScalar<double?>("select sum(CAST(Profit as REAL)) from position where EmulatorRunId = @id and CloseTime is not null", new { id }) ?? 0.0);
            run.Invested = (decimal)(c.ExecuteScalar<double?>("select sum(CAST(Invested as REAL)) from position where EmulatorRunId = @id and CloseTime is not null", new { id }) ?? 0.0);

            var peak = c.QueryFirstOrDefault<PeakRow>(PeakExposureSql, new { id });
            run.PeakInvested = (decimal)(peak?.Money ?? 0.0);
            run.PeakPositions = (int)(peak?.Positions ?? 0.0);

            List<AssetSnapshotTools.AssetSnapshotDay> days = AssetSnapshotTools.LoadDailyTotals(id);
            run.MaxDrawdownPercentage = EmulatorDb.MaxDrawdownPercentage(days);
            if (days.Count > 0)
            {
                (decimal amount, DateTime? day) = EmulatorDb.OpenDrawdown(days);
                run.OpenDrawdown = amount;
                run.OpenDrawdownDate = day;
                run.UlcerIndex = AccountReturn.UlcerIndex(days.Select(d => d.Value).ToList());
                run.EquityCurveJson = EmulatorDb.EquityCurveJson(days);
            }

            run.PositionsLong = 0;
            run.PositionsShort = 0;
            run.ProfitLong = 0m;
            run.ProfitShort = 0m;
            foreach (var row in c.Query<SideRow>("select Side, count(*) as Trades, sum(CAST(Profit as REAL)) as Profit from position where " + TradedPositions + " group by Side", new { id }))
            {
                if (row.Side == (int)CryptoTradeSide.Long)
                {
                    run.PositionsLong = row.Trades;
                    run.ProfitLong = (decimal)row.Profit;
                }
                else
                {
                    run.PositionsShort = row.Trades;
                    run.ProfitShort = (decimal)row.Profit;
                }
            }
            if (days.Count > 0)
            {
                run.UnrealizedPnlLong = 0m;
                run.UnrealizedPnlShort = 0m;
                foreach (var row in c.Query<SideRow>(OpenPositionValueSql, new { id, longSide = (int)CryptoTradeSide.Long }))
                {
                    if (row.Side == (int)CryptoTradeSide.Long)
                        run.UnrealizedPnlLong = (decimal)row.Profit;
                    else
                        run.UnrealizedPnlShort = (decimal)row.Profit;
                }
            }
            run.AverageWin = (decimal)(c.ExecuteScalar<double?>("select avg(CAST(Profit as REAL)) from position where " + TradedPositions + " and CAST(Profit as REAL) > 0", new { id }) ?? 0.0);
            run.AverageLoss = (decimal)(c.ExecuteScalar<double?>("select avg(CAST(Profit as REAL)) from position where " + TradedPositions + " and (Profit is null or CAST(Profit as REAL) <= 0)", new { id }) ?? 0.0);
            var duration = c.QueryFirstOrDefault<DurationRow>(
                "select avg((julianday(CloseTime) - julianday(CreateTime)) * 86400) as AvgDurationSec, " +
                "       min((julianday(CloseTime) - julianday(CreateTime)) * 86400) as MinDurationSec, " +
                "       max((julianday(CloseTime) - julianday(CreateTime)) * 86400) as MaxDurationSec " +
                "from position where " + TradedPositions, new { id });
            run.AvgDurationSec = duration?.AvgDurationSec;
            run.MinDurationSec = duration?.MinDurationSec;
            run.MaxDurationSec = duration?.MaxDurationSec;
            var breakdown = c.Query<CryptoDcaBucket>(
                "select PartCount as Parts, count(*) as Count, " +
                "       sum(case when CAST(Profit as REAL) > 0 then 1 else 0 end) as Won, " +
                "       sum(CAST(Profit as REAL)) as Profit, sum(CAST(Invested as REAL)) as Invested " +
                "from position where " + TradedPositions + " group by PartCount order by PartCount", new { id }).AsList();
            run.DcaBreakdownJson = breakdown.Count > 0 ? JsonSerializer.Serialize(breakdown) : null;

            string? digest = Digest(database, id);
            EmulatorDb.ApplyRiskMetrics(run, RunRiskMetrics.FromDigest(digest, run.FromDate, run.ToDate));
            run.PositionDigestJson = PositionDigest.Pack(digest);

            decimal? accountValue = days.Count > 0 ? days.Average(d => d.Value) : RunCapitalUse.AverageAccountValue(run.EquityCurveJson);
            List<RunCapitalUse.Piece> pieces = [];
            foreach (FillRow row in c.Query<FillRow>(FilledEntriesSql, new
            {
                id,
                partiallyAndClosed = (int)CryptoOrderStatus.PartiallyAndClosed,
                filled = (int)CryptoOrderStatus.Filled,
                longSide = (int)CryptoTradeSide.Long,
                shortSide = (int)CryptoTradeSide.Short,
                buy = (int)CryptoOrderSide.Buy,
                sell = (int)CryptoOrderSide.Sell,
            }))
            {
                if (row.FilledAt == null || row.Quote == null)
                    continue;
                pieces.Add(new RunCapitalUse.Piece(row.FilledAt.Value, row.PositionClosedAt ?? run.ToDate, row.Quote.Value));
            }
            EmulatorDb.ApplyCapitalUse(run, RunCapitalUse.Compute(pieces, run.FromDate, run.ToDate, accountValue, estimated: false));
        }


        private static string? Digest(CryptoDatabase database, int runId)
        {
            var rows = database.Connection.Query<DigestRow>(DigestSql, new { id = runId, longSide = (int)CryptoTradeSide.Long }).AsList();
            if (rows.Count == 0)
                return null;

            List<object?[]> values = new(rows.Count);
            foreach (DigestRow r in rows)
            {
                double? perc = Number(r.Side == (int)CryptoTradeSide.Long ? r.PriceMinPerc : r.PriceMaxPerc, 2);
                double? adverse = perc == null ? null : r.Side == (int)CryptoTradeSide.Long ? perc : -perc;
                values.Add(
                [
                    r.SymbolId, r.Side, Minutes(r.CreateTime), Minutes(r.CloseTime),
                    r.CloseTime == null ? null : Number(r.Profit, 4), Number(r.Invested, 2), r.PartCount, r.Status,
                    r.Strategy, r.IntervalId,
                    Number(r.TrendPercentagePrimary, 3), Number(r.TrendPercentageSecondary, 3),
                    Number(r.StochOscillator, 3), Number(r.StochSignal, 3), Number(r.Rsi, 3),
                    Number(r.BollingerBandsPercentage, 3), Number(r.MacdHistogram, 6),
                    Number(r.Barometer1h, 3), Number(r.Trend1h, 3),
                    string.IsNullOrEmpty(r.EventText) ? null : r.EventText,
                    adverse,
                    Number(r.Funding, 4) is double funding && funding != 0 ? funding : null,
                    Number(r.SignalPrice, 12),
                    Number(r.SlPercentage, 2),
                    r.OpenPnl is double openPnl ? Math.Round(openPnl, 4) : null,
                ]);
            }
            return JsonSerializer.Serialize(new { v = CryptoPositionDigest.CurrentVersion, cols = CryptoPositionDigest.Columns, rows = values });
        }

        private static long? Minutes(DateTime? moment) =>
            moment == null ? null : (long)(moment.Value - CandleTime.Epoch).TotalMinutes;

        private static double? Number(string? value, int decimals)
        {
            if (string.IsNullOrEmpty(value))
                return null;
            return double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out double parsed) ? Math.Round(parsed, decimals) : null;
        }

        private sealed class PeakRow
        {
            public double? Money { get; set; }
            public double? Positions { get; set; }
        }

        private sealed class SideRow
        {
            public int Side { get; set; }
            public int Trades { get; set; }
            public double Profit { get; set; }
        }

        private sealed class DurationRow
        {
            public double? AvgDurationSec { get; set; }
            public double? MinDurationSec { get; set; }
            public double? MaxDurationSec { get; set; }
        }

        private sealed class FillRow
        {
            public DateTime? FilledAt { get; set; }
            public DateTime? PositionClosedAt { get; set; }
            public double? Quote { get; set; }
        }

        private sealed class DigestRow
        {
            public int Id { get; set; }
            public int SymbolId { get; set; }
            public int Side { get; set; }
            public DateTime? CreateTime { get; set; }
            public DateTime? CloseTime { get; set; }
            public string? Profit { get; set; }
            public string? Invested { get; set; }
            public int PartCount { get; set; }
            public int Status { get; set; }
            public string? Strategy { get; set; }
            public int IntervalId { get; set; }
            public string? TrendPercentagePrimary { get; set; }
            public string? TrendPercentageSecondary { get; set; }
            public string? StochOscillator { get; set; }
            public string? StochSignal { get; set; }
            public string? Rsi { get; set; }
            public string? BollingerBandsPercentage { get; set; }
            public string? MacdHistogram { get; set; }
            public string? Barometer1h { get; set; }
            public string? Trend1h { get; set; }
            public string? EventText { get; set; }
            public string? PriceMinPerc { get; set; }
            public string? PriceMaxPerc { get; set; }
            public string? Funding { get; set; }
            public string? SignalPrice { get; set; }
            public string? SlPercentage { get; set; }
            public double? OpenPnl { get; set; }
        }
    }
}
