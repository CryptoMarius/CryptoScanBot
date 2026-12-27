using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Dapper;

namespace CryptoScanner.Chart.ViewModels.Chart;

public class ExtraData
{
    public static void LoadSignalsForSymbol(CryptoSymbol symbol, CandleTime from, CandleTime to, int? emulatorRunId, List<CryptoSignal> signals)
    {
        signals.Clear();

        // Bound to the visible window (from, to] AND to a single source: emulatorRunId set → that
        // emulator run's signals; null → live signals only (EmulatorRunId IS NULL). Without these the
        // query returned every signal of the symbol across ALL runs (and live), so the chart drew them
        // all on top of each other and became unreadable.
        string runFilter = emulatorRunId.HasValue ? "and EmulatorRunId = @RunId " : "and EmulatorRunId is null ";
        string sql = "select * from signal where SymbolId = @SymbolId " +
            "and CloseDate > @From and CloseDate <= @To " + runFilter;

        using var database = new CryptoDatabase();
        try
        {
            foreach (CryptoSignal signal in database.Connection.Query<CryptoSignal>(sql,
                new { SymbolId = symbol.Id, From = from.ToDateTime(), To = to.ToDateTime(), RunId = emulatorRunId }))
            {
                if (GlobalData.ExchangeListId.TryGetValue(signal.ExchangeId, out Core.Model.CryptoExchange? exchange2))
                {
                    signal.Exchange = exchange2;

                    if (exchange2.SymbolListId.TryGetValue(signal.SymbolId, out CryptoSymbol? symbolX))
                    {
                        signal.Symbol = symbolX;

                        if (GlobalData.IntervalListId.TryGetValue(signal.IntervalId, out CryptoInterval? interval))
                            signal.Interval = interval;

                        signals.Add(signal);
                    }
                }
            }
        }
        finally
        {
            database.Close();
        }
    }

    public static void LoadPositionsForSymbol(CryptoSymbol symbol, CandleTime from, CandleTime to, int? emulatorRunId, List<CryptoPosition> positions)
    {
        using var database = new CryptoDatabase();
        try
        {

            //Steps.Clear();
            //string sql = "select positionstep.* from positionstep " +
            //    "inner join position on position.id=positionstep.positionid " +
            //    "where position.SymbolId = @SymbolId " +
            //    "and positionstep.status in (0,1,2,3) " +
            //    "and positionstep.CreateTime > @CloseTime";
            ////"and not positionstep.CloseTime is null " +

            //foreach (CryptoPositionStep step in database.Connection.Query<CryptoPositionStep>(sql,
            //   new { SymbolId = data.Symbol.Id, CloseTime = from.ToDateTime().AddDays(-3) }))
            //{
            //    Steps.Add(step);
            //}


            positions.Clear();

            // Only positions whose lifetime overlaps the visible window [from, to], and only for one
            // source: emulatorRunId set → that emulator run; null → live positions only (EmulatorRunId
            // IS NULL). Filtering on the position itself (not via a positionstep join) also stops the
            // same position being returned once per step. Previously this loaded every position of the
            // symbol across ALL runs with no upper bound, which made the chart unreadable.
            string runFilter = emulatorRunId.HasValue ? "and EmulatorRunId = @RunId " : "and EmulatorRunId is null ";
            string sql = "select * from position where SymbolId = @SymbolId " +
                "and CreateTime <= @To and (CloseTime is null or CloseTime >= @From) " + runFilter +
                "order by CreateTime";

            foreach (CryptoPosition position in database.Connection.Query<CryptoPosition>(sql,
               new { SymbolId = symbol.Id, From = from.ToDateTime(), To = to.ToDateTime(), RunId = emulatorRunId }))
            {
                if (GlobalData.ExchangeListId.TryGetValue(position.ExchangeId, out Core.Model.CryptoExchange? exchange))
                {
                    position.Exchange = exchange;
                    if (exchange.SymbolListId.TryGetValue(position.SymbolId, out CryptoSymbol? symbolX))
                    {
                        position.Symbol = symbolX;
                        if (GlobalData.IntervalListId.TryGetValue((int)position.IntervalId!, out CryptoInterval? interval))
                            position.Interval = interval;

                        positions.Add(position);
                        PositionTools.LoadPosition(database, position);
                    }
                }

            }

            // An emulator run whose positions are not in the Position table (an older run, and since
            // 11-12-2026 every run: the emulator keeps them in memory): drawn from the digest on the
            // run row instead (14-12-2026). Never for the scanner itself (emulatorRunId null).
            if (emulatorRunId.HasValue && positions.Count == 0
                && !database.Connection.ExecuteScalar<bool>("select exists(select 1 from position where EmulatorRunId = @RunId)", new { RunId = emulatorRunId }))
            {
                LoadPositionsFromDigest(database, symbol, from, to, emulatorRunId.Value, positions);
            }
        }
        finally
        {
            database.Close();
        }
    }


