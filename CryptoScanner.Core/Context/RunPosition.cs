using System.Data;
using System.Globalization;

using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using Dapper;

namespace CryptoScanner.Core.Context;

/// <summary>
/// One position of an emulator run, reduced to what the totals of the run need: the counts and sums
/// on the run row, the position digest, the capital use and the capital check. A few hundred bytes
/// instead of a position with its parts, steps, orders and trades.
/// <para>
/// Made in two ways that must give the same: from a position in memory at the end of a run
/// (<see cref="FromPosition"/>, the emulator since 11-12-2026, see RunStore) and from the Position
/// table (<see cref="Load"/>, the runs from before that and the migration). The numbers are taken the
/// way the table hands them over - a decimal through its invariant text, as it is stored - so the two
/// agree to the last digit (RunPositionTests).
/// </para>
/// </summary>
public sealed class RunPosition
{
    public int Id { get; init; }
    public int SymbolId { get; init; }
    public string? Quote { get; init; }
    public string? Base { get; init; }
    public int Side { get; init; }
    public int Status { get; init; }
    public string? Strategy { get; init; }
    public int IntervalId { get; init; }
    public DateTime CreateTime { get; init; }
    public DateTime? CloseTime { get; init; }
    public int PartCount { get; init; }

    public decimal? Profit { get; init; }
    public decimal? Invested { get; init; }
    public decimal? Returned { get; init; }
    public decimal? Quantity { get; init; }
    public decimal? Commission { get; init; }
    public decimal? Funding { get; init; }
    public decimal? SignalPrice { get; init; }
    public decimal? SlPercentage { get; init; }

    // The market at the entry, as the digest keeps it
    public double? TrendPercentagePrimary { get; init; }
    public double? TrendPercentageSecondary { get; init; }
    public double? StochOscillator { get; init; }
    public double? StochSignal { get; init; }
    public double? Rsi { get; init; }
    public double? BollingerBandsPercentage { get; init; }
    public double? MacdHistogram { get; init; }
    public double? Barometer1h { get; init; }
    public double? Trend1h { get; init; }
    public string? EventText { get; init; }
    public double? PriceMinPerc { get; init; }
    public double? PriceMaxPerc { get; init; }

    /// <summary>
    /// The value at the end of the run of a position still open with money in it: what was taken back
    /// plus the remaining quantity at the end price, minus the money put in and the costs (the other
    /// way round for a short), plus the funding. Null when it is closed, has nothing in it, or no end
    /// price was known.
    /// </summary>
    public decimal? OpenPnl { get; init; }

    /// <summary>
    /// The average price of the filled orders that closed the position (the sells of a long, the buys
    /// of a short), for the chart of an emulator run (since 14-12-2026). Null when nothing was closed.
    /// </summary>
    public decimal? ExitPrice { get; init; }

    /// <summary>The take profit as it was last placed (a parked trailing order left out); null without one.</summary>
    public decimal? TakeProfitPrice { get; init; }

    /// <summary>The stop-loss trigger as it was last placed; null without one.</summary>
    public decimal? StopPrice { get; init; }

    /// <summary>Every filled entry and DCA order (the buys of a long, the sells of a short), for the capital use.</summary>
    public List<RunFill> Fills { get; init; } = [];

    /// <summary>Closed, with money put to work: a cancelled or timed-out entry never became a trade.</summary>
    public bool IsTraded => CloseTime != null && Invested > 0;


    //public readonly record struct RunFill(DateTime FilledAt, decimal Quote);
    /// <summary>
    /// One filled entry or DCA order: when, for how much quote and (since 14-12-2026, for the chart of
    /// an emulator run) at what price.
    /// </summary>
    public readonly record struct RunFill(DateTime FilledAt, decimal Quote, decimal Price = 0m);


    /// <summary>One order of a position, reduced to what <see cref="Levels"/> needs.</summary>
    private readonly record struct RunOrder(int Id, CryptoPartPurpose Purpose, CryptoOrderSide Side, CryptoOrderStatus Status,
        decimal Price, decimal AveragePrice, decimal QuantityFilled, decimal QuoteQuantityFilled, decimal? StopPrice);


