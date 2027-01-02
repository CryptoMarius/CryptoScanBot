using System.Globalization;
using System.Text.Json;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CandleSync;

/// <summary>
/// Lays every day of every symbol next to the daily candle of the exchange (since 01-01-2027). Every exchange
/// keeps its daily candles for a year or more, also the ones that drop their 1m after hours (Kraken Spot), days
/// (HyperLiquid) or a month (Mexc), so this also judges history that can no longer be asked as 1m.
/// <para>
/// It finds what counting candles (<see cref="SyncCheck"/>) cannot: 1m that starts months after the coin began to
/// trade (Mexc, Kraken Spot, Okx), days filled flat while the coin traded (Mexc Spot SOLUSDT, 48 days) and prices of
/// another coin (HyperLiquid Spot AIW3/USDC, 110 instead of 0.06). All of those stood in the report as OK.
/// </para>
/// <para>
/// The days are added up from the stored 1m. A day that is wrong there is added up from the 5m as well: the
/// emulator can run on that base interval.
/// </para>
/// <para>
/// A wrong day the exchange still has as 1m is asked again at once, minute by minute, and what differs is replaced
/// (<see cref="ContentCheck.ComparePageAsync"/>); the higher intervals follow with the next sync (DeriveFrom). When
/// every minute of the day then is the one of the exchange and the day still differs from its daily candle, the
/// exchange disagrees with itself: the day is accepted.
/// </para>
/// <para>
/// Since 02-01-2027 a wrong day is judged again every night until it is right. HyperLiquid Spot was repaired from
/// files on 01-01 and the report still said no, because its wrong days were only looked at again after a week.
/// </para>
/// <para>
/// A day that was right is not read again every night: a symbol carries on from the last day that was checked
/// (DayCheckState), and is read from the first day again once a week, in turn, or when the repair round touched it.
/// </para>
/// <para>
/// Since 02-01-2027 it also finds prices that lost decimals, of before an exchange made a tick size coarser
/// (<see cref="CandleRounding"/>, DayCheckRounded). Such a day is not wrong for a run, so it is no part of the verdict, and
/// it is asked again after the wrong days, once: when it is still coarser after that, the exchange rounds its own 1m.
/// </para>
/// <para>
/// And the stored 1h up to 1w are laid next to the own 1m they should be made of. Where they differ, the higher intervals of
/// the symbol are derived again from there (DeriveFrom), once per day (DayCheckHigher).
/// </para>
/// </summary>
internal static class DayCheck
{
    /// <summary>The period of a standard emulator run, the one the verdict is about</summary>
    public static readonly DateTime RunFrom = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public static readonly DateTime RunUntil = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Raised when the rules change, so every symbol is read from the first day again</summary>
    private const int Rules = 1;
    /// <summary>Every symbol is read from the first day again once in this many days</summary>
    private const int FullEveryDays = 7;
    /// <summary>The days before the last checked one that are looked at again: late corrections of the exchange</summary>
    private const int OverlapDays = 3;
    /// <summary>A day counts from this many minutes after its end on</summary>
    private const int SettleMinutes = 60;
    /// <summary>Symbols asked at the same time; every request still waits for the rate limit of its exchange</summary>
    private const int Parallel = 4;
    private const int MaxProblems = 300;
    /// <summary>At most this many wrong days are asked again per night; the rest follows the next nights</summary>
    private const int RepairDaysPerRun = 1000;

    /// <summary>Which days a round of <see cref="RepairAsync"/> asks again</summary>
    private enum Ask
    {
        Wrong,
        /// <summary>The ones next to a day that was asked, see <see cref="NextToAsked"/></summary>
        NextToAsked,
        /// <summary>The ones that lost decimals</summary>
        Rounded,
    }

    /// <summary>
    /// Condition on DayCheckWrong w: not a day of which every minute is the one of the exchange. Since 02-01-2027 also
    /// one with too little volume: the daily candle of Coinbase holds trades its own minutes do not have (ALT-USD
    /// 13-09-2026, 5,305 against 21,223), and there is nothing better to get.
    /// </summary>
    private const string NotAccepted = "NOT EXISTS (SELECT 1 FROM DayCheckAsked a WHERE a.SymbolId = w.SymbolId AND a.Day = w.Day " +
        "AND a.Accepted = 1 AND w.Problem IN ('Price', 'TooMuchVolume', 'Volume'))";

    /// <summary>In DayCheckAsked.Accepted: asked because the day next to it was wrong, and every candle was right</summary>
    private const int NothingWrong = 2;

    public static Action<string> Status { get; set; } = _ => { };


    private static void EnsureTables(SqliteConnection connection)
    {
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE IF NOT EXISTS DayCheckState (SymbolId INTEGER PRIMARY KEY, CheckedFrom INTEGER, CheckedUpTo INTEGER, Rules INTEGER); " +
            // Right5m: the day is wrong in the 1m but right in the 5m
            "CREATE TABLE IF NOT EXISTS DayCheckWrong (SymbolId INTEGER NOT NULL, Day INTEGER NOT NULL, Problem TEXT NOT NULL, Right5m INTEGER NOT NULL, " +
            "Stored TEXT, Exchange TEXT, PRIMARY KEY (SymbolId, Day)) WITHOUT ROWID; " +
            // The days that were asked again as 1m. Accepted: every minute is the one of the exchange
            "CREATE TABLE IF NOT EXISTS DayCheckAsked (SymbolId INTEGER NOT NULL, Day INTEGER NOT NULL, Accepted INTEGER NOT NULL, PRIMARY KEY (SymbolId, Day)) WITHOUT ROWID; " +
            // The days with a price that lost decimals. Asked: every minute is the one of the exchange, and it still is coarser
            "CREATE TABLE IF NOT EXISTS DayCheckRounded (SymbolId INTEGER NOT NULL, Day INTEGER NOT NULL, Asked INTEGER NOT NULL, " +
            "Stored TEXT, Exchange TEXT, PRIMARY KEY (SymbolId, Day)) WITHOUT ROWID; " +
            // The days of which a candle of 1h up to 1w was not made of the own 1m and the symbol was marked to be derived again
            "CREATE TABLE IF NOT EXISTS DayCheckHigher (SymbolId INTEGER NOT NULL, Day INTEGER NOT NULL, PRIMARY KEY (SymbolId, Day)) WITHOUT ROWID";
        create.ExecuteNonQuery();
    }


