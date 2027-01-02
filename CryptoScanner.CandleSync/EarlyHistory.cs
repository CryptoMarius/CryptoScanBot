using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CandleSync;

/// <summary>
/// The history between --from and the first 1m candle a symbol has, for the symbols that traded in it.
/// <para>
/// The regular sync moves forward from what is there, and its check measures from the first 1m candle on,
/// so a series that simply starts late passed for complete (found 01-01-2027: 1146 of the 1186 Mexc Spot
/// coins and 1004 of the 1098 Mexc Perpetual coins have no 1m before the end of September, seven Bybit
/// Perpetual coins miss months that Bybit still serves). Per symbol, once:
/// </para>
/// <list type="number">
/// <item>One request for the daily candles of that stretch. Without volume the symbol was listed later and
/// there is nothing to fetch.</item>
/// <item>When the exchange still serves 1m of it, that is fetched, with the routine of the regular sync.</item>
/// <item>Otherwise (Mexc keeps about 30 days of 1m, Kraken Spot and HyperLiquid less, see
/// <see cref="Retention"/>) the lowest interval it does serve is fetched and the higher ones are derived
/// from that, so an emulator on a base interval of 5m can replay the symbol. What lies before the reach of
/// that interval comes from the next one the exchange serves.</item>
/// </list>
/// <para>
/// Done per symbol in EarlyHistoryState, together with the first 1m candle it was done for. An exchange that
/// did not answer the whole stretch is asked again the next run. The report shows which symbols start late.
/// </para>
/// </summary>
internal static class EarlyHistory
{
    /// <summary>
    /// Per symbol the first 1m candle it was done for, the first day it traded since --from (null: not
    /// before that candle), and the lowest interval that was fetched instead of 1m with its first candle.
    /// Times in minutes, like Candle.OpenTime.
    /// </summary>
    private const string StateTable =
        "CREATE TABLE IF NOT EXISTS EarlyHistoryState (SymbolId INTEGER PRIMARY KEY, First1m INTEGER, FirstTraded INTEGER, " +
        "LowestInterval TEXT, LowestFrom INTEGER)";

    /// <summary>Symbols fetched at the same time; every request still waits for the rate limit of its exchange</summary>
    private const int Parallel = 4;

    /// <summary>
    /// At most this many symbols are fetched during a regular sync, the rest the next run; a first fill of a
    /// whole exchange (hours) goes with --early-history only, which has no limit.
    /// </summary>
    public const int NightlyLimit = 50;

    public static Action<string> Status { get; set; } = _ => { };


    private sealed class Work
    {
        public required CryptoSymbol Symbol;
        public long SymbolId;
        public CandleTime First1m;
        public CandleTime FirstTraded;
    }


    public static void EnsureTable(SqliteConnection connection)
    {
        using var create = connection.CreateCommand();
        create.CommandText = StateTable;
        create.ExecuteNonQuery();
    }


    private static CandleTime AlignUp(CandleTime time, uint duration)
    {
        CandleTime start = IntervalTools.StartOfIntervalCandle(time, duration);
        return start < time ? start + duration : start;
    }