    // The digest last read, so stepping through the positions of one run does not unpack it every time
    private static (int RunId, int Length, string? Stored)? digestCache;


    /// <summary>
    /// The positions of <paramref name="symbol"/> in emulator run <paramref name="runId"/> from the digest
    /// on its run row, rebuilt as a position with an entry part, a part per filled DCA and a take profit
    /// part, so the chart draws them as it draws a position from the table. What the digest has:
    /// <list type="bullet">
    /// <item>since 14-12-2026 the filled entry and DCA orders, the exit price, the take profit and the stop;</item>
    /// <item>from 26-11-2026 only the signal price and the stop-loss distance in percent, so the entry at the
    /// signal price and a stop worked out from that distance (the stop as it stood at the entry);</item>
    /// <item>before that only the open and close moments: the entry line is drawn at no price, so nothing.</item>
    /// </list>
    /// </summary>
    private static void LoadPositionsFromDigest(CryptoDatabase database, CryptoSymbol symbol, CandleTime from, CandleTime to,
        int runId, List<CryptoPosition> positions)
    {
        int length = database.Connection.ExecuteScalar<int?>("select length(PositionDigestJson) from EmulatorRun where Id = @runId", new { runId }) ?? 0;
        if (length == 0)
            return;
        string? stored;
        if (digestCache is { } cache && cache.RunId == runId && cache.Length == length)
            stored = cache.Stored;
        else
        {
            stored = database.Connection.ExecuteScalar<string?>("select PositionDigestJson from EmulatorRun where Id = @runId", new { runId });
            digestCache = (runId, length, stored);
        }

        foreach (PositionDigestReader.Entry entry in PositionDigestReader.ForSymbol(stored, symbol.Id, from.ToDateTime(), to.ToDateTime()))
        {
            CryptoInterval? interval = entry.IntervalId is int intervalId && GlobalData.IntervalListId.TryGetValue(intervalId, out CryptoInterval? found)
                ? found : null;
            if (interval == null)
                continue;
            CryptoPosition? position = FromDigest(symbol, interval, runId, entry);
            if (position != null)
                positions.Add(position);
        }
    }


