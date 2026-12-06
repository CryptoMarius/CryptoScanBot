using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Model;


/// <summary>
/// Een position is een samenvatting van 1 of meerdere orders
/// </summary>
[Table("Position")]
public partial class CryptoPosition : CryptoData2
{
    [Key]
    public int Id { get; set; }
    public DateTime CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }
    public DateTime? CloseTime { get; set; }

    // FK to EmulatorRun (null on live positions; populated by the emulator).
    public int? EmulatorRunId { get; set; }

    public int ExchangeId { get; set; }
    [Computed]
    public required virtual CryptoExchange Exchange { get; set; }

    public int SymbolId { get; set; }
    [Computed]
    public required virtual CryptoSymbol Symbol { get; set; }

    public int? IntervalId { get; set; }
    [Computed]
    public required virtual CryptoInterval Interval { get; set; }

    [Computed]
    public string DisplayText { get { return Symbol.Name + " " + Interval!.Name + " " + CreateTime.ToLocalTime() + " " + SideText + " " + StrategyText; } }

    // Globale status van de positie (new, closed, wellicht andere enum?)
    public CryptoPositionStatus Status { get; set; }

    public decimal Invested { get; set; }
    public decimal Returned { get; set; }

    // The commission in quote quantity
    public decimal Commission { get; set; }
    // The fee in base quantity (Bybit Spot) (0 if none)
    public decimal CommissionBase { get; set; }
    // The fee in quote quantity (Bybit Spot)
    public decimal CommissionQuote { get; set; }
    // Amount in orders
    public decimal Reserved { get; set; }
    // The funding settled on this position so far, in quote: received positive, paid negative. Booked
    // by FundingTools at every settlement while the position is open, and part of Profit (see
    // TradeTools.CalculateProfitAndBreakEvenPrice). It does not move the break-even price.
    public decimal Funding { get; set; }
    public decimal Profit { get; set; }
    public decimal Percentage { get; set; }

    public decimal Quantity { get; set; }
    // Expected dust because of fees and ticksizes  etc.
    public decimal RemainingDust { get; set; }
    // The Break Even Price
    public decimal BreakEvenPrice { get; set; }
    // Fixed anchor for the fixed-percentage TP/DCA grid (PositionMonitor.CalculateTpPrice /
    // GetMissingFixedPercentageDcaPrices). Same formula as BreakEvenPrice, but built only from
    // Entry+Dca fills (see TradeTools.CalculateProfitAndBreakEvenPrice) - a sibling TP filling never
    // moves it, only a new DCA does (unlike BreakEvenPrice, which also reacts to a TP fill).
    public decimal TpGridBreakEvenPrice { get; set; }

    // Hulpmiddelen voor statistiek en dca (niet noodzakelijk)
    public decimal? EntryPrice { get; set; }
    public decimal? EntryAmount { get; set; }
    // The entry value (quote) the asset check approved when the position was created. EntryAmount is
    // only filled once the entry order is placed; until then this is what the paper balance holds
    // back for it (PaperAssets.UnplacedCommitment). Not persisted: after a restart the entry order
    // is on the book and EntryAmount has taken over.
    [Computed]
    public decimal? PlannedEntryAmount { get; set; }
    public decimal? ProfitPrice { get; set; }

    // Number of DCA parts that have actually been filled (Invested > 0).
    // A pending (open but unfilled) DCA part is NOT counted here — see ActiveDca.
    // Use PartList.Count for the total number of parts including pending and TP parts.
    public int PartCount { get; set; }
    // True when there is at least one DCA part that has been created but not yet filled (Invested == 0).
    public bool ActiveDca { get; set; }

    // Zou computed kunnen, maar voor de zekerheid in de database
    public bool Reposition { get; set; }


    public string? AltradyPositionId { get; set; }


    /// --------------------------------------------------------------
    /// added from the signal...
    /// --------------------------------------------------------------
    public int SignalId { get; set; }
    public DateTime SignalEventTime { get; set; } // close date candle which triggered the signal

    public string? EventText { get; set; }

    // Optional per-signal SL distance, a positive percentage from the entry, populated from
    // CryptoSignal at position creation time. When non-null, PositionMonitor.CalculateSlPrices /
    // the Altrady webhook use this instead of the percentage-based default in Settings.Trading.
    // Persisted, so the level survives an app restart instead of falling back to the default strategy.
    public decimal? SlPercentage { get; set; }

    // Optional per-signal take-profit distance (%), parallel to SlPercentage. When set the trader places
    // a single TP at this distance (close 100%) instead of the global TP grid from Settings.Trading.
    // Persisted so the level survives an app restart.
    public decimal? TpPercentage { get; set; }

    // The take profit Altrady gets at the open when the strategy moves its take profit (see
    // CryptoSignal.TpSafetyNetPercentage). Only needed for the open, so not persisted.
    [Computed]
    public decimal? TpSafetyNetPercentage { get; set; }

    // Optional per-signal DCA ladder, parallel to SlPercentage: "percentage:factor;..." (see
    // Trader.DcaLadder), populated from CryptoSignal at position creation time. When set the trader
    // and the Altrady webhook place these levels instead of Settings.Trading.DcaList - a strategy that
    // put its DCAs on its own price levels. Persisted so the levels survive an app restart.
    public string? DcaLevels { get; set; }

    // The ladder of DcaLevels as a list (a handful of levels, read from the text on every call);
    // null when the position has no ladder of its own
    [Computed]
    public List<Settings.CryptoDcaEntry>? DcaList => Trader.DcaLadder.Parse(DcaLevels);

    // Optional interval of the zone the signal was about (fvgladder trades 1h/4h gaps from a 1m signal),
    // copied from CryptoSignal at position creation time. Display only, see ChartInterval.
    public int? ZoneIntervalId { get; set; }

    // The interval the chart and TradingView open on: the zone interval when there is one, else the
    // interval of the position. The trader never uses this.
    [Computed]
    public CryptoInterval ChartInterval =>
        ZoneIntervalId is int id && GlobalData.IntervalListId.TryGetValue(id, out CryptoInterval? zoneInterval) ? zoneInterval : Interval;

    // Sticky flag: set once the position reached the SL-protection profit threshold and
    // the stop was pulled to break-even, so CalculateSlPrices keeps it at BE and never loosens it again.
    public bool SlMovedToBreakEven { get; set; }

    // Manual override, set from the "Position remove stop loss" menu item: once true,
    // PositionMonitor.CalculateSlPrices stops computing a stop/limit for this position
    // regardless of the strategy or global settings, and the existing exit order is
    // replaced by a take-profit-only order. The position itself stays open.
    public bool StopLossDisabled { get; set; }

    // The level a trailing profit lock currently sits at, 0 when it has not started (or when the
    // profit lock is not trailing). Persisted for the same reason as SlMovedToBreakEven: without it
    // a restart would recompute the stop from the current candle and hand back the ground the
    // position had already gained.
    public decimal TrailingStopPrice { get; set; }

    // The stop of a trailing last take profit (SettingsTrading.TakeProfitTrailPercentage), 0 while
    // the price has not reached that level yet. Persisted for the same reason as TrailingStopPrice.
    public decimal TakeProfitTrailStopPrice { get; set; }

    [Computed]
    public decimal MinEntry
    {
        get
        {
            decimal minEntryValue = 0;
            if (Symbol.LastPrice.HasValue)
                minEntryValue = Symbol.QuantityMinimum * (decimal)Symbol.LastPrice;

            if (Symbol.QuoteValueMinimum > 0 && Symbol.QuoteValueMinimum > minEntryValue)
                minEntryValue = Symbol.QuoteValueMinimum;

            return minEntryValue;
        }
    }

    [Computed]
    public DateTime? DelayUntil { get; set; }

    [Computed]
    public bool IsChanged { get; set; }

    [Computed]
    // todo -> rename to PartList!
    public SortedList<int, CryptoPositionPart> PartList { get; set; } = [];

    [Computed]
    public SortedList<string, CryptoPositionStep> StepOrderList { get; set; } = [];

    [Computed]
    public SemaphoreSlim ProcessPositionSemaphore { get; set; } = new(1);
    [Computed]
    public SemaphoreSlim OrdersAndTradesSemaphore { get; set; } = new(1);

    [Computed]
    public bool ForceCheckPosition { get; set; } = false;

    // The strategy moves the take profit along with the market (SignalCreateBase.HasMovingTakeProfit),
    // set by PositionMonitor.CheckStrategyTakeProfit. A take profit moved to the other side of the
    // price fills at the open of the next candle as a taker (PaperTrading), as it would on the exchange.
    [Computed]
    public bool TakeProfitMoves { get; set; } = false;

    // The strategy that opened this position asked for it to be closed (SignalCreateBase.IsExitSignal).
    // From then on the take profit is aimed one tick through the last price instead of at the target,
    // the same exit a position past its maximum duration gets; a waiting entry is cancelled instead.
    // In memory only, on purpose: the rule is asked again on every close of the position's interval,
    // so a restart finds the answer again rather than needing it stored.
    [Computed]
    public bool ExitRequested { get; set; } = false;

    // The strategy took the standing entry of this WAITING position off the book (SignalCreateBase.WithdrawEntry).
    // Kept apart from ExitRequested on purpose: an entry that fills before the cancel gets there is a
    // normal trade, and must not be sold at the market straight away the way ExitRequested would.
    // In memory only, like ExitRequested: the strategy is asked again on every candle.
    [Computed]
    public bool EntryWithdrawn { get; set; } = false;

    // Closed by DelistedPositions because the exchange no longer trades the symbol. The exchange
    // settled the position itself, so ThreadCheckFinishedPosition sends no close to Altrady.
    [Computed]
    public bool Delisted { get; set; } = false;

    [Computed]
    public decimal? TriggerPriceTop { get; set; }
    [Computed]
    public decimal? TriggerPriceBottom { get; set; }

    [Computed]
    public PendingDcaRequest? PendingDcaSignal { get; set; }

    [Computed]
    public bool HasOrdersAndTradesLoaded { get; set; } = false;

    [Computed]
    // Exchange orders (Key=OrderId, value=CryptoOrder)
    public CryptoOrderList OrderList { get; set; } = [];

    [Computed]
    // Exchange trades (Key=TradeId, value=CryptoTrade)
    public CryptoTradeList TradeList { get; set; } = [];
}