    /// <summary>Returns the line for the log, or null when there was nothing to do</summary>
    public static async Task<string?> RunAsync(SqliteConnection connection, List<CryptoSymbol> symbols, DateTime fromDate, int limit,
        CancellationToken cancellationToken)
    {
        EnsureTable(connection);
        CandleTime from = CandleTime.AlignFromDateTime(fromDate, 1);

        // Which symbols start late and were not looked at for that first candle before
        List<Work> late = [];
        foreach (CryptoSymbol symbol in symbols)
        {
            long? symbolId = Scalar(connection, "SELECT SymbolId FROM Symbol WHERE ExchangeName = $Key", ("$Key", symbol.ExchangeName));
            if (symbolId == null)
                continue;
            long? first1m = First1m(connection, symbolId.Value, from);
            if (first1m == null || first1m.Value < from.Minutes + 1440)
                continue;
            long? doneFor = Scalar(connection, "SELECT First1m FROM EarlyHistoryState WHERE SymbolId = $Id", ("$Id", symbolId.Value));
            if (doneFor == first1m)
                continue;
            late.Add(new Work { Symbol = symbol, SymbolId = symbolId.Value, First1m = new CandleTime((uint)first1m.Value) });
        }
        if (late.Count == 0)
            return null;

        // Did it trade before that first candle
        List<Work> todo = [];
        int listedLater = 0, failed = 0, number = 0;
        await ForEachAsync(late, async work =>
        {
            Status($"Early history: {work.Symbol.Name} ({Interlocked.Increment(ref number)}/{late.Count}), did it trade before its first 1m…");
            (bool answered, CandleTime? traded) = await FirstTradedAsync(work, from);
            lock (todo)
            {
                if (!answered)
                    failed++;
                else if (traded == null)
                {
                    listedLater++;
                    WriteState(connection, work, work.First1m, null, null, null);
                }
                else
                {
                    work.FirstTraded = traded.Value;
                    todo.Add(work);
                }
            }
        }, cancellationToken);

        int postponed = Math.Max(0, todo.Count - limit);
        todo = todo.OrderBy(w => w.Symbol.Name).Take(limit).ToList();

        // Still served as 1m: one by one, with the routine of the regular sync
        int oneMinute = 0, higher = 0;
        List<Work> withoutOneMinute = [];
        foreach (Work work in todo)
        {
            CandleTime? oldest = Retention.Oldest1m(work.Symbol);
            if (oldest.HasValue && oldest.Value + 1440 > work.First1m)
            {
                withoutOneMinute.Add(work);
                continue;
            }
            if (cancellationToken.IsCancellationRequested)
                break;
            if (await FetchOneMinuteAsync(connection, work, from, cancellationToken))
                oneMinute++;
            else
                failed++;
        }

        // No longer served as 1m: the lowest interval that is
        number = 0;
        await ForEachAsync(withoutOneMinute, async work =>
        {
            int current = Interlocked.Increment(ref number);
            Status($"Early history: {work.Symbol.Name} ({current}/{withoutOneMinute.Count})…");
            bool done = await FetchHigherAsync(connection, work, from);
            lock (todo)
            {
                if (done)
                    higher++;
                else
                    failed++;
            }
            if (current % 50 == 0)
                GlobalData.AddTextToLogTab($"CandleSync: early history {current}/{withoutOneMinute.Count}, {higher} done, {failed} failed");
        }, cancellationToken);

        return $"Early history: {late.Count} symbol(s) with a first 1m candle after {fromDate:yyyy-MM-dd} looked at, {listedLater} had not traded before it; " +
            $"1m fetched for {oneMinute}, a higher interval instead of 1m for {higher}" +
            (failed > 0 ? $", {failed} not answered (asked again the next run)" : "") +
            (postponed > 0 ? $", {postponed} left for the next run" : "") +
            (cancellationToken.IsCancellationRequested ? " (stopped)" : "");
    }


