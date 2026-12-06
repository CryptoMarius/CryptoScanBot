using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Exchange = CryptoScanner.Core.Model.CryptoExchange;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// A take profit the strategy moves (stobb.band TakeProfitMoving) can land on the other side of the
/// price. On the exchange it then takes the book at once at the price of that moment; the paper
/// trader fills it at the open of the first candle as a taker. Every other limit keeps its old rule.
/// Also: a moving take profit sends a close to Altrady, which only holds the safety net.
/// </summary>
[TestClass]
public class MovingTakeProfitTests
{
    private static readonly DateTime Placed = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);

    private static (CryptoPosition position, CryptoPositionPart part, CryptoPositionStep step) Make(
        CryptoTradeSide side, bool moves, CryptoPartPurpose purpose = CryptoPartPurpose.TakeProfit)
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
        };
        var position = new CryptoPosition
        {
            Id = 1,
            CreateTime = Placed,
            Exchange = exchange,
            ExchangeId = exchange.Id,
            Symbol = symbol,
            SymbolId = 1,
            Interval = new CryptoInterval { Id = 1, Name = "1m", IntervalPeriod = CryptoIntervalPeriod.interval1m, Duration = 60 },
            Side = side,
            Status = CryptoPositionStatus.Trading,
            TakeProfitMoves = moves,
        };
        var part = new CryptoPositionPart { Id = 10, PositionId = 1, Position = position, Exchange = exchange, Symbol = symbol, Purpose = purpose };
        var step = new CryptoPositionStep
        {
            Id = 100,
            PositionId = 1,
            PositionPartId = 10,
            Side = side == CryptoTradeSide.Long ? CryptoOrderSide.Sell : CryptoOrderSide.Buy,
            OrderType = CryptoOrderType.Limit,
            Status = CryptoOrderStatus.New,
            Price = 10m,
            Quantity = 1m,
            CreateTime = Placed,
        };
        return (position, part, step);
    }

    private static CryptoCandle Candle(decimal open, int minutesAfterPlacing = 0)
        => new() { TickDecimals = 3, OpenTime = CandleTime.FromDateTime(Placed.AddMinutes(minutesAfterPlacing)), Open = open, High = open + 1, Low = open - 1, Close = open };


    [TestMethod]
    public void LongTakeProfitBelowTheOpenTakesTheOpen()
    {
        var (position, part, step) = Make(CryptoTradeSide.Long, moves: true);
        Assert.IsTrue(PaperTrading.MovedTakeProfitTakesTheOpen(position, part, step, Candle(10.5m), 1));
    }


    [TestMethod]
    public void ShortTakeProfitAboveTheOpenTakesTheOpen()
    {
        var (position, part, step) = Make(CryptoTradeSide.Short, moves: true);
        Assert.IsTrue(PaperTrading.MovedTakeProfitTakesTheOpen(position, part, step, Candle(9.5m), 1));
    }


    [TestMethod]
    public void TakeProfitStillAheadOfThePriceKeepsItsOwnPrice()
    {
        var (position, part, step) = Make(CryptoTradeSide.Long, moves: true);
        Assert.IsFalse(PaperTrading.MovedTakeProfitTakesTheOpen(position, part, step, Candle(9.5m), 1));
    }


    [TestMethod]
    public void OnlyTheFirstCandleAfterPlacing()
    {
        var (position, part, step) = Make(CryptoTradeSide.Long, moves: true);
        Assert.IsFalse(PaperTrading.MovedTakeProfitTakesTheOpen(position, part, step, Candle(10.5m, 5), 1));
    }


    [TestMethod]
    public void FixedTakeProfitAndEntriesKeepTheOldRule()
    {
        var (position, part, step) = Make(CryptoTradeSide.Long, moves: false);
        Assert.IsFalse(PaperTrading.MovedTakeProfitTakesTheOpen(position, part, step, Candle(10.5m), 1));

        var (position2, part2, step2) = Make(CryptoTradeSide.Long, moves: true, CryptoPartPurpose.Dca);
        Assert.IsFalse(PaperTrading.MovedTakeProfitTakesTheOpen(position2, part2, step2, Candle(10.5m), 1));
    }


    [TestMethod]
    public void MovingTakeProfitClosesAtAltradyAfterAll()
    {
        var (position, part, step) = Make(CryptoTradeSide.Long, moves: true);
        position.PartList.TryAdd(part.Id, part);
        step.Status = CryptoOrderStatus.Filled;
        step.AveragePrice = step.Price;
        step.QuantityFilled = 1m;
        step.CloseTime = Placed.AddMinutes(3);
        part.StepList.TryAdd(step.Id, step);
        Assert.IsFalse(ThreadCheckFinishedPosition.ClosedOnTakeProfit(position, Placed.AddMinutes(4)));

        position.TakeProfitMoves = false;
        Assert.IsTrue(ThreadCheckFinishedPosition.ClosedOnTakeProfit(position, Placed.AddMinutes(4)));
    }


    [TestMethod]
    public void UnchangedStepIsNotWrittenAgain()
    {
        var (_, _, step) = Make(CryptoTradeSide.Long, moves: false);
        Assert.IsTrue(step.ChangedSincePersisted());
        step.MarkPersisted();
        Assert.IsFalse(step.ChangedSincePersisted());
        step.Commission = 0.01m;
        Assert.IsTrue(step.ChangedSincePersisted());
        step.MarkPersisted();
        step.CloseTime = Placed;
        Assert.IsTrue(step.ChangedSincePersisted());
    }
}