public static class CryptoPositionHelper
{
    /// <summary>
    /// What a quantity is worth above its break-even price, in quote. Long earns the distance above
    /// that price, short the distance below it - the one spot where the sign is easy to get
    /// backwards, so everyone who needs this number comes through here: the running position
    /// against the last price (CurrentProfit), and a single filled order against its fill price
    /// (TradeTools.FormatRealizedResult).
    /// The break-even price is a parameter rather than read from the position, because the trader
    /// needs the price from before the fill it is reporting on.
    /// </summary>
    public static decimal ProfitFor(this CryptoPosition position, decimal breakEvenPrice, decimal price, decimal quantity)
    {
        decimal plannedValue = quantity * breakEvenPrice; // + position.RemainingDust ????
        decimal currentValue = quantity * price;

        if (position.Side == CryptoTradeSide.Long)
            return currentValue - plannedValue;
        else
            return plannedValue - currentValue;
    }

    /// <summary>
    /// Netto winst (als je nu zou verkopen)
    /// </summary>
    public static decimal CurrentProfit(this CryptoPosition position)
    {
        if (position.Status == CryptoPositionStatus.Ready)
            return position.Profit;

        if (!position.Symbol.LastPrice.HasValue)
            return 0m;
        else
            // The funding is not in the break-even price, so it is added here (received +, paid -)
            return position.ProfitFor(position.BreakEvenPrice, position.Symbol.LastPrice.Value, position.Quantity) + position.Funding;
    }

