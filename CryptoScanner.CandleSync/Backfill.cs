using System.Diagnostics;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CandleSync;

/// <summary>
/// --backfill: the older history of the symbols the emulator database already holds, once.
/// <code>
/// CryptoScanBot.CandleSync.exe --exchange "Binance Spot" --candles E:\CryptoScanBot\Data\Emulator
///                              --from 2026-01-01 --backfill 2025-01-01
/// </code>
/// The regular sync only ever moves forward: it starts per symbol at the week it derived up to the
/// previous time (CandleSyncState), so an earlier --from alone fetches nothing older. It would only make
/// the check see the whole extra stretch as a hole. This run fetches that stretch on its own:
/// <list type="number">
/// <item>Per symbol the 1m from the backfill day (and the day of warmup before it) up to the end of the
/// week --from lies in, plus the warmup of every higher interval before it - the same fetch a symbol
/// without an earlier sync gets, only with the backfill day as its start. Binance takes the bulk from
/// its download archive.</item>
/// <item>Every higher interval is derived from 1m over that window, the week of --from included, so
/// the seam between the old and the new history is derived from whole 1m.</item>
/// <item>The funding settlements of the window, on an exchange that has them.</item>
/// <item>Done per symbol in CandleBackfillState, so an interrupted run carries on with the next symbol
/// and a symbol that was listed after --from is not asked again.</item>
/// </list>
/// After this, --from of the regular sync can move to the backfill day: the history is there, and the
/// check of the nightly run covers it from then on.
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// Per symbol the earliest day the backfill reached (in minutes, like Candle.OpenTime). Its own table:
    /// CandleSyncState is shared with altrady_candles.py and keeps the pointers of the regular sync.
    /// </summary>
    private const string BackfillStateTable =
        "CREATE TABLE IF NOT EXISTS CandleBackfillState (SymbolId INTEGER PRIMARY KEY, BackfilledFrom INTEGER)";


    private static async Task<int> BackfillAsync(string exchangeName, List<CryptoSymbol> symbols, DateTime fromDate, DateTime backfillDate,
        Stopwatch watch, CancellationToken cancellationToken)
    {
        // The window ends at the end of the week --from lies in: the largest interval needs its whole
        // week of 1m, and the regular sync derived that week from the 1m it had then, which started a
        // day before --from
        CryptoInterval largest = GlobalData.IntervalList[^1];
        CandleTime seamWeek = IntervalTools.StartOfIntervalCandle(CandleTime.AlignFromDateTime(fromDate, 1), largest.Duration);
        DateTime windowEnd = (seamWeek + largest.Duration).ToDateTime();
        uint backfillMinutes = CandleTime.AlignFromDateTime(backfillDate, 1).Minutes;
        uint fromMinutes = CandleTime.AlignFromDateTime(fromDate, 1).Minutes;

        using var countDb = new CandleDatabase(GlobalData.ActiveExchange!);
        countDb.Open();
        SqliteConnection connection = countDb.Connection;
        _countConnection = connection;
        using (var create = connection.CreateCommand())
        {
            create.CommandText = BackfillStateTable;
            create.ExecuteNonQuery();
        }

        // Which symbols still need it: not done before, and not already holding 1m from the backfill day
        // on. A symbol whose first 1m lies after --from was listed later (the regular sync fetched it from
        // --from on and got its first candle): there is nothing older, so it is marked done unasked.
        List<CryptoSymbol> todo = [];
        int done = 0;
        int listedLater = 0;
        foreach (CryptoSymbol symbol in symbols)
        {
            long? backfilledFrom = Scalar(connection, "SELECT b.BackfilledFrom FROM CandleBackfillState b " +
                "JOIN Symbol s ON s.SymbolId = b.SymbolId WHERE s.ExchangeName = $Key", symbol.ExchangeName);
            if (backfilledFrom.HasValue && backfilledFrom.Value <= backfillMinutes)
            {
                done++;
                continue;
            }

            long? first1m = Scalar(connection, "SELECT MIN(c.OpenTime) FROM Candle c JOIN Symbol s ON s.SymbolId = c.SymbolId " +
                $"WHERE s.ExchangeName = $Key AND c.IntervalId = {GlobalData.IntervalList[0].Id}", symbol.ExchangeName);
            if (first1m.HasValue && first1m.Value <= backfillMinutes)
            {
                WriteBackfillState(connection, symbol, backfillMinutes);
                done++;
                continue;
            }
            if (first1m.HasValue && first1m.Value > fromMinutes + 1440)
            {
                WriteBackfillState(connection, symbol, backfillMinutes);
                listedLater++;
                continue;
            }
            todo.Add(symbol);
        }

        WriteLine($"Backfill {backfillDate:yyyy-MM-dd}..{windowEnd:yyyy-MM-dd HH:mm}: {todo.Count} symbol(s) to do, {done} done before, " +
            $"{listedLater} listed after {fromDate:yyyy-MM-dd} (nothing older to fetch)");
        if (todo.Count == 0)
            return 0;

        // From scratch, as for a symbol without an earlier sync: every pointer empty, so the fetch starts
        // at the backfill day (1m) and at the warmup before it (the higher intervals). What the database
        // already holds in the window is read, not asked again.
        foreach (CryptoSymbol symbol in todo)
        {
            foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
                symbolInterval.LastCandleSynchronized = null;
        }

        int complete = 0;
        int notAnswered = 0;
        long missingTotal = 0;
        CandleTime backfillStart = new(backfillMinutes);
        CandleFetchResult result = await EmulatorCandleSync.FetchCandlesForSymbolsAsync(
            todo.Select(s => s.Name).ToList(), backfillDate, windowEnd, false, Status, cancellationToken,
            oneMinuteOnly: true, symbolSaved: symbol =>
            {
                // Done only when the exchange answered the whole window of 1m. A fetch that stopped on a
                // failed page saves what it got, and the check below would not notice: it measures from
                // the first 1m in the window, so a symbol that got nothing still looks complete. The asked
                // periods survive the save (ClearCandles leaves them), and a symbol listed in the window
                // counts as asked up to the end, so it is done as well.
                if (!symbol.GetSymbolInterval(GlobalData.IntervalList[0].IntervalPeriod).HistoryWasAsked(backfillStart, seamWeek))
                {
                    notAnswered++;
                    WriteLine($"    {symbol.Name}: the exchange did not answer the whole window, asked again the next run");
                    return;
                }
                WriteBackfillState(connection, symbol, backfillMinutes);
                SymbolCheck check = SyncCheck.Check(connection, symbol, backfillDate, windowEnd, false);
                if (check.Error != null)
                    WriteLine($"    {symbol.Name}: {check.Error}");
                else if (check.Missing > 0)
                {
                    missingTotal += check.Missing;
                    WriteLine($"    {symbol.Name}: 1m from {check.First1m:yyyy-MM-dd HH:mm}, {check.Missing:N0} candle(s) missing in the window " +
                        "(the regular sync repairs them once --from has moved)");
                }
                else
                    complete++;
            });

        // The funding settlements of the window. The fetch itself only asks what comes after the newest
        // stored settlement, which lies in the present.
        int fundingSymbols = 0;
        int fundingCount = 0;
        IFunding? funding = GlobalData.ActiveExchange!.GetApiInstance().Funding;
        if (funding != null && result.Error == null)
        {
            CandleDatabase.EnsureFundingTable(connection);
            foreach (CryptoSymbol symbol in todo)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                Status($"Backfill funding {symbol.Name} ({fundingSymbols + 1}/{todo.Count})…");
                try
                {
                    long? firstMs = Scalar(connection, "SELECT MIN(f.FundingTime) FROM Funding f JOIN Symbol s ON s.SymbolId = f.SymbolId " +
                        "WHERE s.ExchangeName = $Key", symbol.ExchangeName);
                    DateTime until = firstMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(firstMs.Value).UtcDateTime : windowEnd;
                    DateTime from = backfillDate.AddDays(-1);
                    if (until > from)
                    {
                        List<CryptoFundingRate> rates = await funding.GetFundingRatesAsync(symbol, from, until, cancellationToken);
                        CandleDatabase.SaveFunding(connection, symbol, rates);
                        fundingCount += rates.Count;
                    }
                }
                catch (Exception ex)
                {
                    WriteLine($"    {symbol.Name}: funding FAILED ({ex.Message})");
                }
                fundingSymbols++;
            }
        }
        _countConnection = null;

        string elapsed = watch.Elapsed.ToString(@"hh\:mm\:ss");
        if (result.Error != null)
        {
            WriteLine($"Backfill FAILED after {elapsed}: {result.Error}");
            return 1;
        }
        WriteLine($"Backfill of {exchangeName} {(result.Cancelled ? "stopped" : "done")}: {result.Done}/{result.Total} symbol(s) in {elapsed}, " +
            $"{complete} complete in the window, {result.Done - complete - notAnswered} with missing candles ({missingTotal:N0}), " +
            $"{notAnswered} not answered (asked again the next run)" +
            (funding != null ? $", {fundingCount:N0} funding settlement(s) for {fundingSymbols} symbol(s)" : ""));
        if (!result.Cancelled && notAnswered == 0)
            WriteLine($"The history from {backfillDate:yyyy-MM-dd} is there: --from of the regular sync of {exchangeName} can move to {backfillDate:yyyy-MM-dd}");
        return 0;
    }


    private static void WriteBackfillState(SqliteConnection connection, CryptoSymbol symbol, uint backfilledFrom)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO CandleBackfillState (SymbolId, BackfilledFrom) " +
            "SELECT SymbolId, $From FROM Symbol WHERE ExchangeName = $Key " +
            "ON CONFLICT(SymbolId) DO UPDATE SET BackfilledFrom = excluded.BackfilledFrom";
        cmd.Parameters.AddWithValue("$From", (long)backfilledFrom);
        cmd.Parameters.AddWithValue("$Key", symbol.ExchangeName);
        cmd.ExecuteNonQuery();
    }
}
