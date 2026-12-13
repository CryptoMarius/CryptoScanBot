using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;

using Dapper;
using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Trader;

/// <summary>
/// Writes the daily history the <see cref="CryptoAssetSnapshot"/> table holds, and reads it back for
/// the dashboards.
///
/// <para>
/// The rule: one snapshot per calendar day, stamped on midnight of that day and holding the balances
/// as they were at the moment it was taken. It is taken the first time the application notices that
/// the day has no snapshot yet - so at 00:00 for a scanner that runs around the clock, and otherwise
/// at the first moment it runs that day. The emulator forces one extra at the start of a run (the
/// start capital) and one at the end, and that last one overwrites the snapshot of its own day, so
/// the final point of a run is the result of that run.
/// </para>
/// <para>
/// The clock is <see cref="GlobalData.Clock"/>, so a replay is stamped with emulator time and a run
/// produces the same dates every time it is repeated.
/// </para>
/// </summary>
public static class AssetSnapshotTools
{
    /// <summary>
    /// The extra condition on a query by EmulatorRunId (parameters @runId and @exchangeId): the live
    /// series (no run) is the series of one exchange since 31-10-2026, a run is a series on its own.
    /// </summary>
    internal const string LiveSeriesOfExchange = "and (@runId is not null or ExchangeId is @exchangeId) ";

    /// <summary>
    /// The coin the snapshots fall back on when the exchange says nothing usable about the coin it
    /// trades in. It used to be the only answer, hardcoded, which put four of the nineteen markets
    /// at a flat zero - see <see cref="ResolveReferenceCoin"/>.
    /// </summary>
    public const string FallbackReferenceCoin = "USDT";

    /// <summary>
    /// The coin every value is expressed in. Also stored per row, so old snapshots stay readable
    /// when this changes.
    /// </summary>
    public static string ReferenceCoin => ResolveReferenceCoin();

    private static readonly object captureLock = new();

    // The day of the newest snapshot within the current series, so the check that runs every minute
    // (and, in the emulator, every replayed minute) costs nothing.
    private static DateTime? lastSnapshotDay;
    private static bool lastSnapshotDayKnown;
    private static int? lastSnapshotRunId;


    /// <summary>
    /// The coin this exchange keeps its money in.
    /// <para>
    /// First choice is the main coin the api states for itself (<see cref="ExchangeOptions.DefaultQuote"/>),
    /// because that is a declaration and not a guess. It is only taken when the scanner is actually
    /// trading that quote though: Kucoin Spot states USDC while 854 of its 968 symbols are USDT and
    /// the settings only fetch USDT, so the declaration alone would value nothing at all there.
    /// </para>
    /// <para>
    /// Why it matters: every price in <see cref="ResolvePrice(Model.CryptoExchange, string)"/> comes
    /// from the pair "coin + reference coin", so a reference coin that is not traded here resolves
    /// to no pair, every price becomes zero, and with it every value. Measured 22-09-2026: with USDT
    /// hardcoded, HyperLiquid Perpetual (USDC only), Coinbase Spot (USD), Kraken Perpetual (USD) and
    /// Bitvavo Spot (EUR) wrote 1124 snapshot rows that were all worth zero, so the capital line of
    /// HyperLiquid Perpetual sat on zero for the three weeks it had been running. The cash of Okx
    /// Perpetual (USDC on a USDT market) came out of the same hole, but that one is reachable the
    /// other way around: USDCUSDT.PERP exists, so once the reference coin is a coin that IS traded
    /// here the normal pair lookup values it.
    /// </para>
    /// </summary>
    public static string ResolveReferenceCoin()
    {
        // What the exchange calls its own main coin, when the scanner is really trading it
        string? defaultQuote = ExchangeBase.ExchangeOptions.DefaultQuote;
        if (!string.IsNullOrEmpty(defaultQuote) && IsQuoteInUse(defaultQuote))
            return defaultQuote;

        // Every market that HAS a dollar tether trades in it, and the snapshots that exist were
        // written in it, so it goes before the count below - a market with a second quote coin must
        // not switch coins halfway through its own history.
        if (IsQuoteInUse(FallbackReferenceCoin))
            return FallbackReferenceCoin;

        // Whatever is left carrying the most symbols
        string? largest = null;
        int largestCount = 0;
        foreach (CryptoQuoteData quoteData in GlobalData.Settings.QuoteCoins.Values)
        {
            if (quoteData.FetchCandles && quoteData.SymbolList.Count > largestCount)
            {
                largest = quoteData.Name;
                largestCount = quoteData.SymbolList.Count;
            }
        }

        if (largest != null)
            return largest;

        // Nothing in use at all: the coin the exchange states for itself is still a better guess than
        // a dollar tether it may not even list. HyperLiquid Perpetual has no USDT pair, and USDT here
        // valued every day of emulator run 327 at zero (29-10-2026).
        if (!string.IsNullOrEmpty(defaultQuote))
            return defaultQuote;

        return FallbackReferenceCoin;
    }