    private static async Task ForEachAsync(List<Work> list, Func<Work, Task> action, CancellationToken cancellationToken)
    {
        // Task.Run per worker: part of the exchange code waits synchronously for its rate limit
        Queue<Work> queue = new(list);
        await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Work? work;
                lock (queue)
                {
                    if (!queue.TryDequeue(out work))
                        return;
                }
                try
                {
                    await action(work);
                }
                catch (Exception ex)
                {
                    GlobalData.AddTextToLogTab($"CandleSync: early history {work.Symbol.Name} FAILED ({ex.Message})");
                }
                finally
                {
                    work.Symbol.ClearCandles();
                }
            }
        }, CancellationToken.None)));
    }


    /// <summary>The first day with volume that ends before the first 1m candle; answered is false when the exchange did not</summary>
    private static async Task<(bool answered, CandleTime? traded)> FirstTradedAsync(Work work, CandleTime from)
    {
        CryptoInterval interval1d = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1d];
        if (!work.Symbol.Exchange.IsIntervalSupported(interval1d.IntervalPeriod))
            return (false, null);
        work.Symbol.ClearCandles();
        CandleTime start = IntervalTools.StartOfIntervalCandle(from, interval1d.Duration);
        CandleTime end = IntervalTools.StartOfIntervalCandle(work.First1m, interval1d.Duration);
        if (end <= start)
            return (true, null);

        var (_, _, askedUpTo) = await work.Symbol.Exchange.GetApiInstance().Candle.FetchFrom(work.Symbol, interval1d, start, end);
        foreach (CryptoCandle candle in work.Symbol.GetSymbolInterval(interval1d.IntervalPeriod).CandleList.Values)
        {
            if (candle.OpenTime >= start && candle.OpenTime < end && candle.Volume > 0)
                return (true, candle.OpenTime);
        }
        return (askedUpTo + interval1d.Duration > end, null);
    }


    private static async Task<bool> FetchOneMinuteAsync(SqliteConnection connection, Work work, CandleTime from, CancellationToken cancellationToken)
    {
        CryptoInterval largest = GlobalData.IntervalList[^1];
        CandleTime start = work.FirstTraded > from ? work.FirstTraded : from;
        CandleTime until = IntervalTools.StartOfIntervalCandle(work.First1m, largest.Duration) + largest.Duration;
        CandleTime now = CandleTime.AlignFromDateTime(DateTime.UtcNow, 1);
        if (until > now)
            until = now;

        work.Symbol.ClearCandles();
        foreach (CryptoSymbolInterval symbolInterval in work.Symbol.Data.SymbolIntervalList)
            symbolInterval.LastCandleSynchronized = null;
        bool saved = false;
        CandleFetchResult result = await EmulatorCandleSync.FetchCandlesForSymbolsAsync([work.Symbol.Name], start.ToDateTime(), until.ToDateTime(),
            false, Status, cancellationToken, oneMinuteOnly: true, symbolSaved: _ => saved = true);
        if (!saved || result.Error != null)
            return false;
        // Only done when the exchange answered the whole stretch of 1m (see BackfillAsync)
        if (!work.Symbol.GetSymbolInterval(GlobalData.IntervalList[0].IntervalPeriod).HistoryWasAsked(start, work.First1m))
            return false;
        long first = First1m(connection, work.SymbolId, from) ?? work.First1m.Minutes;
        WriteState(connection, work, new CandleTime((uint)first), work.FirstTraded, null, null);
        return true;
    }


    private static async Task<bool> FetchHigherAsync(SqliteConnection connection, Work work, CandleTime from)
    {
        CryptoSymbol symbol = work.Symbol;
        CryptoInterval interval1m = GlobalData.IntervalList[0];
        CryptoInterval largest = GlobalData.IntervalList[^1];
        // From a few days before --from, whole weeks: the higher intervals were filled flat from the last
        // candle before --from on. Up to the end of the week of the first 1m candle, so the last candle of
        // every interval that starts before that candle is whole.
        CandleTime start = IntervalTools.StartOfIntervalCandle(from - 7 * 1440, largest.Duration);
        if (work.FirstTraded > from)
            start = IntervalTools.StartOfIntervalCandle(work.FirstTraded, largest.Duration);
        CandleTime until = IntervalTools.StartOfIntervalCandle(work.First1m, largest.Duration) + largest.Duration;
        CandleTime now = CandleTime.AlignFromDateTime(DateTime.UtcNow, 1);
        var candleApi = symbol.Exchange.GetApiInstance().Candle;

        // What the fetch and the derivation do to these pointers must not reach the database
        List<(CryptoSymbolInterval Interval, CandleTime? Pointer)> pointers =
            symbol.Data.SymbolIntervalList.Select(i => (i, i.LastCandleSynchronized)).ToList();
        try
        {
            symbol.ClearCandles();
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                if (interval.IntervalPeriod == interval1m.IntervalPeriod)
                    continue;
                CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
                CandleTime end = until;
                CandleTime lastComplete = IntervalTools.StartOfIntervalCandle(now, interval.Duration);
                if (end > lastComplete)
                    end = lastComplete;

                symbolInterval.LastCandleSynchronized = null;
                if (interval.ConstructFrom != null && interval.ConstructFrom.IntervalPeriod != interval1m.IntervalPeriod)
                    CandleTools.BulkCalculateCandles(symbol, interval.ConstructFrom, interval, end);

                if (!symbol.Exchange.IsIntervalSupported(interval.IntervalPeriod))
                    continue;
                CandleTime askFrom = start;
                CandleTime? oldest = candleApi.OldestAvailable(interval);
                if (oldest.HasValue && oldest.Value > askFrom)
                    askFrom = AlignUp(oldest.Value, interval.Duration);
                CandleTime askUntil = symbolInterval.CandleList.TryGetFirstKey(out CandleTime derivedFrom) ? derivedFrom : end;
                // Nothing of it before the first 1m candle
                if (askFrom >= askUntil || askFrom >= work.First1m)
                    continue;

                var (_, _, askedUpTo) = await candleApi.FetchFrom(symbol, interval, askFrom, askUntil);
                if (askedUpTo + interval.Duration <= askUntil)
                {
                    GlobalData.AddTextToLogTab($"CandleSync: early history {symbol.Name} {interval.Name} stopped at {askedUpTo.ToDateTime():yyyy-MM-dd HH:mm}, asked again the next run");
                    return false;
                }
                // The exchange answered this whole stretch: a candle it did not send had no trade
                symbolInterval.LastCandleSynchronized = askUntil;
                CandleTools.BulkAddMissingCandles(symbol, interval);
            }

            string? lowest = null;
            CandleTime? lowestFrom = null;
            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                CryptoCandleList candles = symbol.GetSymbolInterval(interval.IntervalPeriod).CandleList;
                // From the first candle that lies completely inside the 1m on, the 1m stays the source
                CandleTime keepFrom = AlignUp(work.First1m, interval.Duration);
                foreach (CandleTime time in candles.Keys.Where(time => time >= keepFrom).ToList())
                    candles.Remove(time);
                if (lowest == null && candles.TryGetFirstKey(out CandleTime first))
                {
                    lowest = interval.Name;
                    lowestFrom = first;
                }
            }

            foreach (var (interval, pointer) in pointers)
                interval.LastCandleSynchronized = pointer;
            lock (connection)
            {
                RemoveFalseFlat(connection, work);
                CandleDatabase.SaveCandlesForSymbol(connection, symbol);
                WriteState(connection, work, work.First1m, work.FirstTraded, lowest, lowestFrom);
            }
            return true;
        }
        finally
        {
            foreach (var (interval, pointer) in pointers)
                interval.LastCandleSynchronized = pointer;
            symbol.ClearCandles();
        }
    }


    /// <summary>
    /// The flat rows (IsFilled, no volume) of the stretch that was just fetched: the ones an earlier sync
    /// filled over a period without 1m. What the exchange really has no candle for is in memory, flat as well.
    /// </summary>
    private static void RemoveFalseFlat(SqliteConnection connection, Work work)
    {
        foreach (CryptoSymbolInterval symbolInterval in work.Symbol.Data.SymbolIntervalList)
        {
            if (!symbolInterval.CandleList.TryGetFirstKey(out CandleTime first))
                continue;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime >= $From AND OpenTime < $To " +
                "AND (Ticks & 128) <> 0 AND Volume = 0";
            cmd.Parameters.AddWithValue("$Id", work.SymbolId);
            cmd.Parameters.AddWithValue("$Interval", symbolInterval.Interval.Id);
            cmd.Parameters.AddWithValue("$From", (long)first.Minutes);
            cmd.Parameters.AddWithValue("$To", (long)AlignUp(work.First1m, symbolInterval.Interval.Duration).Minutes);
            cmd.ExecuteNonQuery();
        }
    }


    private static long? First1m(SqliteConnection connection, long symbolId, CandleTime from)
        => Scalar(connection, "SELECT MIN(OpenTime) FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime >= $From",
            ("$Id", symbolId), ("$Interval", GlobalData.IntervalList[0].Id), ("$From", (long)from.Minutes));


    private static void WriteState(SqliteConnection connection, Work work, CandleTime first1m, CandleTime? firstTraded, string? lowest, CandleTime? lowestFrom)
    {
        lock (connection)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO EarlyHistoryState (SymbolId, First1m, FirstTraded, LowestInterval, LowestFrom) " +
                "VALUES ($Id, $First1m, $Traded, $Lowest, $LowestFrom)";
            cmd.Parameters.AddWithValue("$Id", work.SymbolId);
            cmd.Parameters.AddWithValue("$First1m", (long)first1m.Minutes);
            cmd.Parameters.AddWithValue("$Traded", firstTraded.HasValue ? (long)firstTraded.Value.Minutes : DBNull.Value);
            cmd.Parameters.AddWithValue("$Lowest", lowest ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("$LowestFrom", lowestFrom.HasValue ? (long)lowestFrom.Value.Minutes : DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }


    /// <summary>
    /// Puts into <paramref name="check"/> since when the symbol traded, when that is more than a day before
    /// its first 1m candle, and the lower interval that covers that stretch.
    /// </summary>
    public static void AddTo(SqliteConnection connection, long symbolId, long first1m, SymbolCheck check)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT FirstTraded, LowestInterval, LowestFrom FROM EarlyHistoryState WHERE SymbolId = $Id AND FirstTraded IS NOT NULL";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.GetInt64(0) + 2 * 1440 > first1m)
            return;
        check.TradedSince = new CandleTime((uint)reader.GetInt64(0)).ToDateTime();
        if (!reader.IsDBNull(1) && !reader.IsDBNull(2))
        {
            check.InsteadOf1m = reader.GetString(1);
            check.InsteadOf1mFrom = new CandleTime((uint)reader.GetInt64(2)).ToDateTime();
        }
    }


    private static long? Scalar(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar() is long l ? l : null;
    }
}