    public static string PartCountText(this CryptoPosition position)
    {
        int partCount = position.PartCount + 1; // entry geld ook als 1
        //if (position.ActiveDca)
        //    partCount--;
        // En we willen de openstaande part niet zien totdat deze echt gevuld is
        string text = partCount.ToString();
        // + ten teken dat er een openstaande DCA klaar staat (wellicht ook nog dat ie manual is)
        if (position.ActiveDca && position.CloseTime == null)
            text += "+";
        return text;
    }

    /// <summary>
    /// Netto waarde (als je nu zou verkopen)
    /// </summary>
    public static decimal CurrentValue(this CryptoPosition position)
    {
        if (position.Status == CryptoPositionStatus.Ready)
            return 0; // position.Profit; die hebben we niet meer..

        return position.Invested - position.Returned + position.CurrentProfit();
    }

    /// <summary>
    /// Winst percentage (als je nu zou verkopen)
    /// </summary>
    public static decimal CurrentProfitPercentage(this CryptoPosition position)
    {
        // The stored percentage is 100 based (104 = 4% profit), the grids show the profit itself
        if (position.Status == CryptoPositionStatus.Ready)
            return position.Percentage - 100m;

        decimal total = position.Invested - position.Returned;
        if (total == 0)
            return 0m;
        else
        {
            if (position.Invested != 0)
                return 100 * position.CurrentProfit() / position.Invested; // total; Met de invested is het de netpnl% van altrady
            else return 0;
        }
    }

