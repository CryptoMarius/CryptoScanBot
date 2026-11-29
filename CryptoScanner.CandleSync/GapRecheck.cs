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
/// </summary>
internal static class GapRecheck
{
    /// <summary>At most this many holes per exchange are asked again in one run; the rest the next run</summary>
    public const int ReaskLimit = 1000;


    /// <summary>
    /// The counts of one symbol. <see cref="Answered"/> is how many of the holes lay inside a period the
    /// exchange had already answered and were filled flat without a new request. <see cref="BeyondHistory"/>
    /// is how many started before the oldest candle the exchange still keeps and were left open.
    /// </summary>
    internal sealed record Result(int Gaps, long Minutes, long CandlesBack, long FlatFilled, int NotAsked, int Answered = 0, int BeyondHistory = 0);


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
    /// the number of holes that may still be asked in this run; it is lowered by what this symbol used.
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
        // The periods the exchange answered before, as stored (they are merged with what is in memory)
        EmulatorHistoryAskedStore.EnsureTable(connection);
        EmulatorHistoryAskedStore.Load(connection, symbol);
        long minutes = 0, candlesBack = 0, flatFilled = 0;
        int asked = 0, notAsked = 0, beyondHistory = 0;
        // Before this the exchange keeps nothing any more, so nothing there is asked or filled
        CandleTime? oldest = symbol.Exchange.GetApiInstance().Candle.OldestAvailable(interval1m);
        // A page of the exchange can reach past the hole it was asked for, over the next holes as well
        long askedUpTo = 0;
        // The holes inside an answered period, filled flat together in one transaction after the loop
        List<(long Before, long After)> answered = [];

        foreach ((long gapFrom, long gapTo) in gaps)
        {
            minutes += gapTo - gapFrom + 1;
            if (oldest.HasValue && gapFrom < oldest.Value.Minutes)
            {
                beyondHistory++;
                continue;
            }
            if (symbolInterval.HistoryWasAsked(new CandleTime((uint)gapFrom), new CandleTime((uint)(gapTo + 1))))
            {
                answered.Add((gapFrom - 1, gapTo + 1));
                continue;
            }
            if (cancellationToken.IsCancellationRequested || budget() <= 0)
            {
                notAsked++;
                continue;
            }

            if (askedUpTo <= gapTo)
            {
                long from = Math.Max(gapFrom, askedUpTo);
                symbol.ClearCandles();
                try
                {
                    var (_, _, upTo) = await symbol.Exchange.GetApiInstance().Candle.FetchFrom(symbol, interval1m,
                        new CandleTime((uint)from), new CandleTime((uint)(gapTo + 1)));
                    askedUpTo = Math.Max(askedUpTo, upTo.Minutes);
                    asked++;
                    used(1);

                    // Only what lies inside the hole is stored; the candles around it are on disk already
                    foreach (CandleTime key in symbolInterval.CandleList.Keys.ToList())
                    {
                        if (key.Minutes < gapFrom || key.Minutes > gapTo)
                            symbolInterval.CandleList.Remove(key);
                    }
                    if (symbolInterval.CandleList.Count > 0)
                    {
                        candlesBack += symbolInterval.CandleList.Count;
                        CandleDatabase.SaveCandlesForSymbolInterval(connection, symbol, symbolInterval);
                    }
                }
                catch (Exception ex)
                {
                    GlobalData.AddTextToLogTab($"CandleSync: gap recheck {symbol.Name} {new CandleTime((uint)gapFrom).ToDateTime():yyyy-MM-dd HH:mm} FAILED ({ex.Message})");
                }
                finally
                {
                    symbol.ClearCandles();
                }
            }

            // Flat only what the exchange was really asked for and stayed empty
            long fillUntil = Math.Min(gapTo, askedUpTo - 1);
            if (fillUntil >= gapFrom)
                flatFilled += FillFlat(connection, symbolId.Value, gapFrom - 1, fillUntil + 1);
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

        GlobalData.AddTextToLogTab($"CandleSync: gap recheck {symbol.Name} {gaps.Count} hole(s) of {minutes:N0} minute(s), " +
            $"{answered.Count} inside an answered period, {asked} request(s), " +
            $"{candlesBack:N0} candle(s) came back, {flatFilled:N0} minute(s) filled flat" + (notAsked > 0 ? $", {notAsked} hole(s) left for the next run" : "") +
            (beyondHistory > 0 ? $", {beyondHistory} hole(s) older than the exchange keeps, left open" : ""));
        return new Result(gaps.Count, minutes, candlesBack, flatFilled, notAsked, answered.Count, beyondHistory);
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
