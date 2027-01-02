using System.Globalization;
using System.Text.Json;

using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CandleSync;

/// <summary>
/// What the database holds after the sync, per symbol and per interval, measured on the candle file
/// itself and not taken from what the fetch reported. Done right after a symbol is saved, on the same
/// connection: a count per interval over the primary key (about 0.2 s per symbol).
/// <para>
/// The fetch only holds the new part of a symbol in memory (from the previous sync up to now), so the
/// history is counted on disk. The window is --from up to the moment of the sync; older candles of the
/// higher intervals (from before --from) are not looked at, the emulator never replays them.
/// </para>
/// </summary>
internal sealed class ExchangeCheck
{
    public string Exchange { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime FinishedUtc { get; set; }
    public DateTime FromUtc { get; set; }
    public DateTime UntilUtc { get; set; }
    public int Total { get; set; }
    public int Done { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    public bool HasFundingHistory { get; set; }
    /// <summary>Symbols with missing candles after the sync that the repair round could not take this time (see RepairLimit)</summary>
    public int RepairPostponed { get; set; }
    public List<SymbolCheck> Symbols { get; set; } = [];
    public List<LeftOutSymbol> LeftOut { get; set; } = [];
    /// <summary>The sample of stored candles laid next to the exchange (ContentCheck, since 02-12-2026); null in older checks</summary>
    public ContentResult? Content { get; set; }
    /// <summary>Every day laid next to the daily candle of the exchange (DayCheck, since 01-01-2027); null in older checks</summary>
    public DayCheckResult? DayCheck { get; set; }
    /// <summary>Symbols whose higher intervals were derived again after a correction of the 1m, and those that still have to be (since 02-01-2027)</summary>
    public int? DerivedAgain { get; set; }
    public int? NotDerived { get; set; }
    /// <summary>
    /// The local start of the run this sync belongs to: the start of candle-sync-all (--run), or the
    /// start of this sync itself when it ran on its own. The report has one page per run.
    /// </summary>
    public DateTime? RunStartedLocal { get; set; }


    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>The run stamp candle-sync-all passes with --run (sortable, independent of the regional date format)</summary>
    public const string RunStampFormat = "yyyyMMddHHmmss";
    /// <summary>The name of the data folder, page and log copy of one run</summary>
    public const string RunNameFormat = "yyyy-MM-dd_HHmmss";
    /// <summary>The name of the data folder of one day, from before 30-11-2026 when the report had a page per day</summary>
    public const string DayNameFormat = "yyyy-MM-dd";

    public static bool TryParseRunStamp(string? text, out DateTime localStart)
        => DateTime.TryParseExact(text, RunStampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out localStart);

    public static string RunName(DateTime localStart) => localStart.ToString(RunNameFormat, CultureInfo.InvariantCulture);

    /// <summary>The folder of the report data of one run (or of one day, the older pages): &lt;candles&gt;\CandleSync\Report\data\&lt;name&gt;</summary>
    public static string DataFolder(string candleFolder, string name)
        => Path.Combine(SyncReport.ReportFolder(candleFolder), "data", name);

    /// <summary>The folder of the report data of one day: &lt;candles&gt;\CandleSync\Report\data\yyyy-MM-dd</summary>
    public static string DayFolder(string candleFolder, DateTime localDay)
        => Path.Combine(SyncReport.ReportFolder(candleFolder), "data", localDay.ToString("yyyy-MM-dd"));


    public void Save(string candleFolder)
    {
        RunStartedLocal ??= StartedUtc.ToLocalTime();
        string folder = DataFolder(candleFolder, RunName(RunStartedLocal.Value));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, Exchange + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }


    public static ExchangeCheck? Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<ExchangeCheck>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}


internal sealed class SymbolCheck
{
    public string Name { get; set; } = "";
    public string Instrument { get; set; } = "";
    public DateTime? First1m { get; set; }
    public DateTime? Last1m { get; set; }
    /// <summary>1m candles filled flat (a minute without a trade)</summary>
    public long Filled1m { get; set; }
    /// <summary>Minutes between the last 1m candle and the last complete minute at the sync</summary>
    public long LagMinutes { get; set; }
    public int? FundingCount { get; set; }
    public DateTime? FundingLast { get; set; }
    public List<IntervalCheck> Intervals { get; set; } = [];
    public string? Error { get; set; }

    /// <summary>Set when the repair round fetched this symbol again: from where, and what was missing before it</summary>
    public DateTime? RepairFrom { get; set; }
    public long? MissingBeforeRepair { get; set; }

    /// <summary>
    /// The targeted second look at the holes inside the 1m series (GapRecheck): how many holes and
    /// minutes, how many candles the exchange did deliver on that second request, how many minutes
    /// stayed empty and were filled flat, and how many holes were left for the next run
    /// </summary>
    public int? RecheckGaps { get; set; }
    public long? RecheckMinutes { get; set; }
    public long? RecheckCandlesBack { get; set; }
    public long? RecheckFlatFilled { get; set; }
    public int? RecheckNotAsked { get; set; }
    /// <summary>Holes inside a period the exchange had already answered, filled flat without a new request</summary>
    public int? RecheckAnswered { get; set; }
    /// <summary>The page requests the second look used (since 02-12-2026)</summary>
    public int? RecheckRequests { get; set; }

    /// <summary>
    /// The first day with trades since --from, when the 1m starts more than a day after it (EarlyHistory,
    /// since 01-01-2027); null when the 1m is there from the first trade on
    /// </summary>
    public DateTime? TradedSince { get; set; }
    /// <summary>The lowest interval that covers that stretch instead of 1m, and its first candle</summary>
    public string? InsteadOf1m { get; set; }
    public DateTime? InsteadOf1mFrom { get; set; }

    public long Missing => Intervals.Sum(i => i.Missing);
}


internal sealed class IntervalCheck
{
    public string Interval { get; set; } = "";
    public long Expected { get; set; }
    public long Count { get; set; }
    public long Missing => Math.Max(0, Expected - Count);
    public DateTime? ExpectedFirst { get; set; }
    public DateTime? ExpectedLast { get; set; }
    public DateTime? Last { get; set; }
    /// <summary>The first gaps (at most <see cref="SyncCheck.MaxGaps"/>), each from..to inclusive</summary>
    public List<CandleGap> Gaps { get; set; } = [];
}


internal sealed class CandleGap
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public long Candles { get; set; }
}


/// <summary>A symbol the database holds 1m of, but which was not synced (delisted, product or quote switched off)</summary>
internal sealed class LeftOutSymbol
{
    public string Instrument { get; set; } = "";
    public string? Name { get; set; }
    public DateTime? First1m { get; set; }
    public DateTime? Last1m { get; set; }
}


internal static class SyncCheck
{
    public const int MaxGaps = 20;