    /// <summary>
    /// Whether this quote coin is one the scanner is fetching AND one that has symbols. Same test as
    /// the quote selector of the dashboard uses, so both end up on the same set of coins.
    /// </summary>
    private static bool IsQuoteInUse(string name)
    {
        return GlobalData.Settings.QuoteCoins.TryGetValue(name, out CryptoQuoteData? quoteData)
            && quoteData.FetchCandles && quoteData.SymbolList.Count > 0;
    }


    /// <summary>
    /// Forget what was captured before. The emulator calls this at the start of a run, together with
    /// the rest of the transient state, so the previous run's day does not suppress the first
    /// snapshot of this one.
    /// </summary>
    public static void Reset()
    {
        lock (captureLock)
        {
            lastSnapshotDay = null;
            lastSnapshotDayKnown = false;
            lastSnapshotRunId = null;
        }
    }


    /// <summary>
    /// Throw away the whole history of the live scanner: every snapshot and every ledger line without
    /// a run id. The emulator runs keep theirs.
    /// <para>
    /// For "Delete all positions": the capital line is the course of those positions, so once they
    /// are gone there is nothing left for it to show - a line that keeps running from three months
    /// back would be the history of trades that no longer exist. The caller takes a fresh snapshot
    /// of today afterwards, so the line starts over on the start capital that was just handed out.
    /// </para>
    /// </summary>
    public static void DeleteLiveHistory()
    {
        lock (captureLock)
        {
            try
            {
                using CryptoDatabase database = new();
                database.Open();
                using var transaction = database.BeginTransaction();

                //database.Connection.Execute("delete from AssetSnapshot where EmulatorRunId is null", transaction: transaction);
                //database.Connection.Execute("delete from AssetAdjustment where EmulatorRunId is null", transaction: transaction);
                // The history of the active exchange only (since 31-10-2026): the positions that were
                // deleted are of this exchange, the history of the others is still theirs.
                int? exchangeId = GlobalData.ActiveExchange?.Id;
                database.Connection.Execute("delete from AssetSnapshot where EmulatorRunId is null and ExchangeId is @exchangeId",
                    new { exchangeId }, transaction);
                database.Connection.Execute("delete from AssetAdjustment where EmulatorRunId is null and ExchangeId is @exchangeId",
                    new { exchangeId }, transaction);

                transaction.Commit();
            }
            catch (Exception error)
            {
                ScannerLog.Logger.Error(error, "AssetSnapshotTools.DeleteLiveHistory");
            }

            // The cached day belongs to the series that was just deleted, so CaptureIfDue must read
            // the table again (an empty one, now) instead of skipping today.
            lastSnapshotDay = null;
            lastSnapshotDayKnown = false;
            lastSnapshotRunId = null;
        }
    }


    /// <summary>
    /// Take a snapshot when the day of <see cref="GlobalData.Clock"/> has no snapshot yet. Cheap
    /// enough to call every minute: normally this is one comparison of two dates.
    /// </summary>
    public static void CaptureIfDue(Model.CryptoExchange activeExchange)
    {
        DateTime day = GlobalData.Clock.UtcNow.Date;
        int? runId = GlobalData.CurrentEmulatorRunId;

        lock (captureLock)
        {
            // A different run (or the switch between a run and the live scanner) is a different
            // series of snapshots, so the day of the previous one says nothing about this one.
            if (!lastSnapshotDayKnown || lastSnapshotRunId != runId)
            {
                lastSnapshotDay = ReadLastSnapshotDay(runId);
                lastSnapshotRunId = runId;
                lastSnapshotDayKnown = true;
            }

            if (lastSnapshotDay == day)
                return;
        }

        Capture(activeExchange, day);
    }


