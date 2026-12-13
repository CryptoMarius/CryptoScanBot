using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using System.Text.Json;

using Exchange = CryptoScanner.Core.Model.CryptoExchange;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The state an emulator run ends with (RunStateSnapshot, column EmulatorRun.RunStateJson), the starting
/// point for extending a run with a new period later. Write-only for now; these tests pin down what is
/// in it, so a later reader can rely on it, and that building it leaves the objects as they were.
/// </summary>
[TestClass]
public class RunStateSnapshotTests
{
    private static readonly DateTime Placed = new(2026, 9, 30, 22, 0, 0, DateTimeKind.Utc);

    private static (Exchange exchange, CryptoSymbol symbol, CryptoPosition position) Make()
    {
        var exchange = new Exchange { Id = 1, Name = "Binance Perpetual", TakerFeeRate = 0.05m, MakerFeeRate = 0.02m };
        var symbol = new CryptoSymbol
        {
            Id = 1,
            Name = "ABCUSDT.PERP",
            Base = "ABC",
            Quote = "USDT",
            Exchange = exchange,
            ExchangeId = exchange.Id,
            ExchangeName = exchange.Name,
            QuoteData = GlobalData.AddQuoteData("USDT"),
            PriceTickSize = 0.001m,
            LastTradeDate = Placed,
            LastLossDate = Placed.AddHours(-5),
        };
        var position = new CryptoPosition
        {
            Id = 7,
            CreateTime = Placed,
            Exchange = exchange,
            ExchangeId = exchange.Id,
            Symbol = symbol,
            SymbolId = 1,
            Interval = new CryptoInterval { Id = 1, Name = "5m", IntervalPeriod = CryptoIntervalPeriod.interval5m, Duration = 300 },
            Side = CryptoTradeSide.Long,
            Status = CryptoPositionStatus.Trading,
            Invested = 100m,
            TakeProfitMoves = true,
        };
        var part = new CryptoPositionPart { Id = 10, PositionId = 7, Position = position, Exchange = exchange, Symbol = symbol, Purpose = CryptoPartPurpose.TakeProfit };
        var step = new CryptoPositionStep
        {
            Id = 100,
            PositionId = 7,
            PositionPartId = 10,
            Side = CryptoOrderSide.Sell,
            OrderType = CryptoOrderType.Limit,
            Status = CryptoOrderStatus.New,
            Price = 10.5m,
            Quantity = 9.5m,
            CreateTime = Placed,
        };
        part.StepList.Add(step.Id, step);
        position.PartList.Add(part.Id, part);
        exchange.Data.PositionList.TryAdd(symbol.Name, position);
        exchange.Data.PauseTradingLong.Calculated = Placed;
        exchange.Data.PauseTradingLong.Until = Placed.AddHours(2);
        exchange.Data.PauseTradingLong.Text = "BTC dropped";
        return (exchange, symbol, position);
    }


    private static JsonElement BuildAndRead(Exchange exchange, CryptoSymbol symbol, bool stopped = false)
    {
        string? packed = RunStateSnapshot.Build(exchange, [symbol], Placed.AddHours(2), stopped);
        Assert.IsNotNull(packed);
        StringAssert.StartsWith(packed, "gz1:", "stored compressed, like the position digest");
        return JsonDocument.Parse(PositionDigest.Unpack(packed)!).RootElement;
    }


    [TestMethod]
    public void OpenPositionIsStoredWithItsPartsAndSteps()
    {
        var (exchange, symbol, _) = Make();
        JsonElement state = BuildAndRead(exchange, symbol);

        Assert.AreEqual(RunStateSnapshot.FormatVersion, state.GetProperty("v").GetInt32());
        JsonElement positions = state.GetProperty("positions");
        Assert.AreEqual(1, positions.GetArrayLength());
        JsonElement position = positions[0];
        Assert.AreEqual("ABCUSDT.PERP", position.GetProperty("symbol").GetString());
        Assert.AreEqual("5m", position.GetProperty("interval").GetString());

        JsonElement row = position.GetProperty("row");
        Assert.AreEqual(7, row.GetProperty("Id").GetInt32());
        Assert.AreEqual((int)CryptoTradeSide.Long, row.GetProperty("Side").GetInt32());
        Assert.AreEqual((int)CryptoPositionStatus.Trading, row.GetProperty("Status").GetInt32());
        Assert.AreEqual(100m, row.GetProperty("Invested").GetDecimal());

        JsonElement step = position.GetProperty("parts")[0].GetProperty("steps")[0].GetProperty("row");
        Assert.AreEqual(10.5m, step.GetProperty("Price").GetDecimal());
        Assert.AreEqual(9.5m, step.GetProperty("Quantity").GetDecimal());
    }


