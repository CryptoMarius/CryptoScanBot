using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CandleSync;

/// <summary>
/// The targeted second look at a hole inside a 1m series: a stretch without candles with a candle
/// before and after it. The regular fetch never fills such a hole flat (UpdateCandleFetched stops at the
/// first missing minute and BulkAddMissingCandles only fills up to there), and the history that was asked
/// once counts as accepted (EmulatorHistoryAsked), so without this the hole stays for good.
/// <para>
/// Every hole is asked of the exchange once more, for exactly that range. Candles that do come back were
/// a fault on our side and are stored. What stays empty is a confirmed silence: those minutes are filled
/// flat with the close of the candle before (volume 0, IsFilled), like a minute without a trade is filled
/// everywhere else. After that the hole is gone, so it is not asked again the next night. The higher
/// intervals are derived again by the repair fetch that follows.
/// </para>
/// <para>
/// Only for a continuous market: a market with opening hours has holes every night and weekend, which
/// must not be filled (see CandleTools.BulkAddMissingCandles). A range the exchange could not be asked
/// for (a failed request) is left as it is and comes back the next run.
/// </para>
/// <para>
/// A hole that lies inside a period the exchange already answered (EmulatorHistoryAsked of 1m) is not
/// asked again: that answer came without an error and held no candle for those minutes, so they had no
/// trade, and they are filled flat at once. Asking them one by one could never finish on the exchanges
/// that send no candle for a minute without a trade: Bitvavo, Coinbase and Kucoin Perpetual had 2.7 to
/// 4.5 million such holes in the first night of the check (29-11-2026), and nothing came back of the
/// tens of thousands that were asked again. A failed fetch is not in those periods (it stops the asked
/// period where it failed: Bybit Perpetual AGIUSDT has 25-05 up to 26-10-2026 unanswered, and that is
/// where the second request brought candles back), so those holes are still asked again first.
/// </para>
/// <para>
/// A hole that starts before the oldest candle the exchange still keeps (ICandle.OldestAvailable: Kraken
/// Spot 720 candles, Mexc Perpetual about 30 days of 1m) is left alone, in both routes. An answer there
/// says nothing about trades: Kraken returns its newest window instead and Mexc an empty list without an
/// error. On 29-11-2026 one such request filled 111,836 minutes of Kraken Spot BTCUSD flat, and Mexc
/// Perpetual had 25 days frozen for all 45 symbols the stopped scanner had followed. Those holes stay
/// open, for a source that still has those minutes.
/// </para>
/// <para>
/// Since 02-12-2026 nothing is filled flat on an earlier answer any more, and the route through
/// EmulatorHistoryAsked above is gone. That record says a period was asked, not what came back: an empty
/// answer of a wrong endpoint (Okx /market/candles for anything older than a day) or of a period the
/// exchange no longer keeps was recorded the same way, and this check then filled weeks flat in which the
/// coin traded every minute (Okx BTC-USDT flat on one price from 02-09 up to 31-10-2026, Mexc BTC and ETH
/// in September). Now every hole is walked page by page, with the exchange's own page size, and only the
/// minutes a page of this run answered are filled: between the start of the page and its newest candle,
/// and up to the end of the page when the page was not full (a full page says nothing beyond its newest
/// candle). One page covers many small holes of an exchange that sends no candle for a minute without a
/// trade, so the walk costs requests per stretch, not per hole. The limit before which an exchange keeps
/// nothing comes from <see cref="Retention"/>, which also knows HyperLiquid and Mexc Spot.
/// </para>
/// <para>
/// Since 03-12-2026 a full page without any candle in the window it was asked for no longer stops the walk.
/// Bybit answers a window without candles with the 1000 candles before it (GRAMUSDT, nothing from 16-06
/// 08:04 on for a while, but candles again in July and August), and the walk stopped there every night, so
/// the later part of that hole never came back. Such a window is now skipped: it is not filled flat, it
/// stays open, and the walk goes on with the next window. After a skipped window the flat fill only starts
/// at the first candle that came back, as the minutes before it were not answered either.
/// </para>
/// <para>
/// Since 04-12-2026 such a page is no longer skipped when it holds candles before the window: Bybit counts
/// back from the end of the window, the newest candle of that page is the last trade before the halt, so
/// the window is proven empty and filled flat (GRAMUSDT, halted from 16-06 08:04 up to 22-06-2026 08:00).
/// See CandleBase.PageAnsweredUpTo. A full page with only candles after the window is still skipped.
/// </para>
/// </summary>
internal static class GapRecheck
{
    /// <summary>At most this many holes per exchange are asked again in one run; the rest the next run</summary>
    //public const int ReaskLimit = 1000;
    /// <summary>At most this many page requests per exchange in one run; the rest the next run (since 02-12-2026)</summary>
    public const int RequestLimit = 5000;