    /// <summary>
    /// The exit price, the take profit and the stop of a position from its orders. The take profit and
    /// the stop are the ones placed last (highest order id), so the result does not depend on the order
    /// in which the orders are handed in - the memory and the table give the same. A take profit five
    /// times beyond the entry is the parked order of a trailing last take profit, not a level
    /// (PositionTools.IsParkedTakeProfit).
    /// </summary>
    private static (decimal? Exit, decimal? TakeProfit, decimal? Stop) Levels(IEnumerable<RunOrder> orders, int side, decimal? entryPrice)
    {
        bool isLong = side == (int)CryptoTradeSide.Long;
        CryptoOrderSide exitSide = isLong ? CryptoOrderSide.Sell : CryptoOrderSide.Buy;
        decimal quote = 0m, quantity = 0m;
        decimal? lastExit = null, takeProfit = null, stop = null;
        int lastExitId = int.MinValue, takeProfitId = int.MinValue, stopId = int.MinValue;
        foreach (RunOrder order in orders)
        {
            if (order.Side == exitSide && order.Status.IsFilled())
            {
                if (order.QuantityFilled > 0 && order.QuoteQuantityFilled > 0)
                {
                    quote += order.QuoteQuantityFilled;
                    quantity += order.QuantityFilled;
                }
                if (order.Id > lastExitId)
                {
                    lastExitId = order.Id;
                    lastExit = order.AveragePrice > 0 ? order.AveragePrice : order.Price;
                }
            }

            if (order.Purpose != CryptoPartPurpose.TakeProfit)
                continue;
            bool parked = entryPrice > 0 && (isLong ? order.Price >= 5m * entryPrice.Value : order.Price <= entryPrice.Value / 5m);
            if (order.Price > 0 && !parked && order.Id > takeProfitId)
            {
                takeProfitId = order.Id;
                takeProfit = order.Price;
            }
            if (order.StopPrice > 0 && order.Id > stopId)
            {
                stopId = order.Id;
                stop = order.StopPrice;
            }
        }
        decimal? exit = quantity > 0 ? quote / quantity : lastExit;
        return (exit, takeProfit, stop);
    }


    /// <summary>The price of the earliest fill: the entry, for telling a parked take profit apart.</summary>
    private static decimal? FirstFillPrice(List<RunFill> fills)
    {
        RunFill? first = null;
        foreach (RunFill fill in fills)
        {
            if (fill.Price > 0 && (first == null || fill.FilledAt < first.Value.FilledAt))
                first = fill;
        }
        return first?.Price;
    }


    /// <summary>
    /// The line of a position in memory. <paramref name="endPrice"/> is the price of the base coin on
    /// the last day of the capital line, for a position that is still open; null for a closed one.
    /// </summary>
    public static RunPosition FromPosition(CryptoPosition position, decimal? endPrice)
    {
        decimal? invested = Stored(position.Invested);
        List<RunFill> fills = [];
        List<RunOrder> orders = [];
        CryptoOrderSide entrySide = position.Side == CryptoTradeSide.Long ? CryptoOrderSide.Buy : CryptoOrderSide.Sell;
        foreach (CryptoPositionPart part in position.PartList.Values)
        {
            foreach (CryptoPositionStep step in part.StepList.Values)
            {
                orders.Add(new RunOrder(step.Id, part.Purpose, step.Side, step.Status, Stored(step.Price), Stored(step.AveragePrice),
                    Stored(step.QuantityFilled), Stored(step.QuoteQuantityFilled), step.StopPrice is decimal stepStop ? Stored(stepStop) : null));
                if (invested > 0
                    && (step.Status == CryptoOrderStatus.PartiallyAndClosed || step.Status == CryptoOrderStatus.Filled)
                    && step.QuoteQuantityFilled > 0 && step.Side == entrySide && step.CloseTime != null)
                {
                    //fills.Add(new RunFill(step.CloseTime.Value, Stored(step.QuoteQuantityFilled)));
                    fills.Add(new RunFill(step.CloseTime.Value, Stored(step.QuoteQuantityFilled),
                        Stored(step.AveragePrice > 0 ? step.AveragePrice : step.Price)));
                }
            }
        }
        (decimal? exitPrice, decimal? takeProfitPrice, decimal? stopPrice) = Levels(orders, (int)position.Side, FirstFillPrice(fills));

        RunPosition line = new()
        {
            Id = position.Id,
            SymbolId = position.SymbolId,
            Quote = position.Symbol.Quote,
            Base = position.Symbol.Base,
            Side = (int)position.Side,
            Status = (int)position.Status,
            Strategy = position.Strategy,
            IntervalId = position.IntervalId ?? 0,
            CreateTime = position.CreateTime,
            CloseTime = position.CloseTime,
            PartCount = position.PartCount,
            Profit = Stored(position.Profit),
            Invested = invested,
            Returned = Stored(position.Returned),
            Quantity = Stored(position.Quantity),
            Commission = Stored(position.Commission),
            Funding = Stored(position.Funding),
            SignalPrice = Stored(position.SignalPrice),
            SlPercentage = position.SlPercentage is decimal sl ? Stored(sl) : null,
            TrendPercentagePrimary = position.TrendPercentagePrimary,
            TrendPercentageSecondary = position.TrendPercentageSecondary,
            StochOscillator = position.StochOscillator,
            StochSignal = position.StochSignal,
            Rsi = position.Rsi,
            BollingerBandsPercentage = position.BollingerBandsPercentage,
            MacdHistogram = position.MacdHistogram,
            Barometer1h = position.Barometer1h,
            Trend1h = position.Trend1h is CryptoTrendIndicator trend ? (int)trend : null,
            EventText = position.EventText,
            PriceMinPerc = position.PriceMinPerc,
            PriceMaxPerc = position.PriceMaxPerc,
            ExitPrice = exitPrice,
            TakeProfitPrice = takeProfitPrice,
            StopPrice = stopPrice,
            Fills = fills,
        };
        return line.WithOpenPnl(endPrice);
    }