    /// <summary>
    /// How far the last price sits past break-even, in percent of the break-even price: positive is
    /// profit. On the same 0-based scale for a finished position as for a running one since
    /// 26-09-2026: it used to return the stored 100-based percentage for Ready and 0-based
    /// otherwise, and the callers subtracted 100 from both, so a running position showed -98
    /// instead of +2 (open point 29).
    /// </summary>
    public static decimal CurrentBreakEvenPercentage(this CryptoPosition position)
    {
        if (position.Status == CryptoPositionStatus.Ready)
            return position.Percentage - 100m;

        if (!position.Symbol.LastPrice.HasValue)
            return 0m;

        if (position.BreakEvenPrice == 0 || position.Symbol.LastPrice.Value == 0)
            return 0;

        // Both sides measured against the break-even price; the long used to divide by the last price.
        if (position.Side == CryptoTradeSide.Long)
            return 100 * (position.Symbol.LastPrice.Value - position.BreakEvenPrice) / position.BreakEvenPrice;
        else
            return 100 * (position.BreakEvenPrice - position.Symbol.LastPrice.Value) / position.BreakEvenPrice;
    }

    public static TimeSpan Duration(this CryptoPosition position)
    {
        TimeSpan span;
        if (position.CloseTime.HasValue)
            span = (DateTime)position.CloseTime - position.CreateTime;
        else
            span = GlobalData.Clock.UtcNow - position.CreateTime;
        return span;
    }


    public static string DurationText(this CryptoPosition position)
    {
        TimeSpan span = position.Duration();

        string text = "";
        if (span.Days > 0)
            text += $"{span.Days}d";
        if (span.Hours > 0)
            text += $" {span.Hours}h";
        if (span.Minutes > 0)
            text += $" {span.Minutes}m";
        //if (span.Seconds > 0)
        //    text += $" {span.Seconds}s";
        return text.Trim();
    }


    public static CryptoOrderSide GetEntryOrderSide(this CryptoPosition position)
    {
        if (position.Side == CryptoTradeSide.Long)
            return CryptoOrderSide.Buy;
        else
            return CryptoOrderSide.Sell;
    }


    public static CryptoOrderSide GetTakeProfitOrderSide(this CryptoPosition position)
    {
        if (position.Side == CryptoTradeSide.Long)
            return CryptoOrderSide.Sell;
        else
            return CryptoOrderSide.Buy;
    }

}