    /// <summary>
    /// Take a snapshot for <paramref name="day"/>, replacing the one that day already had.
    /// <para>
    /// The day is handed in instead of read from the clock because the emulator parks its clock on
    /// the END of the replay window before a run starts (see ReplayRunner), so the start capital has
    /// to be stamped with the run's own start date.
    /// </para>
    /// </summary>
    public static void Capture(Model.CryptoExchange activeExchange, DateTime day)
    {
        day = day.Date;

        try
        {
            List<CryptoAssetSnapshot> rows = BuildRows(activeExchange, day);

            lock (captureLock)
            {
                // Even without balances the day counts as done, otherwise CaptureIfDue would keep
                // trying every minute. Real trading has no balances at all - reading them from the
                // exchange is not implemented, see AssetTools.FetchAssets.
                lastSnapshotDay = day;
                lastSnapshotRunId = GlobalData.CurrentEmulatorRunId;
                lastSnapshotDayKnown = true;

                if (rows.Count == 0)
                    return;

                // An emulator run keeps its capital line in memory (RunStore, 11-12-2026)
                if (RunStore.Active && rows[0].EmulatorRunId == RunStore.RunId)
                {
                    RunStore.ReplaceSnapshotDay(day, rows);
                    return;
                }

                using CryptoDatabase database = new();
                database.Open();
                using var transaction = database.BeginTransaction();

                database.Connection.Execute(
                    "delete from AssetSnapshot where SnapshotDate = @day and EmulatorRunId is @runId " + LiveSeriesOfExchange,
                    new { day, runId = rows[0].EmulatorRunId, exchangeId = rows[0].ExchangeId }, transaction);

                foreach (CryptoAssetSnapshot row in rows)
                    database.Connection.Insert(row, transaction);

                transaction.Commit();
            }
        }
        catch (Exception error)
        {
            // A missing snapshot costs a point in a graph, it may never cost a trade
            ScannerLog.Logger.Error(error, "AssetSnapshotTools.Capture");
        }
    }


    /// <summary>
    /// The balances of right now as snapshot rows, one per coin, valued in <see cref="ReferenceCoin"/>.
    /// </summary>
    private static List<CryptoAssetSnapshot> BuildRows(Model.CryptoExchange activeExchange, DateTime day)
    {
        List<CryptoAssetSnapshot> rows = [];
        int? runId = GlobalData.CurrentEmulatorRunId;

        // Resolved once and handed down, so every row of one day is valued in the same coin even when
        // the settings change while this runs.
        string referenceCoin = ResolveReferenceCoin();

        // Collected before the semaphore is taken: this walks the positions, and the asset semaphore
        // has nothing to do with those.
        Dictionary<string, decimal> shortPerBase = CollectShortQuantities(activeExchange, referenceCoin, out Dictionary<string, decimal> priceHints);

        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            // Locked is derived from the orders that are open right now, so refresh it before reading
            // it - same reason as in AssetTools.GetAsset.
            PaperAssets.RecalculateLocked(activeExchange);

            foreach (CryptoAsset asset in activeExchange.Data.AssetList.Values)
            {
                // A row that only carries its default (since 31-10-2026) holds nothing on this day
                if (asset.Total == 0 && asset.Locked == 0 && !shortPerBase.ContainsKey(asset.Name))
                    continue;
                shortPerBase.Remove(asset.Name, out decimal shortQuantity);
                rows.Add(CreateRow(activeExchange, day, runId, referenceCoin, asset.Name,
                    asset.Total, asset.Free, asset.Locked, shortQuantity, priceHints));
            }
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }

        // What is left are shorts on a coin without a balance of its own, which is the normal case:
        // a short never touches the base asset. Booking them anyway is the whole point of
        // ShortQuantity - without these rows the sale proceeds would count as capital and the debt
        // behind them would not.
        foreach (var (name, shortQuantity) in shortPerBase)
            rows.Add(CreateRow(activeExchange, day, runId, referenceCoin, name, 0, 0, 0, shortQuantity, priceHints));