    /// <summary>
    /// The counts of one symbol. <see cref="Answered"/> is how many of the holes lay inside a period the
    /// exchange had already answered and were filled flat without a new request. <see cref="BeyondHistory"/>
    /// is how many started before the oldest candle the exchange still keeps and were left open.
    /// </summary>
    internal sealed record Result(int Gaps, long Minutes, long CandlesBack, long FlatFilled, int NotAsked, int Answered = 0, int BeyondHistory = 0)
    {
        /// <summary>The page requests this symbol used</summary>
        public int Requests { get; init; }

        /// <summary>The earliest 1m minute that was written (a candle that came back or a flat fill); null when nothing was</summary>
        public long? FirstWritten { get; init; }
    }


    /// <summary>
    /// The holes inside the 1m series between <paramref name="fromMinutes"/> and <paramref name="untilMinutes"/>
    /// (both inclusive), each from..to inclusive in minutes.
    /// </summary>
    public static List<(long From, long To)> InteriorGaps(SqliteConnection connection, long symbolId, long fromMinutes, long untilMinutes)
    {
        List<(long From, long To)> result = [];
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT Previous, OpenTime FROM (" +
            "  SELECT OpenTime, LAG(OpenTime) OVER (ORDER BY OpenTime) AS Previous FROM Candle " +
            "  WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime BETWEEN $From AND $Until) " +
            "WHERE OpenTime - Previous > 1 ORDER BY OpenTime";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$Interval", GlobalData.IntervalList[0].Id);
        cmd.Parameters.AddWithValue("$From", fromMinutes);
        cmd.Parameters.AddWithValue("$Until", untilMinutes);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add((reader.GetInt64(0) + 1, reader.GetInt64(1) - 1));
        return result;
    }


    /// <summary>
    /// Asks every hole of one symbol again and fills what stays empty flat. <paramref name="budget"/> is
    /// the number of page requests that may still be made in this run; it is lowered by what this symbol used.
    /// </summary>
    public static async Task<Result> RunAsync(SqliteConnection connection, CryptoSymbol symbol, DateTime fromUtc, DateTime untilUtc,
        Func<int> budget, Action<int> used, CancellationToken cancellationToken)
    {
        if (!ExchangeBase.ExchangeOptions.ContinuousMarket)
            return new Result(0, 0, 0, 0, 0);

        long? symbolId = Scalar(connection, "SELECT SymbolId FROM Symbol WHERE ExchangeName = $Key", ("$Key", symbol.ExchangeName));
        if (symbolId == null)
            return new Result(0, 0, 0, 0, 0);

        long fromMinutes = CandleTime.AlignFromDateTime(fromUtc, 1).Minutes;
        long lastCompleteMinute = CandleTime.AlignFromDateTime(untilUtc, 1).Minutes - 1;
        List<(long From, long To)> gaps = InteriorGaps(connection, symbolId.Value, fromMinutes, lastCompleteMinute);
        if (gaps.Count == 0)
            return new Result(0, 0, 0, 0, 0);

        CryptoInterval interval1m = GlobalData.IntervalList[0];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval1m.IntervalPeriod);
        long minutes = 0, candlesBack = 0, flatFilled = 0;
        int requests = 0, notAsked = 0, beyondHistory = 0;
        long? firstWritten = null;
        // Before this the exchange keeps nothing any more, so nothing there is asked or filled
        CandleTime? oldest = Retention.Oldest1m(symbol);
        int pageSize = ExchangeBase.ExchangeOptions.CandleLimit;
        // Everything before this minute was answered by a page of this run. A page of the exchange can
        // reach past the hole it was asked for, over the next holes as well.
        long answeredUpTo = 0;
        bool stopped = false;
        // The answered part of every hole, filled flat together in one transaction after the walk
        List<(long Before, long After)> answered = [];
        // Windows a full page held no candle for (since 03-12-2026): skipped, never filled flat
        List<(long From, long To)> skipped = [];

        ICandle candleApi = symbol.Exchange.GetApiInstance().Candle;
        using IDisposable client = symbol.Exchange.GetApiInstance().GetClient();
        foreach ((long gapFrom, long gapTo) in gaps)
        {
            minutes += gapTo - gapFrom + 1;
            if (oldest.HasValue && gapFrom < oldest.Value.Minutes)
            {
                beyondHistory++;
                continue;
            }

            while (!stopped && answeredUpTo <= gapTo)
            {
                if (cancellationToken.IsCancellationRequested || budget() <= 0)
                {
                    stopped = true;
                    break;
                }

                long from = Math.Max(gapFrom, answeredUpTo);
                long pageEnd = from + pageSize - 1;
                symbol.ClearCandles();
                try
                {
                    var (success, count, _) = await candleApi.GetCandlesForInterval(client, symbol, interval1m, new CandleTime((uint)from));
                    requests++;
                    used(1);
                    if (!success)
                    {
                        // One more try after a pause; the rate limits are already retried inside
                        await Task.Delay(5000, cancellationToken);
                        symbol.ClearCandles();
                        (success, count, _) = await candleApi.GetCandlesForInterval(client, symbol, interval1m, new CandleTime((uint)from));
                        requests++;
                        used(1);
                    }
                    if (!success)
                    {
                        GlobalData.AddTextToLogTab($"CandleSync: gap recheck {symbol.Name} {new CandleTime((uint)from).ToDateTime():yyyy-MM-dd HH:mm} FAILED, the rest the next run");
                        stopped = true;
                        break;
                    }

                    // The newest candle the page brought inside the window it was asked for
                    long newest = from - 1;
                    foreach (CandleTime key in symbolInterval.CandleList.Keys)
                    {
                        if (key.Minutes >= from && key.Minutes <= pageEnd && key.Minutes > newest)
                            newest = key.Minutes;
                    }
                    // A full page proves nothing beyond its newest candle, a page that was not full proves the
                    // whole window (up to the last minute that is complete). Except its last minute: Okx took the
                    // end of the window as exclusive (02-12-2026), and a page of 298 then looked "not full" while
                    // it never held that minute. The next page starts there and asks it again.
                    //long pageAnswered = count < pageSize ? Math.Min(Math.Max(newest, pageEnd - 1), lastCompleteMinute) : newest;
                    // Since 04-12-2026 a full page with only candles before the window proves the window empty
                    // as well (Bybit during a halt, see CandleBase.PageAnsweredUpTo)
                    bool candlesBeforeWindow = symbolInterval.CandleList.Keys.Any(key => key.Minutes < from);
                    long pageAnswered = CandleBase.PageAnsweredUpTo(from, pageEnd, count, pageSize,
                        newest >= from ? newest : null, candlesBeforeWindow, lastCompleteMinute);
                    //if (pageAnswered < from)
                    //{
                    //    GlobalData.AddTextToLogTab($"CandleSync: gap recheck {symbol.Name} {new CandleTime((uint)from).ToDateTime():yyyy-MM-dd HH:mm} " +
                    //        $"a full page of {count} without a candle in the window it was asked for, the rest the next run");
                    //    stopped = true;
                    //    break;
                    //}
                    if (pageAnswered < from)
                    {
                        // Since 03-12-2026: skip the window instead of stopping, it stays open
                        if (skipped.Count > 0 && skipped[^1].To == from - 1)
                            skipped[^1] = (skipped[^1].From, pageEnd);
                        else
                            skipped.Add((from, pageEnd));
                        answeredUpTo = pageEnd + 1;
                        continue;
                    }

                    // Only what lies inside a hole is stored; the candles around it are on disk already
                    foreach (CandleTime key in symbolInterval.CandleList.Keys.ToList())
                    {
                        if (!InsideGap(gaps, key.Minutes))
                            symbolInterval.CandleList.Remove(key);
                    }
                    if (symbolInterval.CandleList.Count > 0)
                    {
                        candlesBack += symbolInterval.CandleList.Count;
                        long first = symbolInterval.CandleList.Keys.Min(k => (long)k.Minutes);
                        if (!firstWritten.HasValue || first < firstWritten.Value)
                            firstWritten = first;
                        CandleDatabase.SaveCandlesForSymbolInterval(connection, symbol, symbolInterval);
                    }
                    answeredUpTo = pageAnswered + 1;
                }
                catch (Exception ex)
                {
                    GlobalData.AddTextToLogTab($"CandleSync: gap recheck {symbol.Name} {new CandleTime((uint)from).ToDateTime():yyyy-MM-dd HH:mm} FAILED ({ex.Message})");
                    stopped = true;
                }
                finally
                {
                    symbol.ClearCandles();
                }
            }

            // Flat only what a page of this run really answered and stayed empty
            long fillUntil = Math.Min(gapTo, answeredUpTo - 1);
            //if (fillUntil >= gapFrom)
            //{
            //    answered.Add((gapFrom - 1, fillUntil + 1));
            //    if (!firstWritten.HasValue || gapFrom < firstWritten.Value)
            //        firstWritten = gapFrom;
            //}
            bool anySkipped = false;
            foreach ((long segmentFrom, long segmentTo) in WithoutSkipped(gapFrom, fillUntil, skipped))
            {
                long before = segmentFrom - 1;
                if (segmentFrom != gapFrom)
                {
                    // Right after a skipped window: from the first candle that came back on
                    long? first = Scalar(connection,
                        "SELECT MIN(OpenTime) FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime BETWEEN $From AND $Until",
                        ("$Id", symbolId.Value), ("$Interval", interval1m.Id), ("$From", segmentFrom), ("$Until", segmentTo));
                    if (!first.HasValue)
                        continue;
                    before = first.Value;
                }
                answered.Add((before, segmentTo + 1));
                if (!firstWritten.HasValue || before + 1 < firstWritten.Value)
                    firstWritten = before + 1;
            }
            foreach ((long skipFrom, long skipTo) in skipped)
            {
                if (skipFrom <= gapTo && skipTo >= gapFrom)
                    anySkipped = true;
            }
            if (fillUntil < gapTo || anySkipped)
                notAsked++;
        }

        if (answered.Count > 0)
        {
            using var tx = connection.BeginTransaction();
            using (FlatFiller filler = new(connection, tx, symbolId.Value))
            {
                foreach ((long before, long after) in answered)
                    flatFilled += filler.Fill(before, after);
            }
            tx.Commit();
        }

        GlobalData.AddTextToLogTab($"CandleSync: gap recheck {symbol.Name} {gaps.Count} hole(s) of {minutes:N0} minute(s), {requests} request(s), " +
            $"{candlesBack:N0} candle(s) came back, {flatFilled:N0} minute(s) filled flat" + (notAsked > 0 ? $", {notAsked} hole(s) left for the next run" : "") +
            (skipped.Count > 0 ? $", {skipped.Sum(s => s.To - s.From + 1):N0} minute(s) in {skipped.Count} stretch(es) a full page held no candle for, left open" : "") +
            (beyondHistory > 0 ? $", {beyondHistory} hole(s) older than the exchange keeps, left open" : ""));
        return new Result(gaps.Count, minutes, candlesBack, flatFilled, notAsked, 0, beyondHistory)
        {
            Requests = requests,
            FirstWritten = firstWritten,
        };
    }