    /// <param name="full">Read every symbol from the first day on, not only the new days</param>
    public static async Task<DayCheckResult> RunAsync(SqliteConnection connection, List<CryptoSymbol> symbols, ExchangeCheck? check, DateTime fromDate,
        DateTime untilUtc, bool full, CancellationToken cancellationToken)
    {
        DayCheckResult result = new() { Exchange = GlobalData.ActiveExchange!.Name, CheckedUtc = DateTime.UtcNow, RunFrom = RunFrom, RunUntil = RunUntil };
        CryptoInterval interval1d = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1d];
        if (!GlobalData.ActiveExchange!.IsIntervalSupported(interval1d.IntervalPeriod))
            return result;
        EnsureTables(connection);

        long first = Day(fromDate > RunFrom ? fromDate : RunFrom);
        // Up to and including the last whole day
        long last = Day(untilUtc.AddMinutes(-SettleMinutes)) - 1;
        int turn = (int)(Day(untilUtc) % FullEveryDays);
        HashSet<string> repaired = check == null ? [] : check.Symbols.Where(s => s.RepairFrom.HasValue).Select(s => s.Name).ToHashSet();

        int number = 0;
        Queue<CryptoSymbol> queue = new(symbols);
        List<(CryptoSymbol Symbol, long SymbolId)> done = [];
        // Task.Run per worker: part of the exchange code waits synchronously for its rate limit
        await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                CryptoSymbol? symbol;
                lock (queue)
                {
                    if (!queue.TryDequeue(out symbol))
                        return;
                    Status($"Daily candles of the exchange: {symbol.Name} ({++number}/{symbols.Count})…");
                }
                long? symbolId;
                long start = first;
                lock (connection)
                {
                    symbolId = ContentCheck.SymbolId(connection, symbol);
                    if (symbolId == null)
                        continue;
                    if (!full && symbolId.Value % FullEveryDays != turn && !repaired.Contains(symbol.Name))
                    {
                        start = StartDay(connection, symbolId.Value, first);
                        // Not for days without any candle: Mexc has those at nearly every symbol, and no 1m for them
                        long? wrong = Scalar(connection, null, "SELECT MIN(Day) FROM DayCheckWrong w WHERE SymbolId = $Id AND Day >= $From AND Problem <> 'Missing' AND " + NotAccepted,
                            ("$Id", symbolId.Value), ("$From", first));
                        if (wrong < start)
                            start = wrong.Value;
                    }
                }
                // Without a sync just before, the day the stored candles end in is not whole yet
                long upTo = last;
                if (check == null)
                {
                    lock (connection)
                        upTo = Math.Min(last, (LastMinute(connection, symbolId.Value) + 1) / 1440 - 1);
                }
                bool answered = false;
                try
                {
                    answered = start > upTo || await CheckSymbolAsync(connection, symbol, symbolId.Value, interval1d, start, upTo, first, result, true);
                }
                catch (Exception ex)
                {
                    GlobalData.AddTextToLogTab($"CandleSync: day check {symbol.Name} FAILED ({ex.Message})");
                }
                lock (done)
                {
                    done.Add((symbol, symbolId.Value));
                    if (!answered)
                        result.NotAnswered.Add(symbol.Name);
                }
            }
        }, CancellationToken.None)));
        await RepairAsync(connection, result, done, interval1d, first, last, turn, check == null ? int.MaxValue : RepairDaysPerRun, Ask.Wrong, cancellationToken);
        await RepairAsync(connection, result, done, interval1d, first, last, turn, check == null ? int.MaxValue : RepairDaysPerRun, Ask.NextToAsked, cancellationToken);
        // Last and with a number of its own, so the days that are really wrong always go first
        await RepairAsync(connection, result, done, interval1d, first, last, turn, check == null ? int.MaxValue : RepairDaysPerRun, Ask.Rounded, cancellationToken);
        result.Cancelled = cancellationToken.IsCancellationRequested;

        Conclude(connection, result, done, first);
        GlobalData.AddTextToLogTab($"CandleSync: day check {result.Symbols} symbol(s), {result.Days:N0} day(s) compared, {result.NotAnswered.Count} not answered; " +
            $"1m usable {result.OneMinute.Usable} from {result.OneMinute.From:yyyy-MM-dd}, 5m usable {result.FiveMinutes.Usable} from {result.FiveMinutes.From:yyyy-MM-dd}");
        if (result.RoundedAsked + result.RoundedOpen + result.RoundedTooOld + result.RoundedKept + result.HigherDays + result.HigherKept + result.HigherNotSafe > 0)
            GlobalData.AddTextToLogTab($"CandleSync: day check, prices that lost decimals: {result.RoundedAsked} day(s) asked again and {result.Rounded:N0} candle(s) replaced, " +
                $"{result.RoundedOpen} day(s) left, {result.RoundedTooOld} too old to ask, {result.RoundedKept} the same at the exchange; " +
                $"1h up to 1w not made of the own 1m: {result.HigherDays} day(s) of {result.HigherSymbols} symbol(s) derived again, {result.HigherKept} still different after that, " +
                $"{result.HigherNotSafe} left because the 1m holds less than the higher candles");
        return result;
    }


    /// <summary>Asks the 1m of the wrong days again, as far as the exchange still has them, and looks at those days once more</summary>
    private static async Task RepairAsync(SqliteConnection connection, DayCheckResult result, List<(CryptoSymbol Symbol, long SymbolId)> done,
        CryptoInterval interval1d, long first, long last, int turn, int limit, Ask ask, CancellationToken cancellationToken)
    {
        ICandle candleApi = GlobalData.ActiveExchange!.GetApiInstance().Candle;
        using IDisposable client = GlobalData.ActiveExchange!.GetApiInstance().GetClient();
        int pageSize = ExchangeBase.ExchangeOptions.CandleLimit;
        bool everything = limit == int.MaxValue;
        foreach ((CryptoSymbol symbol, long symbolId) in done.OrderByDescending(d => IsReference(d.Symbol)).ThenBy(d => d.Symbol.Name, StringComparer.Ordinal))
        {
            if (limit <= 0 || cancellationToken.IsCancellationRequested)
                return;
            long oldest = Retention.Oldest1m(symbol)?.Minutes ?? 0;
            // Only within its own 1m: a day before its first candle is the work of EarlyHistory. The day of that first
            // candle itself does belong to it (since 02-01-2027): the listing day of a token that was split later kept
            // the old price, eight times the one of the next day (Bybit SNDKUSDT 28-04-2026).
            long firstMinute = Scalar(connection, null, "SELECT OpenTime FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval ORDER BY OpenTime LIMIT 1",
                ("$Id", symbolId), ("$Interval", GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1m].Id)) ?? long.MaxValue;
            long firstDay = Math.Max(first, Math.Max((oldest + 1439) / 1440, firstMinute / 1440));
            List<long> days = [];
            if (ask == Ask.NextToAsked)
                days = NextToAsked(connection, symbolId, firstDay, Math.Min(last, (LastMinute(connection, symbolId) + 1) / 1440 - 1));
            else if (ask == Ask.Rounded)
                days = RoundedDays(connection, symbolId, firstDay);
            else
            {
                using var cmd = connection.CreateCommand();
                // A day that was asked and still is not right, is asked again once a week
                cmd.CommandText = "SELECT w.Day FROM DayCheckWrong w LEFT JOIN DayCheckAsked a ON a.SymbolId = w.SymbolId AND a.Day = w.Day " +
                    "WHERE w.SymbolId = $Id AND w.Day >= $From AND (a.Day IS NULL OR (a.Accepted <> 1 AND $Turn = 1)) ORDER BY w.Day";
                cmd.Parameters.AddWithValue("$Turn", everything || symbolId % FullEveryDays == turn ? 1 : 0);
                cmd.Parameters.AddWithValue("$Id", symbolId);
                cmd.Parameters.AddWithValue("$From", firstDay);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    days.Add(reader.GetInt64(0));
            }
            if (days.Count == 0)
                continue;
            days = days.Take(limit).ToList();
            limit -= days.Count;

            Dictionary<long, bool> same = [];
            HashSet<long> nothingWrong = [];
            long? firstOfSymbol = null;
            // The list grows while days next to each other turn out to be wrong
            for (int index = 0; index < days.Count; index++)
            {
                long day = days[index];
                if (cancellationToken.IsCancellationRequested)
                    break;
                Status($"Asking a wrong day again: {symbol.Name} {ToDate(day):yyyy-MM-dd}…");
                long? firstCorrected = null;
                ContentResult pages = new();
                // Every page starts at the last minute of the one before: some exchanges leave the last minute of the
                // window out. BloFin has pages of exactly one day, so 23:59 of every replaced day kept the old price
                // (SNDK, SNXX on 01-01-2027: 1220.58 between 152.51 and 152.57).
                for (long from = day * 1440; from < (day + 1) * 1440; from += Math.Max(1, pageSize - 1))
                {
                    long? corrected = await ContentCheck.ComparePageAsync(connection, candleApi, client, symbol, symbolId, from,
                        Math.Min(from + pageSize, (day + 1) * 1440) - 1, pages);
                    if (corrected.HasValue && (firstCorrected == null || corrected.Value < firstCorrected.Value))
                        firstCorrected = corrected;
                }
                // At once, not after the last day: a run that is stopped in between would leave corrected minutes the
                // higher intervals never hear of
                if (firstCorrected.HasValue)
                {
                    Program.MarkDeriveFrom(connection, symbol, firstCorrected.Value);
                    firstOfSymbol = Math.Min(firstOfSymbol ?? long.MaxValue, firstCorrected.Value);
                }
                result.Corrected += pages.Corrected;
                result.Rounded += pages.Rounded;
                // A page that did not come is asked again the next night
                if (pages.Failed == 0)
                    same[day] = pages.Compared > 0 && pages.Extra == 0;
                // A day that lost decimals for a part of it can have the right high and low
                if (ask == Ask.Rounded && firstCorrected.HasValue)
                {
                    foreach (long next in new[] { day - 1, day + 1 })
                    {
                        // Not one that is on the list itself: that one has its turn, also when that is another night
                        if (next >= firstDay && next <= last && !days.Contains(next) && !IsListedAsRounded(connection, symbolId, next))
                            days.Add(next);
                    }
                }
                if (ask == Ask.NextToAsked && pages.Failed == 0)
                {
                    if (!firstCorrected.HasValue)
                        nothingWrong.Add(day);
                    else
                    {
                        foreach (long next in new[] { day - 1, day + 1 })
                        {
                            if (limit > 0 && next >= firstDay && next <= last && !days.Contains(next) && !WasAsked(connection, symbolId, next))
                            {
                                days.Add(next);
                                limit--;
                            }
                        }
                    }
                }
            }
            //result.AskedAgain += same.Count;
            if (ask == Ask.Rounded)
                result.RoundedAsked += same.Count;
            else
                result.AskedAgain += same.Count;
            if (firstOfSymbol.HasValue)
                DeriveFirstCandles(connection, symbolId, firstMinute, firstOfSymbol.Value);

            // The same days once more, now with the corrected minutes
            await CheckSymbolAsync(connection, symbol, symbolId, interval1d, days.Min(), days.Max(), first, result, false);
            foreach (long day in same.Keys)
                Execute(connection, null, "UPDATE DayCheckRounded SET Asked = 1 WHERE SymbolId = $Id AND Day = $Day", ("$Id", symbolId), ("$Day", day));
            if (ask == Ask.Rounded)
                continue;
            foreach ((long day, bool accepted) in same)
                Execute(connection, null, "INSERT OR REPLACE INTO DayCheckAsked (SymbolId, Day, Accepted) VALUES ($Id, $Day, $Accepted)",
                    ("$Id", symbolId), ("$Day", day), ("$Accepted", nothingWrong.Contains(day) ? NothingWrong : accepted ? 1 : 0));
        }
    }


    /// <summary>
    /// The days next to a day that was asked again, which were not asked themselves (since 02-01-2027). A wrong stretch does not
    /// begin and end at midnight, and a day with a few wrong hours stays within the tolerance of the daily candle: of the
    /// quarterly contract in BTCUSDT (Binance Perpetual, 26-06 up to 24-07-2026) the last six hours of the first day and the
    /// last nine of the last day were still there after the repair, 1,100 too high.
    /// </summary>
    private static List<long> NextToAsked(SqliteConnection connection, long symbolId, long from, long to)
    {
        List<long> days = [];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT n.Day FROM (SELECT Day - 1 AS Day FROM DayCheckAsked WHERE SymbolId = $Id AND Accepted <> $NothingWrong " +
            "UNION SELECT Day + 1 FROM DayCheckAsked WHERE SymbolId = $Id AND Accepted <> $NothingWrong) n " +
            "WHERE n.Day >= $From AND n.Day <= $To AND NOT EXISTS (SELECT 1 FROM DayCheckAsked a WHERE a.SymbolId = $Id AND a.Day = n.Day) ORDER BY n.Day";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$NothingWrong", NothingWrong);
        cmd.Parameters.AddWithValue("$From", from);
        cmd.Parameters.AddWithValue("$To", to);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            days.Add(reader.GetInt64(0));
        return days;
    }


    /// <summary>The days that lost decimals and were not asked again yet</summary>
    private static List<long> RoundedDays(SqliteConnection connection, long symbolId, long from)
    {
        List<long> days = [];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Day FROM DayCheckRounded WHERE SymbolId = $Id AND Day >= $From AND Asked = 0 ORDER BY Day";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$From", from);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            days.Add(reader.GetInt64(0));
        return days;
    }


    private static bool IsListedAsRounded(SqliteConnection connection, long symbolId, long day)
        => Scalar(connection, null, "SELECT 1 FROM DayCheckRounded WHERE SymbolId = $Id AND Day = $Day", ("$Id", symbolId), ("$Day", day)).HasValue;


    private static bool WasAsked(SqliteConnection connection, long symbolId, long day)
        => Scalar(connection, null, "SELECT 1 FROM DayCheckAsked WHERE SymbolId = $Id AND Day = $Day", ("$Id", symbolId), ("$Day", day)).HasValue;


    /// <summary>
    /// The very first candle of a higher interval begins before the first 1m candle (a listing at 13:50), so it is never derived
    /// from the 1m but keeps what the exchange gave at the time. After a correction of those minutes it is added up here
    /// (since 02-01-2027): the first 12h, 1d and 1w of a token that was split later kept the price of before the split.
    /// </summary>
    private static void DeriveFirstCandles(SqliteConnection connection, long symbolId, long firstMinute, long firstCorrected)
    {
        int oneMinute = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1m].Id;
        foreach (CryptoInterval interval in GlobalData.IntervalList)
        {
            long open = firstMinute - firstMinute % interval.Duration;
            long close = open + interval.Duration;
            if (open == firstMinute || firstCorrected >= close)
                continue;
            // With an older candle the 1m begins later than the coin, and then this one is not made of our minutes alone
            if (Scalar(connection, null, "SELECT OpenTime FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval ORDER BY OpenTime LIMIT 1",
                ("$Id", symbolId), ("$Interval", interval.Id)) != open)
                continue;

            int count = 0, decimals = 0;
            bool filled = false;
            decimal first = 0, high = decimal.MinValue, low = decimal.MaxValue, last = 0;
            double volume = 0;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Ticks, Open, High, Low, Close, Volume FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval " +
                    "AND OpenTime >= $From AND OpenTime < $To ORDER BY OpenTime";
                cmd.Parameters.AddWithValue("$Id", symbolId);
                cmd.Parameters.AddWithValue("$Interval", oneMinute);
                cmd.Parameters.AddWithValue("$From", firstMinute);
                cmd.Parameters.AddWithValue("$To", close);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    int ticks = reader.GetInt32(0);
                    decimal scale = (decimal)Scale[ticks & 15];
                    decimals = Math.Max(decimals, ticks & 15);
                    filled |= (ticks & 128) != 0;
                    if (count++ == 0)
                        first = reader.GetInt64(1) / scale;
                    high = Math.Max(high, reader.GetInt64(2) / scale);
                    low = Math.Min(low, reader.GetInt64(3) / scale);
                    last = reader.GetInt64(4) / scale;
                    volume += reader.GetDouble(5);
                }
            }
            if (count != close - firstMinute)
                continue;
            decimal factor = (decimal)Scale[decimals];
            Execute(connection, null, "UPDATE Candle SET Ticks = $Ticks, Open = $Open, High = $High, Low = $Low, Close = $Close, Volume = $Volume " +
                "WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime = $OpenTime",
                ("$Ticks", decimals | (filled ? 128 : 0)), ("$Open", (long)Math.Round(first * factor)), ("$High", (long)Math.Round(high * factor)),
                ("$Low", (long)Math.Round(low * factor)), ("$Close", (long)Math.Round(last * factor)), ("$Volume", volume),
                ("$Id", symbolId), ("$Interval", interval.Id), ("$OpenTime", open));
        }
    }


    private static bool IsReference(CryptoSymbol symbol) => symbol.Base is "BTC" or "XBT" or "ETH";


    private static long Day(DateTime utc) => CandleTime.AlignFromDateTime(utc, 1).Minutes / 1440;
    private static DateTime ToDate(long day) => new CandleTime((uint)(day * 1440)).ToDateTime();


    /// <summary>The first day to look at: from the last checked day on, or everything when it was not checked before</summary>
    private static long StartDay(SqliteConnection connection, long symbolId, long first)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT CheckedFrom, CheckedUpTo, Rules FROM DayCheckState WHERE SymbolId = $Id";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.GetInt64(2) != Rules || reader.GetInt64(0) > first)
            return first;
        return Math.Max(first, reader.GetInt64(1) + 1 - OverlapDays);
    }


    private static long LastMinute(SqliteConnection connection, long symbolId)
        => Scalar(connection, null, "SELECT OpenTime FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval ORDER BY OpenTime DESC LIMIT 1",
            ("$Id", symbolId), ("$Interval", GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1m].Id)) ?? 0;


    private static async Task<bool> CheckSymbolAsync(SqliteConnection connection, CryptoSymbol symbol, long symbolId, CryptoInterval interval1d,
        long start, long last, long first, DayCheckResult result, bool compareHigher)
    {
        Dictionary<long, DayTotal> exchange = [];
        Dictionary<long, (decimal High, decimal Low)> exact = [];
        symbol.ClearCandles();
        try
        {
            CandleTime from = new((uint)(start * 1440));
            CandleTime until = new((uint)(last * 1440));
            // Up to the end of the last day (since 02-01-2027): FetchFrom leaves its end out, so for one single day nothing was asked
            var (_, _, askedUpTo) = await symbol.Exchange.GetApiInstance().Candle.FetchFrom(symbol, interval1d, from, until + interval1d.Duration);
            foreach (CryptoCandle candle in symbol.GetSymbolInterval(interval1d.IntervalPeriod).CandleList.Values)
            {
                long day = candle.OpenTime.Minutes / 1440;
                if (day >= start && day <= last && candle.Volume > 0 && !candle.IsFilled)
                {
                    exchange[day] = new DayTotal((double)candle.High, (double)candle.Low, (double)candle.Close, (double)candle.Volume, 1);
                    exact[day] = (candle.High, candle.Low);
                }
            }
            // Nothing came back and the exchange did not say so for the whole stretch: not a right symbol, an unknown one
            if (exchange.Count == 0 && askedUpTo + interval1d.Duration <= until)
                return false;
        }
        finally
        {
            symbol.ClearCandles();
        }

        lock (connection)
        {
            //Dictionary<long, DayTotal> oneMinute = AddUp(connection, symbolId, CryptoIntervalPeriod.interval1m, start, last);
            // Since 02-01-2027 in one reading also per hour, and with the prices exactly as they are stored
            (Dictionary<long, OwnCandle> ownDays, Dictionary<long, OwnCandle> ownHours) = ReadOwnMinutes(connection, symbolId, start, last);
            Dictionary<long, DayTotal> oneMinute = ownDays.ToDictionary(p => p.Key, p => p.Value.Total);
            List<(long Day, DayProblem Problem, DayTotal? Stored)> wrong = [];
            foreach ((long day, DayTotal total) in exchange)
            {
                DayTotal? stored = oneMinute.TryGetValue(day, out DayTotal found) ? found : null;
                DayProblem problem = CandleUsability.Judge(stored, total);
                if (problem != DayProblem.None)
                    wrong.Add((day, problem, stored));
            }

            Dictionary<long, DayTotal> fiveMinutes = wrong.Count == 0 ? []
                : AddUp(connection, symbolId, CryptoIntervalPeriod.interval5m, wrong.Min(w => w.Day), wrong.Max(w => w.Day));

            using SqliteTransaction transaction = connection.BeginTransaction();
            // Only the days that were compared now (since 02-01-2027). Until then a wrong day the exchange gave no answer for
            // disappeared from the list without being judged, and a coin with one repaired day always looked right.
            //Execute(connection, transaction, "DELETE FROM DayCheckWrong WHERE SymbolId = $Id AND Day >= $From AND Day <= $To", ("$Id", symbolId), ("$From", start), ("$To", last));
            foreach (long day in exchange.Keys)
                Execute(connection, transaction, "DELETE FROM DayCheckWrong WHERE SymbolId = $Id AND Day = $Day", ("$Id", symbolId), ("$Day", day));
            foreach ((long day, DayProblem problem, DayTotal? stored) in wrong)
            {
                DayTotal? higher = fiveMinutes.TryGetValue(day, out DayTotal found) ? found : null;
                Execute(connection, transaction, "INSERT INTO DayCheckWrong (SymbolId, Day, Problem, Right5m, Stored, Exchange) VALUES ($Id, $Day, $Problem, $Right, $Stored, $Exchange)",
                    ("$Id", symbolId), ("$Day", day), ("$Problem", problem.ToString()),
                    ("$Right", CandleUsability.Judge(higher, exchange[day]) == DayProblem.None ? 1 : 0), ("$Stored", Describe(stored)), ("$Exchange", Describe(exchange[day])));
            }
            foreach ((long day, (decimal High, decimal Low) prices) in exact)
            {
                if (ownDays.TryGetValue(day, out OwnCandle? own) && own.Traded && CandleRounding.IsRoundedDay(own.TradedHigh, own.TradedLow, prices.High, prices.Low))
                    Execute(connection, transaction, "INSERT INTO DayCheckRounded (SymbolId, Day, Asked, Stored, Exchange) VALUES ($Id, $Day, 0, $Stored, $Exchange) " +
                        "ON CONFLICT(SymbolId, Day) DO UPDATE SET Stored = excluded.Stored, Exchange = excluded.Exchange",
                        ("$Id", symbolId), ("$Day", day), ("$Stored", Describe(oneMinute[day])), ("$Exchange", Describe(exchange[day])));
                else
                    Execute(connection, transaction, "DELETE FROM DayCheckRounded WHERE SymbolId = $Id AND Day = $Day", ("$Id", symbolId), ("$Day", day));
            }
            long checkedFrom = start == first ? first : Scalar(connection, transaction, "SELECT CheckedFrom FROM DayCheckState WHERE SymbolId = $Id", ("$Id", symbolId)) ?? start;
            long checkedUpTo = Math.Max(last, Scalar(connection, transaction, "SELECT CheckedUpTo FROM DayCheckState WHERE SymbolId = $Id", ("$Id", symbolId)) ?? 0);
            Execute(connection, transaction, "INSERT OR REPLACE INTO DayCheckState (SymbolId, CheckedFrom, CheckedUpTo, Rules) VALUES ($Id, $From, $UpTo, $Rules)",
                ("$Id", symbolId), ("$From", checkedFrom), ("$UpTo", checkedUpTo), ("$Rules", Rules));
            transaction.Commit();
            result.Days += exchange.Count;
            // Not after a repair: the corrected minutes only reach the higher intervals at the end of the run
            if (compareHigher)
                CompareHigher(connection, symbol, symbolId, ownDays, ownHours, start, last, result);
        }
        return true;
    }


    /// <summary>
    /// The stored 1h up to 1w next to the own 1m they should be made of (since 02-01-2027). The daily candles of BNB (Binance
    /// Spot) had lost their second decimal while the 1m was right, and of PNUT (HyperLiquid Perpetual) 18 hours of 06-01-2026
    /// were still flat after the 1m had been filled; of RED (Bybit Perpetual) only six weeks were too coarse. Nothing is asked for it: the symbol is derived again from the first
    /// such day on. A day that still differs after that is left as it is, and counted.
    /// <para>
    /// Never from before a day on which the 1m holds less trade than the candle above it: of Mexc the 1m of August and
    /// September 2026 is partly flat while its 5m and higher came from the exchange, and deriving those again would make them
    /// flat as well. Everything after the first day is derived, so one such day later on is enough to leave it.
    /// </para>
    /// </summary>
    private static void CompareHigher(SqliteConnection connection, CryptoSymbol symbol, long symbolId, Dictionary<long, OwnCandle> ownDays,
        Dictionary<long, OwnCandle> ownHours, long start, long last, DayCheckResult result)
    {
        // Deriving goes back to the start of the week, so that is where the comparison begins as well
        long week = GlobalData.IntervalList[^1].Duration / 1440;
        if (start % week != 0)
        {
            start -= start % week;
            (ownDays, ownHours) = ReadOwnMinutes(connection, symbolId, start, last);
        }
        HashSet<long> different = [];
        long lastPoorer = long.MinValue;
        foreach (CryptoInterval interval in GlobalData.IntervalList.Where(i => i.Duration >= 60))
        {
            Dictionary<long, OwnCandle> own = interval.Duration == 60 ? ownHours : interval.Duration == 1440 ? ownDays : [];
            if (own.Count == 0)
            {
                // The hours in order, so the last one gives the close
                foreach ((long hour, OwnCandle part) in ownHours.OrderBy(p => p.Key))
                {
                    long number = hour * 60 / interval.Duration;
                    if (!own.TryGetValue(number, out OwnCandle? whole))
                        own[number] = whole = new OwnCandle();
                    whole.Add(part);
                }
            }
            foreach ((long minute, ContentCheck.StoredCandle stored) in ContentCheck.ReadStored(connection, symbolId, interval.Id, start * 1440, (last + 1) * 1440 - 1))
            {
                if (!own.TryGetValue(minute / interval.Duration, out OwnCandle? made) || made.Count != interval.Duration)
                    continue;
                if (made.HoldsLessThan(stored))
                    lastPoorer = Math.Max(lastPoorer, minute / 1440);
                else if (!made.IsMadeInto(stored))
                    different.Add(minute / 1440);
            }
        }

        HashSet<long> before = [];
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT Day FROM DayCheckHigher WHERE SymbolId = $Id AND Day >= $From AND Day <= $To";
            cmd.Parameters.AddWithValue("$Id", symbolId);
            cmd.Parameters.AddWithValue("$From", start);
            cmd.Parameters.AddWithValue("$To", last);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                before.Add(reader.GetInt64(0));
        }
        foreach (long day in before.Except(different))
            Execute(connection, null, "DELETE FROM DayCheckHigher WHERE SymbolId = $Id AND Day = $Day", ("$Id", symbolId), ("$Day", day));
        //List<long> added = different.Except(before).ToList();
        //result.HigherKept += different.Count - added.Count;
        List<long> added = different.Except(before).Where(d => d - d % week > lastPoorer).ToList();
        result.HigherKept += different.Count(before.Contains);
        result.HigherNotSafe += different.Count - different.Count(before.Contains) - added.Count;
        if (added.Count == 0)
            return;
        foreach (long day in added)
            Execute(connection, null, "INSERT INTO DayCheckHigher (SymbolId, Day) VALUES ($Id, $Day)", ("$Id", symbolId), ("$Day", day));
        Program.MarkDeriveFrom(connection, symbol, added.Min() * 1440);
        result.HigherDays += added.Count;
        result.HigherSymbols++;
    }


    /// <summary>The stored 1m added up per day and per hour (the key is the number of the day or the hour)</summary>
    private static (Dictionary<long, OwnCandle> Days, Dictionary<long, OwnCandle> Hours) ReadOwnMinutes(SqliteConnection connection, long symbolId, long firstDay, long lastDay)
    {
        Dictionary<long, OwnCandle> days = [], hours = [];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT OpenTime, Ticks, High, Low, Close, Volume FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval " +
            "AND OpenTime >= $From AND OpenTime < $To ORDER BY OpenTime";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$Interval", GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1m].Id);
        cmd.Parameters.AddWithValue("$From", firstDay * 1440);
        cmd.Parameters.AddWithValue("$To", (lastDay + 1) * 1440);
        using var reader = cmd.ExecuteReader();
        OwnCandle day = new(), hour = new();
        long dayNumber = -1, hourNumber = -1;
        while (reader.Read())
        {
            long minute = reader.GetInt64(0);
            if (minute / 1440 != dayNumber)
                days[dayNumber = minute / 1440] = day = new OwnCandle();
            if (minute / 60 != hourNumber)
                hours[hourNumber = minute / 60] = hour = new OwnCandle();
            byte decimals = (byte)(reader.GetInt32(1) & 15);
            decimal high = Price(reader.GetInt32(2), decimals);
            decimal low = Price(reader.GetInt32(3), decimals);
            decimal close = Price(reader.GetInt32(4), decimals);
            double volume = reader.GetDouble(5);
            day.Add(high, low, close, volume);
            hour.Add(high, low, close, volume);
        }
        return (days, hours);
    }


    private static decimal Price(int ticks, byte decimals) => new(Math.Abs(ticks), 0, 0, ticks < 0, decimals);


    /// <summary>A candle added up from the own minutes</summary>
    private sealed class OwnCandle
    {
        public int Count { get; private set; }
        /// <summary>At least one minute with trades; only then <see cref="TradedHigh"/> and <see cref="TradedLow"/> say something</summary>
        public bool Traded { get; private set; }
        public decimal TradedHigh { get; private set; }
        public decimal TradedLow { get; private set; }
        private decimal _high, _low, _close;
        private double _volume;

        public void Add(decimal high, decimal low, decimal close, double volume)
        {
            _high = Count == 0 ? high : Math.Max(_high, high);
            _low = Count == 0 ? low : Math.Min(_low, low);
            _close = close;
            _volume += volume;
            Count++;
            // A minute without trades has no price of its own. At the start of a day it still shows the close of
            // the day before, which the daily candle does not count as a high or a low (Okx and Kucoin also send
            // such minutes themselves, so the flat bit does not tell).
            if (volume <= 0)
                return;
            TradedHigh = Traded ? Math.Max(TradedHigh, high) : high;
            TradedLow = Traded ? Math.Min(TradedLow, low) : low;
            Traded = true;
        }

        /// <summary>Adds a next candle made of minutes that follow on these</summary>
        public void Add(OwnCandle next)
        {
            _high = Count == 0 ? next._high : Math.Max(_high, next._high);
            _low = Count == 0 ? next._low : Math.Min(_low, next._low);
            _close = next._close;
            _volume += next._volume;
            Count += next.Count;
            if (!next.Traded)
                return;
            TradedHigh = Traded ? Math.Max(TradedHigh, next.TradedHigh) : next.TradedHigh;
            TradedLow = Traded ? Math.Min(TradedLow, next.TradedLow) : next.TradedLow;
            Traded = true;
        }

        /// <summary>Whether the stored higher candle has more trade than these minutes: then it knows more than they do</summary>
        public bool HoldsLessThan(ContentCheck.StoredCandle stored) => stored.Volume > _volume * 1.1;

        public DayTotal Total => new(Traded ? (double)TradedHigh : double.MinValue, Traded ? (double)TradedLow : double.MaxValue, (double)_close, _volume, Count);

        /// <summary>
        /// Whether a stored higher candle is made of these minutes. One the exchange gave itself does not count the flat
        /// minutes, so the high and low without those are right as well; and it opens at the first trade and not at the close
        /// of before (Kucoin Spot on nearly every day), so the open says nothing.
        /// </summary>
        public bool IsMadeInto(ContentCheck.StoredCandle stored)
            => (stored.High == _high || (Traded && stored.High == TradedHigh)) && (stored.Low == _low || (Traded && stored.Low == TradedLow)) && stored.Close == _close;
    }


    /// <summary>The stored candles of one interval added up per day</summary>
    private static Dictionary<long, DayTotal> AddUp(SqliteConnection connection, long symbolId, CryptoIntervalPeriod period, long firstDay, long lastDay)
    {
        Dictionary<long, DayTotal> result = [];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT OpenTime, Ticks, High, Low, Close, Volume FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval " +
            "AND OpenTime >= $From AND OpenTime < $To ORDER BY OpenTime";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$Interval", GlobalData.IntervalListPeriod[period].Id);
        cmd.Parameters.AddWithValue("$From", firstDay * 1440);
        cmd.Parameters.AddWithValue("$To", (lastDay + 1) * 1440);
        using var reader = cmd.ExecuteReader();
        long day = -1;
        double high = 0, low = 0, close = 0, volume = 0;
        int count = 0;
        while (reader.Read())
        {
            long current = reader.GetInt64(0) / 1440;
            if (current != day)
            {
                if (count > 0)
                    result[day] = new DayTotal(high, low, close, volume, count);
                day = current;
                high = double.MinValue;
                low = double.MaxValue;
                volume = 0;
                count = 0;
            }
            int ticks = reader.GetInt32(1);
            double scale = Scale[ticks & 15];
            double candleVolume = reader.GetDouble(5);
            close = reader.GetInt64(4) / scale;
            // A minute without trades has no price of its own. At the start of a day it still shows the close of
            // the day before, which the daily candle does not count as a high or a low (Okx and Kucoin also send
            // such minutes themselves, so the flat bit does not tell).
            if (candleVolume > 0)
            {
                high = Math.Max(high, reader.GetInt64(2) / scale);
                low = Math.Min(low, reader.GetInt64(3) / scale);
            }
            volume += candleVolume;
            count++;
        }
        if (count > 0)
            result[day] = new DayTotal(high, low, close, volume, count);
        return result;
    }

    private static readonly double[] Scale = Enumerable.Range(0, 16).Select(i => Math.Pow(10, i)).ToArray();


    /// <summary>The verdict over everything that is known of these symbols, also of the days an earlier run checked</summary>
    private static void Conclude(SqliteConnection connection, DayCheckResult result, List<(CryptoSymbol Symbol, long SymbolId)> done, long first)
    {
        Dictionary<string, List<DateTime>> wrong1m = [], wrong5m = [];
        HashSet<string> mustBeRight = [];
        DateTime newFrom = result.CheckedUtc.Date.AddDays(-OverlapDays);
        foreach ((CryptoSymbol symbol, long symbolId) in done.OrderBy(d => d.Symbol.Name, StringComparer.OrdinalIgnoreCase))
        {
            long oldest = ((Retention.Oldest1m(symbol)?.Minutes ?? 0) + 1439L) / 1440;
            int open = (int)(Scalar(connection, null, "SELECT COUNT(*) FROM DayCheckRounded WHERE SymbolId = $Id AND Day >= $From AND Asked = 0", ("$Id", symbolId), ("$From", first)) ?? 0);
            int tooOld = (int)(Scalar(connection, null, "SELECT COUNT(*) FROM DayCheckRounded WHERE SymbolId = $Id AND Day >= $From AND Asked = 0 AND Day < $Oldest",
                ("$Id", symbolId), ("$From", first), ("$Oldest", oldest)) ?? 0);
            result.RoundedOpen += open - tooOld;
            result.RoundedTooOld += tooOld;
            result.RoundedKept += (int)(Scalar(connection, null, "SELECT COUNT(*) FROM DayCheckRounded WHERE SymbolId = $Id AND Day >= $From AND Asked = 1", ("$Id", symbolId), ("$From", first)) ?? 0);
            if (open > 0)
                result.RoundedSymbols++;
            // Never answered: nothing is known, so it is no part of the verdict (the report names it)
            if (Scalar(connection, null, "SELECT COUNT(*) FROM DayCheckState WHERE SymbolId = $Id", ("$Id", symbolId)) == 0)
                continue;
            List<DateTime> days1m = [], days5m = [];
            DayCheckProblem? problem = null;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Day, Problem, Right5m, Stored, Exchange FROM DayCheckWrong w WHERE SymbolId = $Id AND Day >= $From " +
                    "AND " + NotAccepted + " ORDER BY Day";
                cmd.Parameters.AddWithValue("$Id", symbolId);
                cmd.Parameters.AddWithValue("$From", first);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    DateTime day = ToDate(reader.GetInt64(0));
                    bool right5m = reader.GetInt64(2) != 0;
                    days1m.Add(day);
                    if (!right5m)
                        days5m.Add(day);
                    problem ??= new DayCheckProblem { Symbol = symbol.Name, First = day, Example = $"{reader.GetString(3)} / {reader.GetString(4)}" };
                    problem.Last = day;
                    problem.Days++;
                    if (right5m)
                        problem.Right5m++;
                    string kind = reader.GetString(1);
                    problem.Kinds[kind] = problem.Kinds.GetValueOrDefault(kind) + 1;
                }
            }
            wrong1m[symbol.Name] = days1m;
            wrong5m[symbol.Name] = days5m;
            if (IsReference(symbol))
                mustBeRight.Add(symbol.Name);
            if (problem != null)
            {
                result.Problems.Add(problem);
                if (days1m.Any(d => d >= newFrom))
                    result.NewProblems++;
            }
            if (days1m.Any(d => d >= RunUntil))
                result.WrongAfterRun++;
        }
        result.Symbols = wrong1m.Count;
        result.OneMinute = CandleUsability.Determine(wrong1m, mustBeRight, RunFrom, RunUntil);
        result.FiveMinutes = CandleUsability.Determine(wrong5m, mustBeRight, RunFrom, RunUntil);
        result.ProblemSymbols = result.Problems.Count;
        result.Problems = result.Problems.OrderByDescending(p => p.Days - p.Right5m).ThenByDescending(p => p.Days).Take(MaxProblems).ToList();
    }


    private static string Describe(DayTotal? total)
        => total == null ? "-" : total.Value.Volume <= 0 ? "flat"
            : string.Format(CultureInfo.InvariantCulture, "H {0:0.########} L {1:0.########} C {2:0.########} V {3:0}", total.Value.High, total.Value.Low, total.Value.Close, total.Value.Volume);


    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }


    private static long? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar() is long l ? l : null;
    }
}