    private static long AlignDown(long minutes, long duration) => minutes - minutes % duration;
    private static long AlignUp(long minutes, long duration) => minutes % duration == 0 ? minutes : minutes - minutes % duration + duration;
    private static DateTime ToDate(long minutes) => new CandleTime((uint)minutes).ToDateTime();


    /// <summary>
    /// Measures one symbol. The 1m candles are the source: from the first 1m candle in the window to the
    /// last complete minute it has, every interval must hold every candle that fits completely inside
    /// that range. A missing candle is listed as a gap; a 1m series that ends before the sync moment is
    /// reported as lag (a coin that stopped trading, or a fetch that did not get through).
    /// </summary>
    public static SymbolCheck Check(SqliteConnection connection, CryptoSymbol symbol, DateTime fromUtc, DateTime untilUtc, bool fundingHistory)
    {
        SymbolCheck result = new() { Name = symbol.Name, Instrument = symbol.ExchangeName };
        try
        {
            long? symbolId = Scalar(connection, "SELECT SymbolId FROM Symbol WHERE ExchangeName = $Key", ("$Key", symbol.ExchangeName));
            if (symbolId == null)
            {
                result.Error = "not in the Symbol table of the candle database";
                return result;
            }

            long fromMinutes = CandleTime.AlignFromDateTime(fromUtc, 1).Minutes;
            // The minute in progress at the sync is not complete yet
            long lastCompleteMinute = CandleTime.AlignFromDateTime(untilUtc, 1).Minutes - 1;
            int oneMinuteId = GlobalData.IntervalList[0].Id;

            long first1m, last1m;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT MIN(OpenTime), MAX(OpenTime), SUM((Ticks >> 7) & 1) FROM Candle " +
                    "WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime >= $From";
                cmd.Parameters.AddWithValue("$Id", symbolId.Value);
                cmd.Parameters.AddWithValue("$Interval", oneMinuteId);
                cmd.Parameters.AddWithValue("$From", fromMinutes);
                using var reader = cmd.ExecuteReader();
                reader.Read();
                if (reader.IsDBNull(0))
                {
                    result.Error = "no 1m candles in the window";
                    return result;
                }
                first1m = reader.GetInt64(0);
                last1m = reader.GetInt64(1);
                result.Filled1m = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
            }
            result.First1m = ToDate(first1m);
            result.Last1m = ToDate(last1m);
            result.LagMinutes = Math.Max(0, lastCompleteMinute - last1m);
            if (TableExists(connection, "EarlyHistoryState"))
                EarlyHistory.AddTo(connection, symbolId.Value, first1m, result);
            // The exchange delivers up to the moment the symbol is fetched, a few minutes after the sync
            // moment, but the higher intervals are derived up to the sync moment only: 1m after it does
            // not count, or the candle of every interval that straddles the sync moment shows as a gap
            if (last1m > lastCompleteMinute)
                last1m = lastCompleteMinute;

            foreach (CryptoInterval interval in GlobalData.IntervalList)
            {
                long duration = interval.Duration;
                long expectedFirst = AlignUp(first1m, duration);
                // The last candle of this interval that lies completely inside the 1m that is there
                long expectedLast = AlignDown(last1m + 1, duration) - duration;
                IntervalCheck check = new() { Interval = interval.Name };
                result.Intervals.Add(check);

                long? last = Scalar(connection, "SELECT MAX(OpenTime) FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval",
                    ("$Id", symbolId.Value), ("$Interval", interval.Id));
                check.Last = last.HasValue ? ToDate(last.Value) : null;
                if (expectedLast < expectedFirst)
                    continue;

                check.ExpectedFirst = ToDate(expectedFirst);
                check.ExpectedLast = ToDate(expectedLast);
                check.Expected = (expectedLast - expectedFirst) / duration + 1;
                check.Count = Scalar(connection, "SELECT COUNT(*) FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval " +
                    "AND OpenTime BETWEEN $First AND $Last",
                    ("$Id", symbolId.Value), ("$Interval", interval.Id), ("$First", expectedFirst), ("$Last", expectedLast)) ?? 0;
                if (check.Count < check.Expected)
                    FindGaps(connection, symbolId.Value, interval.Id, duration, expectedFirst, expectedLast, check);
            }

            if (fundingHistory && TableExists(connection, "Funding"))
            {
                long fromMs = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*), MAX(FundingTime) FROM Funding WHERE SymbolId = $Id AND FundingTime >= $From";
                cmd.Parameters.AddWithValue("$Id", symbolId.Value);
                cmd.Parameters.AddWithValue("$From", fromMs);
                using var reader = cmd.ExecuteReader();
                reader.Read();
                result.FundingCount = (int)reader.GetInt64(0);
                if (!reader.IsDBNull(1))
                    result.FundingLast = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)).UtcDateTime;
            }
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }
        return result;
    }


    /// <summary>The holes between expectedFirst and expectedLast, at most <see cref="MaxGaps"/>.</summary>
    private static void FindGaps(SqliteConnection connection, long symbolId, int intervalId, long duration,
        long expectedFirst, long expectedLast, IntervalCheck check)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT OpenTime FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval " +
            "AND OpenTime BETWEEN $First AND $Last ORDER BY OpenTime";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$Interval", intervalId);
        cmd.Parameters.AddWithValue("$First", expectedFirst);
        cmd.Parameters.AddWithValue("$Last", expectedLast);
        using var reader = cmd.ExecuteReader();

        long expected = expectedFirst;
        while (reader.Read() && check.Gaps.Count < MaxGaps)
        {
            long openTime = reader.GetInt64(0);
            if (openTime > expected)
                AddGap(check, expected, openTime - duration, duration);
            expected = openTime + duration;
        }
        if (check.Gaps.Count < MaxGaps && expected <= expectedLast)
            AddGap(check, expected, expectedLast, duration);
    }


    private static void AddGap(IntervalCheck check, long from, long to, long duration)
        => check.Gaps.Add(new CandleGap { From = ToDate(from), To = ToDate(to), Candles = (to - from) / duration + 1 });


    /// <summary>The symbols with 1m in the database that were not synced, with their first and last 1m candle.</summary>
    public static List<LeftOutSymbol> LeftOut(SqliteConnection connection, IEnumerable<string> instruments)
    {
        List<LeftOutSymbol> result = [];
        int oneMinuteId = GlobalData.IntervalList[0].Id;
        foreach (string instrument in instruments.Order())
        {
            LeftOutSymbol item = new() { Instrument = instrument };
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT s.Name, (SELECT MAX(c.OpenTime) FROM Candle c WHERE c.SymbolId = s.SymbolId AND c.IntervalId = $Interval), " +
                "(SELECT MIN(c.OpenTime) FROM Candle c WHERE c.SymbolId = s.SymbolId AND c.IntervalId = $Interval) " +
                "FROM Symbol s WHERE s.ExchangeName = $Key";
            cmd.Parameters.AddWithValue("$Key", instrument);
            cmd.Parameters.AddWithValue("$Interval", oneMinuteId);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                item.Name = reader.IsDBNull(0) ? null : reader.GetString(0);
                item.Last1m = reader.IsDBNull(1) ? null : ToDate(reader.GetInt64(1));
                item.First1m = reader.IsDBNull(2) ? null : ToDate(reader.GetInt64(2));
            }
            result.Add(item);
        }
        return result;
    }


    private static bool TableExists(SqliteConnection connection, string table)
        => Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $Key", ("$Key", table)) > 0;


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