    /// <summary>This line with its <see cref="OpenPnl"/> at <paramref name="endPrice"/>.</summary>
    private RunPosition WithOpenPnl(decimal? endPrice)
    {
        if (CloseTime != null || !(Invested > 0) || endPrice == null)
            return this;

        decimal returned = Returned ?? 0, quantity = Quantity ?? 0, invested = Invested ?? 0, commission = Commission ?? 0;
        decimal value = Side == (int)CryptoTradeSide.Long
            ? returned + quantity * endPrice.Value - invested - commission
            : invested - returned - commission - quantity * endPrice.Value;
        value += Funding ?? 0;

        return new RunPosition
        {
            Id = Id, SymbolId = SymbolId, Quote = Quote, Base = Base, Side = Side, Status = Status,
            Strategy = Strategy, IntervalId = IntervalId, CreateTime = CreateTime, CloseTime = CloseTime,
            PartCount = PartCount, Profit = Profit, Invested = Invested, Returned = Returned,
            Quantity = Quantity, Commission = Commission, Funding = Funding, SignalPrice = SignalPrice,
            SlPercentage = SlPercentage, TrendPercentagePrimary = TrendPercentagePrimary,
            TrendPercentageSecondary = TrendPercentageSecondary, StochOscillator = StochOscillator,
            StochSignal = StochSignal, Rsi = Rsi, BollingerBandsPercentage = BollingerBandsPercentage,
            MacdHistogram = MacdHistogram, Barometer1h = Barometer1h, Trend1h = Trend1h,
            EventText = EventText, PriceMinPerc = PriceMinPerc, PriceMaxPerc = PriceMaxPerc,
            ExitPrice = ExitPrice, TakeProfitPrice = TakeProfitPrice, StopPrice = StopPrice,
            Fills = Fills, OpenPnl = value,
        };
    }


    /// <summary>
    /// The price per coin on the last day of a capital line: the end price of the positions still
    /// open. The highest when a coin has two rows that day, as the digest query did.
    /// </summary>
    public static Dictionary<string, decimal> EndPrices(IEnumerable<CryptoAssetSnapshot> snapshots)
    {
        List<CryptoAssetSnapshot> rows = [.. snapshots];
        if (rows.Count == 0)
            return [];
        DateTime last = rows.Max(r => r.SnapshotDate);
        return rows.Where(r => r.SnapshotDate == last)
            .GroupBy(r => r.Name)
            .ToDictionary(g => g.Key, g => g.Max(r => Stored(r.Price)));
    }


    /// <summary>A decimal as a double the way SQLite's CAST(... as REAL) made it from the stored text.</summary>
    public static double ToDouble(decimal value) =>
        double.Parse(value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);


    /// <summary>
    /// A decimal as the table hands it back: stored as its invariant text, read back from it. Keeps a
    /// value from memory and the same value from the table equal, trailing zeros included.
    /// </summary>
    private static decimal Stored(decimal value) =>
        decimal.Parse(value.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);


    // ── From the Position table ─────────────────────────────────────────────────────────────────