/// <summary>The outcome of the day check of one exchange, kept with its check and as the newest one in Report\usable</summary>
internal sealed class DayCheckResult
{
    public string Exchange { get; set; } = "";
    public DateTime CheckedUtc { get; set; }
    public DateTime RunFrom { get; set; }
    public DateTime RunUntil { get; set; }
    public bool Cancelled { get; set; }
    /// <summary>Symbols the verdict is about</summary>
    public int Symbols { get; set; }
    /// <summary>Days laid next to the exchange in this run</summary>
    public long Days { get; set; }
    /// <summary>Wrong days asked again as 1m, and the candles replaced by the ones of the exchange</summary>
    public int AskedAgain { get; set; }
    public long Corrected { get; set; }
    /// <summary>Days with prices that lost decimals asked again as 1m, and the candles that got them back (not in <see cref="Corrected"/>)</summary>
    public int RoundedAsked { get; set; }
    public long Rounded { get; set; }
    /// <summary>Such days that wait for a next run, and the symbols with a day that was not asked yet</summary>
    public int RoundedOpen { get; set; }
    public int RoundedSymbols { get; set; }
    /// <summary>Such days the exchange no longer has as 1m</summary>
    public int RoundedTooOld { get; set; }
    /// <summary>Such days of which every minute is the one of the exchange, which rounds its own 1m</summary>
    public int RoundedKept { get; set; }
    /// <summary>Days of which a stored candle of 1h up to 1w was not made of the own 1m, derived again in this run</summary>
    public int HigherDays { get; set; }
    public int HigherSymbols { get; set; }
    /// <summary>Days that still differ after they were derived again in an earlier run</summary>
    public int HigherKept { get; set; }
    /// <summary>Days left as they are: from there on a part of the 1m holds less trade than the higher candles</summary>
    public int HigherNotSafe { get; set; }
    public UsableResult OneMinute { get; set; } = new();
    public UsableResult FiveMinutes { get; set; } = new();
    /// <summary>Symbols with a wrong day in the last days: something that went wrong now</summary>
    public int NewProblems { get; set; }
    /// <summary>Symbols with a wrong day after the period of the standard run</summary>
    public int WrongAfterRun { get; set; }
    /// <summary>All symbols with a wrong day; <see cref="Problems"/> holds the worst of them</summary>
    public int ProblemSymbols { get; set; }
    public List<DayCheckProblem> Problems { get; set; } = [];
    /// <summary>The exchange gave no daily candles for these</summary>
    public List<string> NotAnswered { get; set; } = [];