    /// <summary>One digest position as a position with parts and steps; null when it has no price at all.</summary>
    private static CryptoPosition? FromDigest(CryptoSymbol symbol, CryptoInterval interval, int runId, PositionDigestReader.Entry entry)
    {
        // Negative ids for the parts and steps, a thousand per position: never one of the tables
        int id = -1000 * entry.Number;
        CryptoTradeSide side = (CryptoTradeSide)entry.Side;
        bool isLong = side == CryptoTradeSide.Long;
        CryptoOrderSide entrySide = isLong ? CryptoOrderSide.Buy : CryptoOrderSide.Sell;
        CryptoOrderSide exitSide = isLong ? CryptoOrderSide.Sell : CryptoOrderSide.Buy;

        List<PositionDigestReader.Fill> fills = entry.Fills;
        decimal? entryPrice = fills.Count > 0 ? fills[0].Price : entry.SignalPrice;
        if (entryPrice is not decimal price || price <= 0)
            return null;

        // Negative ids: never one of the Position table
        CryptoPosition position = new()
        {
            Id = -entry.Number,
            EmulatorRunId = runId,
            Exchange = symbol.Exchange,
            ExchangeId = symbol.ExchangeId,
            Symbol = symbol,
            SymbolId = symbol.Id,
            Interval = interval,
            IntervalId = interval.Id,
            Side = side,
            Status = (CryptoPositionStatus)entry.Status,
            Strategy = entry.Strategy,
            CreateTime = entry.CreateTime,
            CloseTime = entry.CloseTime,
            Profit = entry.Profit ?? 0m,
            Invested = entry.Invested ?? 0m,
            PartCount = entry.PartCount,
            SignalPrice = entry.SignalPrice ?? price,
            SlPercentage = entry.SlPercentage,
            EntryPrice = price,
        };
        // With DCA's the average entry, where the break-even line belongs (the costs left out)
        if (fills.Count > 1)
        {
            decimal quantity = fills.Sum(f => f.Price > 0 ? f.Quote / f.Price : 0m);
            if (quantity > 0)
                position.BreakEvenPrice = fills.Sum(f => f.Quote) / quantity;
        }

        CryptoPositionPart Part(CryptoPartPurpose purpose, int partNumber)
        {
            id--;
            CryptoPositionPart part = new()
            {
                Id = id,
                PositionId = position.Id,
                Position = position,
                Exchange = symbol.Exchange,
                ExchangeId = symbol.ExchangeId,
                Symbol = symbol,
                SymbolId = symbol.Id,
                Interval = interval,
                IntervalId = interval.Id,
                Purpose = purpose,
                PartNumber = partNumber,
                Strategy = entry.Strategy ?? "",
                CreateTime = entry.CreateTime,
                CloseTime = entry.CloseTime,
            };
            position.PartList.Add(part.Id, part);
            return part;
        }
        void Step(CryptoPositionPart part, CryptoOrderSide orderSide, CryptoOrderStatus status, DateTime created, DateTime? closed,
            decimal orderPrice, decimal averagePrice, decimal? stopPrice = null)
        {
            id--;
            CryptoPositionStep step = new()
            {
                Id = id,
                PositionId = position.Id,
                PositionPartId = part.Id,
                Side = orderSide,
                Status = status,
                OrderType = CryptoOrderType.Limit,
                CreateTime = created,
                CloseTime = closed,
                Price = orderPrice,
                AveragePrice = averagePrice,
                StopPrice = stopPrice,
            };
            part.StepList.Add(step.Id, step);
        }

        // The entry: filled at its first fill, or (an older digest) at the signal price at the open
        CryptoPositionPart entryPart = Part(CryptoPartPurpose.Entry, 0);
        if (fills.Count > 0)
            Step(entryPart, entrySide, CryptoOrderStatus.Filled, entry.CreateTime, fills[0].FilledAt, price, price);
        else if (entry.Invested > 0)
            Step(entryPart, entrySide, CryptoOrderStatus.Filled, entry.CreateTime, entry.CreateTime, price, price);
        else
            Step(entryPart, entrySide, CryptoOrderStatus.Canceled, entry.CreateTime, entry.CloseTime, price, 0m);

        // The DCA's that filled; the moment they were placed is not kept, so from the open
        for (int i = 1; i < fills.Count; i++)
        {
            CryptoPositionPart dcaPart = Part(CryptoPartPurpose.Dca, i);
            Step(dcaPart, entrySide, CryptoOrderStatus.Filled, entry.CreateTime, fills[i].FilledAt, fills[i].Price, fills[i].Price);
        }

        // The take profit with the stop, and the price the position closed at (the marker). An older
        // digest has no take profit: the stop then comes from the stop-loss distance of the signal, and
        // the take profit price stays 0, which the chart leaves out.
        decimal? stop = entry.StopPrice;
        if (stop == null && entry.SlPercentage is decimal slPercentage && slPercentage > 0 && entry.SignalPrice is decimal signalPrice)
            stop = isLong ? signalPrice * (1m - slPercentage / 100m) : signalPrice * (1m + slPercentage / 100m);
        if (entry.Invested > 0 && (entry.TakeProfitPrice != null || stop != null || entry.ExitPrice != null))
        {
            DateTime placed = fills.Count > 0 ? fills[0].FilledAt : entry.CreateTime;
            CryptoPositionPart takeProfitPart = Part(CryptoPartPurpose.TakeProfit, 1);
            bool closed = entry.CloseTime != null && entry.ExitPrice != null;
            Step(takeProfitPart, exitSide, closed ? CryptoOrderStatus.Filled : CryptoOrderStatus.New, placed, entry.CloseTime,
                entry.TakeProfitPrice ?? 0m, entry.ExitPrice ?? 0m, stop);
        }
        return position;
    }


}