    private const string PositionsSql =
        "select p.Id, p.SymbolId, s.Quote, s.Base, p.Side, p.Status, p.Strategy, p.IntervalId, p.CreateTime, p.CloseTime, " +
        "       p.PartCount, p.Profit, p.Invested, p.Returned, p.Quantity, p.Commission, p.Funding, p.SignalPrice, p.SlPercentage, " +
        "       p.TrendPercentagePrimary, p.TrendPercentageSecondary, p.StochOscillator, p.StochSignal, p.Rsi, " +
        "       p.BollingerBandsPercentage, p.MacdHistogram, p.Barometer1h, p.Trend1h, p.EventText, p.PriceMinPerc, p.PriceMaxPerc " +
        "from position p left join symbol s on s.Id = p.SymbolId " +
        "where p.EmulatorRunId = @id order by p.Id";

    /// <summary>
    /// Every filled entry and DCA order of the positions of one run: the buys of a long, the sells of
    /// a short. Only the filled statuses - a cancelled DCA step can carry a QuoteQuantityFilled without
    /// ever having been bought.
    /// </summary>
    //private const string FillsSql =
    //    "select s.PositionId, s.CloseTime as FilledAt, s.QuoteQuantityFilled as Quote " +
    private const string FillsSql =
        "select s.PositionId, s.CloseTime as FilledAt, s.QuoteQuantityFilled as Quote, s.AveragePrice, s.Price as OrderPrice " +
        "from PositionStep s join Position p on p.Id = s.PositionId " +
        "where p.EmulatorRunId = @id " +
        "  and s.Status in (@partiallyAndClosed, @filled) and CAST(s.QuoteQuantityFilled as REAL) > 0 " +
        "  and ((p.Side = @longSide and s.Side = @buy) or (p.Side = @shortSide and s.Side = @sell)) " +
        "order by s.Id";

    /// <summary>Every order of the positions of one run, for the exit price, the take profit and the stop (<see cref="Levels"/>).</summary>
    private const string OrdersSql =
        "select s.PositionId, s.Id, s.Side, s.Status, s.Price, s.AveragePrice, s.QuantityFilled, s.QuoteQuantityFilled, s.StopPrice, " +
        "       pp.Purpose " +
        "from PositionStep s join PositionPart pp on pp.Id = s.PositionPartId join Position p on p.Id = s.PositionId " +
        "where p.EmulatorRunId = @id";

    private const string EndPricesSql =
        "select Name, Price, SnapshotDate from AssetSnapshot where EmulatorRunId = @id " +
        "  and SnapshotDate = (select max(SnapshotDate) from AssetSnapshot where EmulatorRunId = @id)";


    /// <summary>The positions of one run from the Position table, in Id order; empty when they are gone.</summary>
    public static List<RunPosition> Load(CryptoDatabase database, int runId) => Load(database.Connection, runId);