    /// <summary>The parts of <paramref name="from"/>..<paramref name="to"/> (inclusive) outside the (sorted) <paramref name="skipped"/> windows</summary>
    private static IEnumerable<(long From, long To)> WithoutSkipped(long from, long to, List<(long From, long To)> skipped)
    {
        long start = from;
        foreach ((long skipFrom, long skipTo) in skipped)
        {
            if (skipTo < start || skipFrom > to)
                continue;
            if (skipFrom > start)
                yield return (start, skipFrom - 1);
            start = skipTo + 1;
        }
        if (start <= to)
            yield return (start, to);
    }


    /// <summary>True when <paramref name="minute"/> lies inside one of the (sorted) <paramref name="gaps"/></summary>
    private static bool InsideGap(List<(long From, long To)> gaps, long minute)
    {
        int low = 0, high = gaps.Count - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            if (minute < gaps[middle].From)
                high = middle - 1;
            else if (minute > gaps[middle].To)
                low = middle + 1;
            else
                return true;
        }
        return false;
    }


    /// <summary>
    /// Fills every missing 1m candle between <paramref name="before"/> and <paramref name="after"/>
    /// (both exclusive) with the close of the candle before it: the same price integer and decimals, so the
    /// price is exactly the close, volume 0 and the IsFilled bit (0x80 of Ticks) set.
    /// </summary>
    private static long FillFlat(SqliteConnection connection, long symbolId, long before, long after)
    {
        using var tx = connection.BeginTransaction();
        long filled;
        using (FlatFiller filler = new(connection, tx, symbolId))
            filled = filler.Fill(before, after);
        tx.Commit();
        return filled;
    }


    /// <summary>
    /// The flat fill itself, with its two statements prepared once, so the many holes of one symbol go in
    /// one transaction (a commit per hole would take hours for millions of holes).
    /// </summary>
    private sealed class FlatFiller : IDisposable
    {
        private readonly SqliteCommand read;
        private readonly SqliteCommand insert;
        private readonly SqliteParameter pFrom, pUntil, pOpenTime, pTicks, pPrice;


        public FlatFiller(SqliteConnection connection, SqliteTransaction tx, long symbolId)
        {
            int intervalId = GlobalData.IntervalList[0].Id;

            read = connection.CreateCommand();
            read.Transaction = tx;
            read.CommandText = "SELECT OpenTime, Ticks, Close FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval " +
                "AND OpenTime BETWEEN $From AND $Until ORDER BY OpenTime";
            read.Parameters.AddWithValue("$Id", symbolId);
            read.Parameters.AddWithValue("$Interval", intervalId);
            pFrom = read.Parameters.Add("$From", SqliteType.Integer);
            pUntil = read.Parameters.Add("$Until", SqliteType.Integer);

            insert = connection.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR IGNORE INTO Candle (SymbolId, IntervalId, OpenTime, Ticks, Open, High, Low, Close, Volume) " +
                "VALUES ($Id, $Interval, $OpenTime, $Ticks, $Price, $Price, $Price, $Price, 0)";
            insert.Parameters.AddWithValue("$Id", symbolId);
            insert.Parameters.AddWithValue("$Interval", intervalId);
            pOpenTime = insert.Parameters.Add("$OpenTime", SqliteType.Integer);
            pTicks = insert.Parameters.Add("$Ticks", SqliteType.Integer);
            pPrice = insert.Parameters.Add("$Price", SqliteType.Integer);
            insert.Prepare();
        }


        /// <summary>
        /// Fills every missing 1m candle between <paramref name="before"/> and <paramref name="after"/> (both
        /// exclusive) with the close of the candle before it. Nothing when there is no candle at <paramref name="before"/>.
        /// </summary>
        public long Fill(long before, long after)
        {
            pFrom.Value = before;
            pUntil.Value = after;
            List<(long OpenTime, long Ticks, long Close)> present = [];
            using (var reader = read.ExecuteReader())
            {
                while (reader.Read())
                    present.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
            }
            if (present.Count == 0 || present[0].OpenTime != before)
                return 0;

            long filled = 0;
            for (int i = 0; i < present.Count; i++)
            {
                long next = i + 1 < present.Count ? present[i + 1].OpenTime : after;
                pTicks.Value = present[i].Ticks | 0x80;
                pPrice.Value = present[i].Close;
                for (long minute = present[i].OpenTime + 1; minute < next && minute < after; minute++)
                {
                    pOpenTime.Value = minute;
                    filled += insert.ExecuteNonQuery();
                }
            }
            return filled;
        }


        public void Dispose()
        {
            read.Dispose();
            insert.Dispose();
        }
    }


    private static long? Scalar(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        object? value2 = cmd.ExecuteScalar();
        return value2 is long l ? l : null;
    }
}
