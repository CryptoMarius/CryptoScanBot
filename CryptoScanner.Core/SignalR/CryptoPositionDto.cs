using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.Core.SignalR;

/// <summary>
/// Lightweight DTO for broadcasting what happens to a position over SignalR: the event, the state of
/// the position right after it, and the order that filled (if the event is about a fill).
/// </summary>
public class CryptoPositionDto
{
    public int Id { get; set; }
    public int SignalId { get; set; }

    /// <summary>What happened, a name of CryptoPositionEvent</summary>
    public string Event { get; set; } = "";
    /// <summary>
    /// Only with Event=Closed: TakeProfit, StopLoss, Expired (maximum duration), Exit (asked for by the
    /// strategy or the user), Delisted, Timeout (entry never filled), Cancelled, TakeOver or Altrady.
    /// </summary>
    public string? CloseReason { get; set; }
    /// <summary>The status of the position after the event, a name of CryptoPositionStatus</summary>
    public string Status { get; set; } = "";

    public string Exchange { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string Interval { get; set; } = "";
    public string Side { get; set; } = "";
    public string Strategy { get; set; } = "";

    // All times are UTC
    public DateTime CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }
    public DateTime? CloseTime { get; set; }

    public decimal? EntryPrice { get; set; }
    public decimal BreakEvenPrice { get; set; }
    public decimal Quantity { get; set; }
    public decimal Invested { get; set; }
    public decimal Returned { get; set; }
    public decimal Commission { get; set; }
    /// <summary>Number of filled DCA's</summary>
    public int DcaCount { get; set; }

    /// <summary>Net profit in quote: the final result once closed, before that against the last price</summary>
    public decimal Profit { get; set; }
    /// <summary>The same profit in percent of the invested amount (2.5 = 2.5%)</summary>
    public decimal ProfitPercentage { get; set; }

    // The order that filled, null when the event is not about a fill
    /// <summary>Which DCA or take profit it was (1 = the first)</summary>
    public int? OrderNumber { get; set; }
    public decimal? OrderPrice { get; set; }
    public decimal? OrderQuantity { get; set; }
    public decimal? OrderValue { get; set; }


    public static CryptoPositionDto FromPosition(CryptoPosition position, CryptoPositionEvent positionEvent,
        CryptoPositionPart? part = null, CryptoPositionStep? step = null)
    {
        return new CryptoPositionDto
        {
            Id = position.Id,
            SignalId = position.SignalId,
            Event = positionEvent.ToString(),
            CloseReason = positionEvent == CryptoPositionEvent.Closed ? GetCloseReason(position, step) : null,
            Status = position.Status.ToString(),
            Exchange = position.Exchange.Name,
            Symbol = position.Symbol.Name,
            Interval = position.Interval.Name,
            Side = position.Side.ToString().ToLowerInvariant(),
            Strategy = position.StrategyText,
            CreateTime = AsUtc(position.CreateTime),
            UpdateTime = position.UpdateTime.HasValue ? AsUtc(position.UpdateTime.Value) : null,
            CloseTime = position.CloseTime.HasValue ? AsUtc(position.CloseTime.Value) : null,
            EntryPrice = position.EntryPrice,
            BreakEvenPrice = position.BreakEvenPrice,
            Quantity = position.Quantity,
            Invested = position.Invested,
            Returned = position.Returned,
            Commission = position.Commission,
            DcaCount = position.PartCount,
            // Nothing bought means no result (the stored percentage of 0 would read as -100%)
            Profit = position.Invested != 0 ? position.CurrentProfit() : 0m,
            ProfitPercentage = position.Invested != 0 ? position.CurrentProfitPercentage() : 0m,
            OrderNumber = step != null ? part?.PartNumber : null,
            OrderPrice = step?.AveragePrice,
            OrderQuantity = step?.QuantityFilled,
            OrderValue = step?.QuoteQuantityFilled,
        };
    }


    /// <summary>
    /// The event of a filled order that leaves the position open. Decided on the side of the order
    /// first: everything on the exit side is a take profit or its stop.
    /// </summary>
    public static CryptoPositionEvent GetFillEvent(CryptoPosition position, CryptoPositionPart part, CryptoPositionStep step)
    {
        if (step.Side == position.GetTakeProfitOrderSide())
            return IsStopLoss(position, step) ? CryptoPositionEvent.StopLossFilled : CryptoPositionEvent.TakeProfitFilled;
        if (part.Purpose == CryptoPartPurpose.Dca)
            return CryptoPositionEvent.DcaFilled;
        return CryptoPositionEvent.EntryFilled;
    }


    private static string GetCloseReason(CryptoPosition position, CryptoPositionStep? step)
    {
        // Timeout, TakeOver, Altrady, Cancelled and Expired say it all
        if (position.Status != CryptoPositionStatus.Ready)
            return position.Status.ToString();
        if (position.Delisted)
            return "Delisted";
        // Leaves through a repriced take profit order, so this has to be asked before the price is
        // (same order as ThreadCheckFinishedPosition.ClosedOnTakeProfit)
        if (position.ExitRequested)
            return "Exit";
        if (step != null && IsStopLoss(position, step))
            return "StopLoss";
        return "TakeProfit";
    }


    /// <summary>Filled by the stop on the exit order, unless that stop was the trail of the take profit</summary>
    private static bool IsStopLoss(CryptoPosition position, CryptoPositionStep step)
        => !PositionMonitor.IsFilledAtTarget(step) && position.TakeProfitTrailStopPrice <= 0;


    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