    public bool Usable => !Cancelled && Symbols > 0 && (OneMinute.Usable || FiveMinutes.Usable);


    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>The newest verdict per exchange: &lt;candles&gt;\CandleSync\Report\usable\&lt;exchange&gt;.json</summary>
    public static string Folder(string candleFolder) => Path.Combine(SyncReport.ReportFolder(candleFolder), "usable");

    public void Save(string candleFolder)
    {
        Directory.CreateDirectory(Folder(candleFolder));
        File.WriteAllText(Path.Combine(Folder(candleFolder), Exchange + ".json"), JsonSerializer.Serialize(this, JsonOptions));
    }

    public static DayCheckResult? Load(string candleFolder, string exchange)
    {
        string path = Path.Combine(Folder(candleFolder), exchange + ".json");
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<DayCheckResult>(File.ReadAllText(path), JsonOptions) : null;
        }
        catch
        {
            return null;
        }
    }
}


internal sealed class DayCheckProblem
{
    public string Symbol { get; set; } = "";
    public DateTime First { get; set; }
    public DateTime Last { get; set; }
    public int Days { get; set; }
    /// <summary>Of those days the ones that are right in the 5m</summary>
    public int Right5m { get; set; }
    public Dictionary<string, int> Kinds { get; set; } = [];
    /// <summary>The first wrong day: what the database adds up to / the daily candle of the exchange</summary>
    public string Example { get; set; } = "";
}