        return rows;
    }


    private static CryptoAssetSnapshot CreateRow(Model.CryptoExchange activeExchange, DateTime day, int? runId,
        string referenceCoin, string name, decimal total, decimal free, decimal locked, decimal shortQuantity,
        Dictionary<string, decimal> priceHints)
    {
        decimal price = ResolvePrice(activeExchange, name, referenceCoin, priceHints);
        return new CryptoAssetSnapshot
        {
            EmulatorRunId = runId,
            ExchangeId = activeExchange.Id,
            SnapshotDate = day,
            Name = name,
            Total = total,
            Free = free,
            Locked = locked,
            ShortQuantity = shortQuantity,
            ReferenceCoin = referenceCoin,
            Price = price,
            Value = (total - shortQuantity) * price,
        };
    }


    /// <summary>
    /// The base quantity every coin still owes on open short positions, plus the last price of the
    /// symbols those positions are on (<paramref name="priceHints"/>) - the price of a coin that is
    /// actually being traded is best taken from the symbol that is trading it.
    /// </summary>
    private static Dictionary<string, decimal> CollectShortQuantities(Model.CryptoExchange activeExchange,
        string referenceCoin, out Dictionary<string, decimal> priceHints)
    {
        Dictionary<string, decimal> shortPerBase = [];
        priceHints = [];

        foreach (CryptoPosition position in activeExchange.Data.PositionList.Values)
        {
            CryptoSymbol symbol = position.Symbol;
            if (symbol.LastPrice.HasValue && symbol.Quote == referenceCoin)
                priceHints[symbol.Base] = symbol.LastPrice.Value;

            // Ready means the position is closed and bought back, so nothing is owed any more.
            if (position.Side != CryptoTradeSide.Short || position.Status.IsReady())
                continue;

            // Quantity is what was sold minus what was bought back again, so exactly the debt
            // (see TradeTools.CalculateProfitAndBreakEvenPrice).
            if (position.Quantity <= 0)
                continue;

            shortPerBase[symbol.Base] = shortPerBase.TryGetValue(symbol.Base, out decimal current)
                ? current + position.Quantity
                : position.Quantity;
        }

        return shortPerBase;
    }


    /// <summary>
    /// What one coin of <paramref name="name"/> is worth in <see cref="ReferenceCoin"/>. Zero when
    /// there is no pair to read a price from - the row is written anyway, it just does not count
    /// towards the total of that day.
    /// </summary>
    public static decimal ResolvePrice(Model.CryptoExchange activeExchange, string name)
    {
        return ResolvePrice(activeExchange, name, ResolveReferenceCoin());
    }


    /// <summary>
    /// Same, with the reference coin already resolved by the caller.
    /// </summary>
    public static decimal ResolvePrice(Model.CryptoExchange activeExchange, string name, string referenceCoin)
    {
        if (name == referenceCoin)
            return 1m;

        if (activeExchange.TryGetSymbolByPair(name + referenceCoin, out CryptoSymbol? symbol) && symbol.LastPrice.HasValue)
            return symbol.LastPrice.Value;

        return 0m;
    }


    /// <summary>
    /// Same, but the price of a coin that is being traded right now is taken from the symbol trading
    /// it - during a replay only the symbols of the run have a price at all.
    /// </summary>
    private static decimal ResolvePrice(Model.CryptoExchange activeExchange, string name, string referenceCoin,
        Dictionary<string, decimal> priceHints)
    {
        if (name != referenceCoin && priceHints.TryGetValue(name, out decimal hinted))
            return hinted;

        return ResolvePrice(activeExchange, name, referenceCoin);
    }


    /// <summary>
    /// The day of the newest snapshot of one series, or null when the series is still empty.
    /// </summary>
    private static DateTime? ReadLastSnapshotDay(int? runId)
    {
        if (RunStore.HoldsRun(runId))
        {
            List<CryptoAssetSnapshot> rows = RunStore.SnapshotsOf(runId!.Value);
            return rows.Count == 0 ? null : rows.Max(r => r.SnapshotDate);
        }

        try
        {
            using CryptoDatabase database = new();
            database.Open();
            return database.Connection.ExecuteScalar<DateTime?>(
                "select max(SnapshotDate) from AssetSnapshot where EmulatorRunId is @runId " + LiveSeriesOfExchange,
                new { runId, exchangeId = GlobalData.ActiveExchange?.Id });
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "AssetSnapshotTools.ReadLastSnapshotDay");
            return null;
        }
    }


    /// <summary>
    /// One day of capital: the date and the total of every coin, in <see cref="ReferenceCoin"/>.
    /// </summary>
    public class AssetSnapshotDay
    {
        public DateTime Date { get; set; }

        /// <summary>What was in the account on this day.</summary>
        public decimal Value { get; set; }

        /// <summary>
        /// Everything booked in or out by hand since the first day of the series, up to and including
        /// this one - deposits positive, withdrawals and deleted coins negative. Measured from the
        /// first day on purpose: whatever happened before the series started is part of its starting
        /// point, not of its course.
        /// </summary>
        public decimal Adjustment { get; set; }

        /// <summary>
        /// Where the capital would have been without those bookings, so the part that was really
        /// traded. Equal to <see cref="Value"/> until the first correction.
        /// </summary>
        public decimal ValueWithoutAdjustments => Value - Adjustment;

        /// <summary>
        /// The capital of right now instead of a stored snapshot (see LoadDailyTotalsWithNow); its
        /// <see cref="Date"/> carries the time as well.
        /// </summary>
        public bool IsNow { get; set; }
    }


    /// <summary>
    /// Adds up the manual bookings per day and puts the running total on every snapshot day, measured
    /// from the first day of the series.
    /// <para>
    /// Both lists are in date order. A booking made on a day WITHOUT a snapshot (the scanner was not
    /// running) counts towards the first snapshot day that follows it, and a booking made before the
    /// series starts lands entirely in the starting point and cancels itself out.
    /// </para>
    /// </summary>
    internal static void ApplyAdjustments(List<AssetSnapshotDay> days, List<AssetAdjustmentTools.AdjustmentDay> adjustments)
    {
        if (days.Count == 0)
            return;

        decimal running = 0;
        decimal atFirstDay = 0;
        int index = 0;

        for (int i = 0; i < days.Count; i++)
        {
            while (index < adjustments.Count && adjustments[index].Date.Date <= days[i].Date.Date)
            {
                running += adjustments[index].Value;
                index++;
            }

            if (i == 0)
                atFirstDay = running;
            days[i].Adjustment = running - atFirstDay;
        }
    }


    /// <summary>
    /// What the whole account is worth right now, in <paramref name="coin"/>: every balance plus the
    /// coins of open positions at the current price, minus what open shorts still owe - the same sum
    /// as a snapshot and as the last point of the capital line. Null when it cannot be valued
    /// (no balances, or no price to convert into <paramref name="coin"/>).
    /// <para>
    /// The base for an entry percentage (CryptoQuoteData.EntryPercentage): the stake grows and shrinks
    /// with the account. The quote balance alone was the base until 20-10-2026, and that is the cash
    /// that is NOT in a position, so it shrank exactly when many positions were open.
    /// </para>
    /// </summary>
    public static decimal? AccountValue(Model.CryptoExchange activeExchange, string coin)
    {
        List<CryptoAssetSnapshot> rows = BuildRows(activeExchange, GlobalData.Clock.UtcNow.Date);
        if (rows.Count == 0)
            return null;

        decimal total = rows.Sum(r => r.Value);
        string referenceCoin = rows[0].ReferenceCoin;
        if (coin == referenceCoin)
            return total;

        decimal price = ResolvePrice(activeExchange, coin, referenceCoin);
        if (price <= 0)
            return null;
        return total / price;
    }


    /// <summary>
    /// The capital per day of the live scanner, with the capital of right now as the last point.
    /// <para>
    /// A snapshot is taken at the start of a day, so without this the line ends on 00:00 of today
    /// and lags the "virtual profit" above it by up to a day. On 20-10-2026 it read 100.061,90 while
    /// the account stood at about 100.092: a position closed after midnight and the open ones had
    /// recovered. The extra point is calculated exactly like a snapshot but not written away.
    /// </para>
    /// </summary>
    public static List<AssetSnapshotDay> LoadDailyTotalsWithNow(Model.CryptoExchange? activeExchange)
    {
        List<AssetSnapshotDay> days = LoadDailyTotals(null);

        // Only for the live series, and only once it has a starting point to be compared with
        if (activeExchange == null || GlobalData.CurrentEmulatorRunId != null || days.Count == 0)
            return days;

        try
        {
            DateTime now = GlobalData.Clock.UtcNow;
            List<CryptoAssetSnapshot> rows = BuildRows(activeExchange, now.Date);
            if (rows.Count == 0)
                return days;

            days.Add(new AssetSnapshotDay { Date = now, Value = rows.Sum(r => r.Value), IsNow = true });
            ApplyAdjustments(days, AssetAdjustmentTools.LoadDailyTotals(null));
        }
        catch (Exception error)
        {
            // The stored days are still worth showing without the live point
            ScannerLog.Logger.Error(error, "AssetSnapshotTools.LoadDailyTotalsWithNow");
            days.RemoveAll(d => d.IsNow);
        }

        return days;
    }


    /// <summary>
    /// The capital per day of one series - the live scanner (<paramref name="emulatorRunId"/> null)
    /// or one emulator run - in date order.
    /// </summary>
    public static List<AssetSnapshotDay> LoadDailyTotals(int? emulatorRunId)
    {
        // The run the emulator holds in memory (RunStore, 11-12-2026)
        if (RunStore.HoldsRun(emulatorRunId))
            return DailyTotals(RunStore.SnapshotsOf(emulatorRunId!.Value), RunStore.AdjustmentsOf(emulatorRunId!.Value));

        try
        {
            using CryptoDatabase database = new();
            database.Open();

            // Value is stored as TEXT (like every other decimal in this database), so it has to be
            // CAST before it can be summed.
            // The live series starts on the day of the last "start over": everything before it is the
            // course of an account that was thrown away. Left in, the line fell in one straight
            // stroke from 18.790 to 4.000 (Bitvavo Spot, reset on 24-10-2026) and squashed the weeks
            // after it flat. The reset takes a fresh snapshot of its own day (PaperAssetsEditor.Reset),
            // so that day already starts on the new capital, and the bookings of the reset itself fall
            // into the starting point (see ApplyAdjustments). Not for an emulator run: its reset is
            // its start, and is stamped while the clock is parked on the end of the replay window.
            List<AssetSnapshotDay> days = [.. database.Connection.Query<AssetSnapshotDay>(
                "select SnapshotDate as Date, sum(cast(Value as REAL)) as Value " +
                "from AssetSnapshot where EmulatorRunId is @runId " + LiveSeriesOfExchange +
                "and (@runId is not null or SnapshotDate >= coalesce((select date(max(EventTime)) from AssetAdjustment " +
                "where EmulatorRunId is null and ExchangeId is @exchangeId and Reason = @reset), '')) " +
                "group by SnapshotDate order by SnapshotDate",
                new { runId = emulatorRunId, exchangeId = GlobalData.ActiveExchange?.Id, reset = (int)CryptoAssetAdjustmentReason.Reset })];

            ApplyAdjustments(days, AssetAdjustmentTools.LoadDailyTotals(emulatorRunId));
            return days;
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "AssetSnapshotTools.LoadDailyTotals");
            return [];
        }
    }


    /// <summary>
    /// The capital per day from the snapshot rows and the manual bookings of one run, in date order:
    /// what <see cref="LoadDailyTotals"/> reads from the tables, for a run kept in memory.
    /// </summary>
    public static List<AssetSnapshotDay> DailyTotals(IEnumerable<CryptoAssetSnapshot> snapshots, IEnumerable<CryptoAssetAdjustment> adjustments)
    {
        List<AssetSnapshotDay> days = [.. snapshots
            .GroupBy(s => s.SnapshotDate)
            .OrderBy(g => g.Key)
            .Select(g => new AssetSnapshotDay { Date = g.Key, Value = g.Sum(s => s.Value) })];

        // date() strips the time, because the capital line only knows days
        List<AssetAdjustmentTools.AdjustmentDay> bookings = [.. adjustments
            .GroupBy(a => a.EventTime.Date)
            .OrderBy(g => g.Key)
            .Select(g => new AssetAdjustmentTools.AdjustmentDay { Date = g.Key, Value = g.Sum(a => a.Value) })];

        ApplyAdjustments(days, bookings);
        return days;
    }
}
