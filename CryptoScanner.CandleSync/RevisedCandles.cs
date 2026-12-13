using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CandleSync;

/// <summary>
/// Exchanges that change their 1m candles afterwards: every run the last days are asked again and every
/// minute that differs from the database is replaced.
/// <para>
/// Measured on 12-12-2026 (coinbase_candle_revision.py, open point 160): Coinbase returned different
/// candles for 7,811 of 21,026 minutes it had served two days earlier, BTC-USD and ETH-USD included
/// (2,154 of 4,320 BTC minutes). Everything up to 09-12 ~19:00 UTC was revised at once, mostly with more
/// volume and a wider range. The sync asks a minute only once, so the database kept the first version of
/// every revised minute, and the content check kept replacing 10 to 30% of what it compared.
/// </para>
/// <para>
/// Before the fetch, so the higher intervals are derived again in the same run: the first replaced minute
/// becomes the DeriveFrom of the symbol, which the run reads right after this.
/// </para>
/// </summary>
internal static class RevisedCandles
{
    /// <summary>Per exchange how many days are asked again every run</summary>
    private static readonly Dictionary<string, int> Days = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Coinbase Spot"] = 10,
    };

    /// <summary>The status line of the console, set by the caller</summary>
    public static Action<string>? Status { get; set; }


    /// <summary>The number of days asked again for this exchange, 0 when it does not revise its candles</summary>
    public static int DaysFor(string exchangeName)
        => Days.TryGetValue(exchangeName, out int days) ? days : 0;


    /// <summary>
    /// Asks the last <see cref="DaysFor"/> days of 1m again for every symbol the database already holds 1m
    /// of, and replaces every minute that differs. Returns a line for the log, or null when the exchange is
    /// not in the list.
    /// </summary>
    public static async Task<string?> RunAsync(string exchangeName, SqliteConnection connection, List<CryptoSymbol> symbols,
        DateTime untilUtc, CancellationToken cancellationToken)
    {
        int days = DaysFor(exchangeName);
        if (days <= 0)
            return null;

        CryptoInterval interval1m = GlobalData.IntervalList[0];
        int pageSize = ExchangeBase.ExchangeOptions.CandleLimit;
        long lastMinute = CandleTime.AlignFromDateTime(untilUtc, 1).Minutes - 1;
        long windowStart = lastMinute + 1 - (long)days * 24 * 60;

        ICandle candleApi = GlobalData.ActiveExchange!.GetApiInstance().Candle;
        using IDisposable client = GlobalData.ActiveExchange!.GetApiInstance().GetClient();

        int symbolsDone = 0;
        int symbolsChanged = 0;
        long requests = 0;
        long failed = 0;
        long received = 0;
        long replaced = 0;
        foreach (CryptoSymbol symbol in symbols)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            long? symbolId = ContentCheck.SymbolId(connection, symbol);
            if (symbolId == null)
                continue;
            // Only within the symbol's own series: a page before its first candle would put an island there
            long? first1m = First1m(connection, symbolId.Value, interval1m.Id);
            if (first1m == null)
                continue;
            long from = Math.Max(windowStart, first1m.Value);
            if (from > lastMinute)
                continue;

            symbolsDone++;
            long? firstReplaced = null;
            for (long pageFrom = from; pageFrom <= lastMinute; pageFrom += pageSize)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                long pageTo = Math.Min(pageFrom + pageSize - 1, lastMinute);
                Status?.Invoke($"Revised candles: {symbol.Name} ({symbolsDone}/{symbols.Count}) {new CandleTime((uint)pageFrom).ToDateTime():yyyy-MM-dd HH:mm}…");
                requests++;
                (bool success, long count, long pageReplaced, long? first) = await ReplacePageAsync(connection, candleApi, client, symbol,
                    symbolId.Value, pageFrom, pageTo);
                if (!success)
                {
                    failed++;
                    continue;
                }
                received += count;
                replaced += pageReplaced;
                if (first.HasValue)
                {
                    if (!firstReplaced.HasValue || first.Value < firstReplaced.Value)
                        firstReplaced = first;
                }
            }

            if (firstReplaced.HasValue)
            {
                symbolsChanged++;
                Program.MarkDeriveFrom(connection, symbol, firstReplaced.Value);
            }
        }

        return $"Revised candles: the last {days} days of 1m asked again for {symbolsDone} symbol(s) in {requests:N0} request(s)" +
            (failed > 0 ? $" ({failed:N0} FAILED)" : "") +
            $", {received:N0} candle(s) received, {replaced:N0} different and replaced at {symbolsChanged} symbol(s)";
    }


    /// <summary>
    /// Asks one page and replaces every candle that differs from the database in any way. Returns whether
    /// the request succeeded, how many candles came back, how many were replaced, and the first minute that
    /// was replaced.
    /// </summary>
    private static async Task<(bool Success, long Count, long Replaced, long? FirstReplaced)> ReplacePageAsync(SqliteConnection connection,
        ICandle candleApi, IDisposable client, CryptoSymbol symbol, long symbolId, long pageFrom, long pageTo)
    {
        CryptoInterval interval1m = GlobalData.IntervalList[0];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval1m.IntervalPeriod);
        symbol.ClearCandles();
        try
        {
            var (success, _, _) = await candleApi.GetCandlesForInterval(client, symbol, interval1m, new CandleTime((uint)pageFrom));
            if (!success)
                return (false, 0, 0, null);

            Dictionary<long, ContentCheck.StoredCandle> stored = ContentCheck.ReadStored(connection, symbolId, interval1m.Id, pageFrom, pageTo);
            long count = 0;
            long? firstReplaced = null;
            foreach (CandleTime key in symbolInterval.CandleList.Keys.ToList())
            {
                long minute = key.Minutes;
                if (minute < pageFrom || minute > pageTo)
                {
                    symbolInterval.CandleList.Remove(key);
                    continue;
                }
                count++;
                CryptoCandle candle = symbolInterval.CandleList[key];
                // Exact, not with the tolerance of the content check: a revised candle is replaced whatever
                // the size of the change, and an unchanged one is not written again
                if (stored.TryGetValue(minute, out ContentCheck.StoredCandle row) && !row.IsFilled
                    && row.Open == candle.Open && row.High == candle.High && row.Low == candle.Low && row.Close == candle.Close
                    && row.Volume == (double)candle.Volume)
                {
                    symbolInterval.CandleList.Remove(key);
                    continue;
                }
                if (!firstReplaced.HasValue || minute < firstReplaced.Value)
                    firstReplaced = minute;
            }

            long replaced = symbolInterval.CandleList.Count;
            if (replaced > 0)
                CandleDatabase.SaveCandlesForSymbolInterval(connection, symbol, symbolInterval);
            return (true, count, replaced, firstReplaced);
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"CandleSync: revised candles {symbol.Name} {new CandleTime((uint)pageFrom).ToDateTime():yyyy-MM-dd HH:mm} FAILED ({ex.Message})");
            return (false, 0, 0, null);
        }
        finally
        {
            symbol.ClearCandles();
        }
    }


    private static long? First1m(SqliteConnection connection, long symbolId, int intervalId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT MIN(OpenTime) FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$Interval", intervalId);
        return cmd.ExecuteScalar() is long minutes ? minutes : null;
    }
}