    /// <inheritdoc cref="Load(CryptoDatabase, int)"/>
    public static List<RunPosition> Load(IDbConnection connection, int runId)
    {
        Dictionary<int, List<RunFill>> fills = [];
        foreach (FillRow row in connection.Query<FillRow>(FillsSql, new
        {
            id = runId,
            partiallyAndClosed = (int)CryptoOrderStatus.PartiallyAndClosed,
            filled = (int)CryptoOrderStatus.Filled,
            longSide = (int)CryptoTradeSide.Long,
            shortSide = (int)CryptoTradeSide.Short,
            buy = (int)CryptoOrderSide.Buy,
            sell = (int)CryptoOrderSide.Sell,
        }))
        {
            decimal? quote = Text(row.Quote);
            if (row.FilledAt == null || quote == null)
                continue;
            if (!fills.TryGetValue(row.PositionId, out List<RunFill>? list))
                fills[row.PositionId] = list = [];
            //list.Add(new RunFill(row.FilledAt.Value, quote.Value));
            decimal averagePrice = Text(row.AveragePrice) ?? 0m;
            list.Add(new RunFill(row.FilledAt.Value, quote.Value, averagePrice > 0 ? averagePrice : Text(row.OrderPrice) ?? 0m));
        }

        Dictionary<int, List<RunOrder>> orders = [];
        foreach (OrderRow row in connection.Query<OrderRow>(OrdersSql, new { id = runId }))
        {
            if (!orders.TryGetValue(row.PositionId, out List<RunOrder>? list))
                orders[row.PositionId] = list = [];
            list.Add(new RunOrder(row.Id, (CryptoPartPurpose)row.Purpose, (CryptoOrderSide)row.Side, (CryptoOrderStatus)row.Status,
                Text(row.Price) ?? 0m, Text(row.AveragePrice) ?? 0m, Text(row.QuantityFilled) ?? 0m, Text(row.QuoteQuantityFilled) ?? 0m,
                Text(row.StopPrice)));
        }

        Dictionary<string, decimal> endPrices = EndPrices(connection.Query<CryptoAssetSnapshot>(EndPricesSql, new { id = runId }));

        List<RunPosition> positions = [];
        foreach (PositionRow r in connection.Query<PositionRow>(PositionsSql, new { id = runId }))
        {
            decimal? invested = Text(r.Invested);
            List<RunFill> ownFills = invested > 0 && fills.TryGetValue(r.Id, out List<RunFill>? own) ? own : [];
            // The parked take profit is told apart by the first fill of ALL entry orders, as in memory
            (decimal? exitPrice, decimal? takeProfitPrice, decimal? stopPrice) = Levels(
                orders.TryGetValue(r.Id, out List<RunOrder>? ownOrders) ? ownOrders : [], r.Side, FirstFillPrice(ownFills));
            RunPosition line = new()
            {
                Id = r.Id,
                SymbolId = r.SymbolId,
                Quote = r.Quote,
                Base = r.Base,
                Side = r.Side,
                Status = r.Status,
                Strategy = r.Strategy,
                IntervalId = r.IntervalId ?? 0,
                CreateTime = r.CreateTime,
                CloseTime = r.CloseTime,
                PartCount = r.PartCount,
                Profit = Text(r.Profit),
                Invested = invested,
                Returned = Text(r.Returned),
                Quantity = Text(r.Quantity),
                Commission = Text(r.Commission),
                Funding = Text(r.Funding),
                SignalPrice = Text(r.SignalPrice),
                SlPercentage = Text(r.SlPercentage),
                TrendPercentagePrimary = Number(r.TrendPercentagePrimary),
                TrendPercentageSecondary = Number(r.TrendPercentageSecondary),
                StochOscillator = Number(r.StochOscillator),
                StochSignal = Number(r.StochSignal),
                Rsi = Number(r.Rsi),
                BollingerBandsPercentage = Number(r.BollingerBandsPercentage),
                MacdHistogram = Number(r.MacdHistogram),
                Barometer1h = Number(r.Barometer1h),
                Trend1h = Number(r.Trend1h),
                EventText = r.EventText,
                PriceMinPerc = Number(r.PriceMinPerc),
                PriceMaxPerc = Number(r.PriceMaxPerc),
                ExitPrice = exitPrice,
                TakeProfitPrice = takeProfitPrice,
                StopPrice = stopPrice,
                // Only the positions that put money to work count for the capital use
                //Fills = invested > 0 && fills.TryGetValue(r.Id, out List<RunFill>? own) ? own : [],
                Fills = ownFills,
            };
            decimal? endPrice = r.Base != null && endPrices.TryGetValue(r.Base, out decimal price) ? price : null;
            positions.Add(line.WithOpenPnl(endPrice));
        }
        return positions;
    }


    /// <summary>
    /// A TEXT column as a number: an empty one is not a zero but an absent value (a symbol at RSI 0 in
    /// every analysis otherwise).
    /// </summary>
    private static double? Number(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        return double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out double parsed) ? parsed : null;
    }


    private static decimal? Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsed))
            return parsed;
        return double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out double asDouble) ? (decimal)asDouble : null;
    }


    private sealed class PositionRow
    {
        public int Id { get; set; }
        public int SymbolId { get; set; }
        public string? Quote { get; set; }
        public string? Base { get; set; }
        public int Side { get; set; }
        public int Status { get; set; }
        public string? Strategy { get; set; }
        public int? IntervalId { get; set; }
        public DateTime CreateTime { get; set; }
        public DateTime? CloseTime { get; set; }
        public int PartCount { get; set; }
        public string? Profit { get; set; }
        public string? Invested { get; set; }
        public string? Returned { get; set; }
        public string? Quantity { get; set; }
        public string? Commission { get; set; }
        public string? Funding { get; set; }
        public string? SignalPrice { get; set; }
        public string? SlPercentage { get; set; }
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
    }


    private sealed class FillRow
    {
        public int PositionId { get; set; }
        public DateTime? FilledAt { get; set; }
        public string? Quote { get; set; }
        public string? AveragePrice { get; set; }
        public string? OrderPrice { get; set; }
    }


    private sealed class OrderRow
    {
        public int PositionId { get; set; }
        public int Id { get; set; }
        public int Side { get; set; }
        public int Status { get; set; }
        public int Purpose { get; set; }
        public string? Price { get; set; }
        public string? AveragePrice { get; set; }
        public string? QuantityFilled { get; set; }
        public string? QuoteQuantityFilled { get; set; }
        public string? StopPrice { get; set; }
    }
}