    [TestMethod]
    public void RowHoldsTheColumnsAndMemoryTheInMemoryState()
    {
        var (exchange, symbol, _) = Make();
        JsonElement position = BuildAndRead(exchange, symbol).GetProperty("positions")[0];

        JsonElement row = position.GetProperty("row");
        // Navigation properties and in-memory state are not database columns
        Assert.IsFalse(row.TryGetProperty("Exchange", out _));
        Assert.IsFalse(row.TryGetProperty("Symbol", out _));
        Assert.IsFalse(row.TryGetProperty("TakeProfitMoves", out _));

        // The in-memory state that changes how the position is handled after the boundary
        Assert.IsTrue(position.GetProperty("mem").GetProperty("TakeProfitMoves").GetBoolean());
        Assert.IsFalse(position.GetProperty("mem").TryGetProperty("ProcessPositionSemaphore", out _));
    }


    [TestMethod]
    public void PauseRuleAndCooldownsAreStored()
    {
        var (exchange, symbol, _) = Make();
        JsonElement state = BuildAndRead(exchange, symbol);

        JsonElement pause = state.GetProperty("pauseLong");
        Assert.AreEqual("BTC dropped", pause.GetProperty("Text").GetString());
        Assert.AreEqual(Placed.AddHours(2), pause.GetProperty("Until").GetDateTime());
        Assert.AreEqual(JsonValueKind.Null, state.GetProperty("pauseShort").ValueKind);

        JsonElement cooldown = state.GetProperty("cooldowns")[0];
        Assert.AreEqual("ABCUSDT.PERP", cooldown.GetProperty("symbol").GetString());
        Assert.AreEqual(Placed, cooldown.GetProperty("LastTradeDate").GetDateTime());
        Assert.AreEqual(Placed.AddHours(-5), cooldown.GetProperty("LastLossDate").GetDateTime());
    }


    [TestMethod]
    public void StopIsMarked()
    {
        var (exchange, symbol, _) = Make();
        Assert.IsFalse(BuildAndRead(exchange, symbol).GetProperty("stopped").GetBoolean());
        Assert.IsTrue(BuildAndRead(exchange, symbol, stopped: true).GetProperty("stopped").GetBoolean());
    }


    [TestMethod]
    public void BuildingTheStateChangesNothing()
    {
        var (exchange, symbol, position) = Make();
        BuildAndRead(exchange, symbol);

        Assert.AreEqual(1, exchange.Data.PositionList.Count);
        Assert.AreEqual(CryptoPositionStatus.Trading, position.Status);
        Assert.AreEqual(1, position.PartList.Count);
        Assert.AreEqual(10.5m, position.PartList.Values[0].StepList.Values[0].Price);
        Assert.AreEqual("BTC dropped", exchange.Data.PauseTradingLong.Text);
        Assert.AreEqual(Placed, symbol.LastTradeDate);
    }


    [TestMethod]
    public void OnlyPlainValuesAreWritten()
    {
        Assert.IsTrue(RunStateSnapshot.IsPlainValue(typeof(decimal?)));
        Assert.IsTrue(RunStateSnapshot.IsPlainValue(typeof(DateTime)));
        Assert.IsTrue(RunStateSnapshot.IsPlainValue(typeof(CryptoTradeSide)));
        Assert.IsTrue(RunStateSnapshot.IsPlainValue(typeof(string)));
        Assert.IsFalse(RunStateSnapshot.IsPlainValue(typeof(CryptoSymbol)));
        Assert.IsFalse(RunStateSnapshot.IsPlainValue(typeof(List<int>)));
        Assert.IsFalse(RunStateSnapshot.IsPlainValue(typeof(SemaphoreSlim)));
    }


    [TestMethod]
    public void NotANumberDoesNotLoseTheState()
    {
        var (exchange, symbol, position) = Make();
        position.PriceMinPerc = float.NaN;
        JsonElement row = BuildAndRead(exchange, symbol).GetProperty("positions")[0].GetProperty("row");
        Assert.AreEqual("NaN", row.GetProperty("PriceMinPerc").GetString());
    }
}
