using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CandleSync;

/// <summary>
/// The check of what the candles say, next to the check of how many there are (<see cref="SyncCheck"/>).
/// Until 02-12-2026 nothing ever compared a stored candle with the exchange: a count is complete just as
/// well when a week is filled flat on one price, or when the quarterly contract stands where the perpetual
/// should (Okx BTC-USDT flat from 02-09 up to 31-10-2026, Binance Perpetual BTCUSDT from 26-06 up to
/// 30-07-2026, both found by hand on 02-12-2026).
/// <para>
/// After every run a sample of symbols is asked again for a few pages within the history the exchange still
/// keeps: the reference symbols (BTC, ETH) every run, and a share of the others in turn. Every candle of the
/// exchange is laid next to the stored one. A missing candle, a flat filled minute in which the exchange
/// has a trade, or prices or volume that differ are replaced by the exchange's candle, and the higher
/// intervals are derived again from there the next run (DeriveFrom). The 1h candles of those pages are laid
/// next to the 1m they are made of.
/// </para>
/// <para>
/// The flat runs of an hour or more of the reference symbols are looked up as well. When the exchange has
/// trades at the start of such a run, every flat row of that run is removed (only flat rows, nothing it
/// received): the run becomes a hole again, and the repair round of the next run asks it page by page.
/// </para>
/// <para>
/// Since 02-01-2027 a candle with prices that lost decimals is replaced as well (<see cref="CandleRounding"/>), although
/// it is far within the tolerance. Those are counted apart: nothing was wrong enough to matter for a run.
/// </para>
/// </summary>
internal static class ContentCheck
{
    /// <summary>Every run this many of the other symbols, in turn</summary>
    private const int RotatingSymbols = 8;
    /// <summary>Pages asked per symbol</summary>
    private const int PagesPerSymbol = 2;
    /// <summary>The newest minutes are left out: a late trade still changes them on some exchanges</summary>
    private const int SettleMinutes = 60;
    /// <summary>A flat run of the reference symbols this long or longer is looked at</summary>
    private const int FlatRunMinutes = 60;
    /// <summary>Prices that differ by more than this percentage count as different</summary>
    private const double PriceTolerancePercentage = 0.1;
    /// <summary>Volumes that differ by more than this percentage count as different</summary>
    private const double VolumeTolerancePercentage = 10;
    /// <summary>At most this many examples go into the report</summary>
    private const int MaxFindings = 30;


    public static async Task<ContentResult> RunAsync(SqliteConnection connection, ExchangeCheck check, DateTime fromDate, DateTime untilUtc,
        CancellationToken cancellationToken)
    {
        ContentResult result = new();
        if (!ExchangeBase.ExchangeOptions.ContinuousMarket)
            return result;

        long fromMinutes = CandleTime.AlignFromDateTime(fromDate, 1).Minutes;
        long lastMinute = CandleTime.AlignFromDateTime(untilUtc, 1).Minutes - 1 - SettleMinutes;
        int pageSize = ExchangeBase.ExchangeOptions.CandleLimit;

        List<CryptoSymbol> symbols = check.Symbols.Where(s => s.Error == null && s.Last1m.HasValue)
            .Select(s => GlobalData.ActiveExchange!.SymbolListName.TryGetValue(s.Name, out CryptoSymbol? symbol) ? symbol : null)
            .OfType<CryptoSymbol>().OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
        List<CryptoSymbol> reference = symbols.Where(IsReference).ToList();
        List<CryptoSymbol> others = symbols.Where(s => !IsReference(s)).ToList();
        List<CryptoSymbol> sample = [.. reference];
        if (others.Count > 0)
        {
            // In turn: another share every day, so in a few weeks every symbol has been looked at
            int step = Math.Max(1, others.Count / RotatingSymbols);
            int offset = DateTime.UtcNow.DayOfYear % step;
            for (int i = offset; i < others.Count && sample.Count < reference.Count + RotatingSymbols; i += step)
                sample.Add(others[i]);
        }

        ICandle candleApi = GlobalData.ActiveExchange!.GetApiInstance().Candle;
        using IDisposable client = GlobalData.ActiveExchange!.GetApiInstance().GetClient();
        foreach (CryptoSymbol symbol in sample)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            long? symbolId = SymbolId(connection, symbol);
            if (symbolId == null)
                continue;

            long first = fromMinutes;
            CandleTime? oldest = Retention.Oldest1m(symbol);
            if (oldest.HasValue && oldest.Value.Minutes > first)
                first = oldest.Value.Minutes;
            // Only within the symbol's own series: a page before its first candle would put an island of
            // candles there, and the hole up to the series a later repair would have to walk
            DateTime? first1m = check.Symbols.FirstOrDefault(s => s.Name == symbol.Name)?.First1m;
            if (first1m.HasValue && CandleTime.AlignFromDateTime(first1m.Value, 1).Minutes > first)
                first = CandleTime.AlignFromDateTime(first1m.Value, 1).Minutes;
            if (first + pageSize > lastMinute)
                continue;
            result.Symbols++;
            long? firstCorrected = null;

            // The pages: at random places, and at the start of every long flat run of a reference symbol
            List<long> pages = [];
            for (int i = 0; i < PagesPerSymbol; i++)
                pages.Add(first + Random.Shared.NextInt64(lastMinute - pageSize - first));
            List<(long From, long Minutes)> flatRuns = IsReference(symbol) ? FlatRuns(connection, symbolId.Value, fromMinutes, lastMinute) : [];
            foreach ((long runFrom, long runMinutes) in flatRuns)
            {
                bool checkable = runFrom >= first && runFrom + 1 <= lastMinute;
                result.FlatRuns.Add(new FlatRun { Symbol = symbol.Name, From = new CandleTime((uint)runFrom).ToDateTime(), Minutes = runMinutes, Checkable = checkable });
            }

            foreach (long pageFrom in pages)
            {
                Status?.Invoke($"Content check: {symbol.Name} {new CandleTime((uint)pageFrom).ToDateTime():yyyy-MM-dd HH:mm}…");
                long? corrected = await ComparePageAsync(connection, candleApi, client, symbol, symbolId.Value, pageFrom, Math.Min(pageFrom + pageSize - 1, lastMinute), result);
                if (corrected.HasValue && (!firstCorrected.HasValue || corrected.Value < firstCorrected.Value))
                    firstCorrected = corrected;
                if (cancellationToken.IsCancellationRequested)
                    break;
            }

            // A long flat run: one page at its start says whether the exchange had trades in it
            foreach (FlatRun run in result.FlatRuns.Where(r => r.Symbol == symbol.Name && r.Checkable).Take(5))
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                long runFrom = CandleTime.AlignFromDateTime(run.From, 1).Minutes;
                long traded = await TradedMinutesAsync(candleApi, client, symbol, runFrom, Math.Min(runFrom + Math.Min(pageSize, run.Minutes) - 1, lastMinute));
                run.TradedAtStart = traded;
                if (traded > 0)
                {
                    run.Removed = RemoveFlatRun(connection, symbolId.Value, runFrom, runFrom + run.Minutes - 1);
                    result.FlatRemoved += run.Removed;
                    if (!firstCorrected.HasValue || runFrom < firstCorrected.Value)
                        firstCorrected = runFrom;
                }
            }

            if (firstCorrected.HasValue)
                Program.MarkDeriveFrom(connection, symbol, firstCorrected.Value);
        }

        GlobalData.AddTextToLogTab($"CandleSync: content check {result.Symbols} symbol(s), {result.Pages} page(s), {result.Compared:N0} candle(s) compared: " +
            $"{result.Missing:N0} missing, {result.FlatButTraded:N0} flat with a trade, {result.Different:N0} different, {result.Corrected:N0} corrected, {result.Rounded:N0} too coarse and replaced, " +
            $"{result.Extra:N0} the exchange does not have; 1h {result.HourDifferent} of {result.HourChecked} different; " +
            $"{result.FlatRuns.Count} flat run(s) of {FlatRunMinutes}+ minutes, {result.FlatRemoved:N0} flat minute(s) removed");
        return result;
    }


    /// <summary>The status line of the console, set by the caller</summary>
    public static Action<string>? Status { get; set; }


    private static bool IsReference(CryptoSymbol symbol)
        => symbol.Base is "BTC" or "XBT" or "ETH";


    /// <summary>
    /// Asks one page and lays it next to the database. Returns the first minute that was corrected, if any.
    /// </summary>
    internal static async Task<long?> ComparePageAsync(SqliteConnection connection, ICandle candleApi, IDisposable client, CryptoSymbol symbol,
        long symbolId, long pageFrom, long pageTo, ContentResult result)
    {
        CryptoInterval interval1m = GlobalData.IntervalList[0];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval1m.IntervalPeriod);
        symbol.ClearCandles();
        try
        {
            var (success, count, _) = await candleApi.GetCandlesForInterval(client, symbol, interval1m, new CandleTime((uint)pageFrom));
            if (!success)
            {
                result.Failed++;
                return null;
            }
            result.Pages++;

            Dictionary<long, StoredCandle> stored = ReadStored(connection, symbolId, interval1m.Id, pageFrom, pageTo);
            HashSet<long> exchangeMinutes = [];
            Dictionary<long, decimal> closes = [];
            long rounded = 0;
            long? firstCorrected = null;
            foreach (CandleTime key in symbolInterval.CandleList.Keys.ToList())
            {
                CryptoCandle candle = symbolInterval.CandleList[key];
                long minute = key.Minutes;
                if (minute < pageFrom || minute > pageTo)
                {
                    symbolInterval.CandleList.Remove(key);
                    continue;
                }
                exchangeMinutes.Add(minute);
                closes[minute] = candle.Close;
                result.Compared++;

                string? kind = null;
                string database = "-";
                if (!stored.TryGetValue(minute, out StoredCandle row))
                {
                    kind = "missing";
                    result.Missing++;
                }
                else
                {
                    database = row.Describe();
                    if (row.IsFilled && candle.Volume > 0)
                    {
                        kind = "flat";
                        result.FlatButTraded++;
                    }
                    else if (Differs(row.Open, candle.Open) || Differs(row.High, candle.High) || Differs(row.Low, candle.Low)
                        || Differs(row.Close, candle.Close) || DiffersVolume(row.Volume, (double)candle.Volume))
                    {
                        kind = "different";
                        result.Different++;
                    }
                    else if (CandleRounding.IsRoundedCandle((row.Open, row.High, row.Low, row.Close), (candle.Open, candle.High, candle.Low, candle.Close)))
                    {
                        // Stays in the list, so it is saved; no finding, the report only counts these
                        rounded++;
                        if (!firstCorrected.HasValue || minute < firstCorrected.Value)
                            firstCorrected = minute;
                        continue;
                    }
                }

                if (kind == null)
                {
                    symbolInterval.CandleList.Remove(key);
                    continue;
                }
                if (!firstCorrected.HasValue || minute < firstCorrected.Value)
                    firstCorrected = minute;
                if (result.Findings.Count < MaxFindings)
                    result.Findings.Add(new ContentFinding
                    {
                        Symbol = symbol.Name,
                        Minute = key.ToDateTime(),
                        Kind = kind,
                        Database = database,
                        Exchange = $"O {candle.Open} H {candle.High} L {candle.Low} C {candle.Close} V {candle.Volume:0.##}",
                    });
            }

            // A real candle with volume the exchange does not have, in a page that was not full: only counted
            if (count < ExchangeBase.ExchangeOptions.CandleLimit)
            {
                // Not the last minute (since 02-01-2027): BloFin leaves that one out of every page, so none of its days was ever accepted
                //result.Extra += stored.Count(p => !exchangeMinutes.Contains(p.Key) && !p.Value.IsFilled && p.Value.Volume > 0);
                result.Extra += stored.Count(p => p.Key != pageTo && !exchangeMinutes.Contains(p.Key) && !p.Value.IsFilled && p.Value.Volume > 0);
            }

            // The flat minutes the exchange does not send hold the close of the minute before them, rounded just as well
            foreach ((long minute, StoredCandle row) in stored.Where(p => p.Value.IsFilled && !exchangeMinutes.Contains(p.Key)).OrderBy(p => p.Key))
            {
                if (!closes.TryGetValue(minute - 1, out decimal close))
                    continue;
                closes[minute] = row.Close;
                if (!CandleRounding.IsRounded(row.Close, close))
                    continue;
                closes[minute] = close;
                CandleTime openTime = new((uint)minute);
                symbolInterval.CandleList.Add(openTime, new CryptoCandle
                {
                    OpenTime = openTime,
                    TickDecimals = CryptoCandle.FitTickDecimals(symbol.PriceDecimals, close, close, close, close),
                    Open = close,
                    High = close,
                    Low = close,
                    Close = close,
                    Volume = 0,
                    IsFilled = true,
                });
                rounded++;
                if (!firstCorrected.HasValue || minute < firstCorrected.Value)
                    firstCorrected = minute;
            }

            result.Rounded += rounded;
            if (symbolInterval.CandleList.Count > 0)
            {
                //result.Corrected += symbolInterval.CandleList.Count;
                result.Corrected += symbolInterval.CandleList.Count - rounded;
                CandleDatabase.SaveCandlesForSymbolInterval(connection, symbol, symbolInterval);
            }

            CompareHours(connection, symbolId, pageFrom, pageTo, result);
            return firstCorrected;
        }
        catch (Exception ex)
        {
            result.Failed++;
            GlobalData.AddTextToLogTab($"CandleSync: content check {symbol.Name} {new CandleTime((uint)pageFrom).ToDateTime():yyyy-MM-dd HH:mm} FAILED ({ex.Message})");
            return null;
        }
        finally
        {
            symbol.ClearCandles();
        }
    }


    /// <summary>The number of minutes with volume the exchange has between <paramref name="from"/> and <paramref name="to"/></summary>
    private static async Task<long> TradedMinutesAsync(ICandle candleApi, IDisposable client, CryptoSymbol symbol, long from, long to)
    {
        CryptoInterval interval1m = GlobalData.IntervalList[0];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval1m.IntervalPeriod);
        symbol.ClearCandles();
        try
        {
            var (success, _, _) = await candleApi.GetCandlesForInterval(client, symbol, interval1m, new CandleTime((uint)from));
            if (!success)
                return 0;
            return symbolInterval.CandleList.Count(p => p.Key.Minutes >= from && p.Key.Minutes <= to && p.Value.Volume > 0);
        }
        catch (Exception)
        {
            return 0;
        }
        finally
        {
            symbol.ClearCandles();
        }
    }


    /// <summary>
    /// The 1h candles that lie wholly inside the page, laid next to the 1m they are made of (first open, highest
    /// high, lowest low, last close, summed volume).
    /// </summary>
    private static void CompareHours(SqliteConnection connection, long symbolId, long pageFrom, long pageTo, ContentResult result)
    {
        CryptoInterval? interval1h = GlobalData.IntervalList.FirstOrDefault(i => i.IntervalPeriod == CryptoIntervalPeriod.interval1h);
        if (interval1h == null)
            return;
        long hourFrom = (pageFrom + 59) / 60 * 60;
        if (hourFrom + 59 > pageTo)
            return;
        long hourTo = (pageTo + 1) / 60 * 60 - 60;
        Dictionary<long, StoredCandle> hours = ReadStored(connection, symbolId, interval1h.Id, hourFrom, hourTo);
        Dictionary<long, StoredCandle> minutes = ReadStored(connection, symbolId, GlobalData.IntervalList[0].Id, hourFrom, hourTo + 59);
        for (long hour = hourFrom; hour <= hourTo; hour += 60)
        {
            List<StoredCandle> parts = [];
            for (long minute = hour; minute < hour + 60; minute++)
            {
                if (minutes.TryGetValue(minute, out StoredCandle part))
                    parts.Add(part);
            }
            if (parts.Count < 60 || !hours.TryGetValue(hour, out StoredCandle stored))
                continue;
            result.HourChecked++;
            if (Differs(stored.Open, parts[0].Open) || Differs(stored.High, parts.Max(p => p.High)) || Differs(stored.Low, parts.Min(p => p.Low))
                || Differs(stored.Close, parts[^1].Close) || DiffersVolume(stored.Volume, parts.Sum(p => p.Volume)))
                result.HourDifferent++;
        }
    }


    private static bool Differs(decimal a, decimal b)
    {
        decimal largest = Math.Max(Math.Abs(a), Math.Abs(b));
        return largest > 0 && (double)(Math.Abs(a - b) / largest) * 100 > PriceTolerancePercentage;
    }


    private static bool DiffersVolume(double a, double b)
    {
        double largest = Math.Max(Math.Abs(a), Math.Abs(b));
        return largest > 0 && Math.Abs(a - b) / largest * 100 > VolumeTolerancePercentage;
    }


    /// <summary>The runs of flat filled 1m candles of <see cref="FlatRunMinutes"/> or longer, longest first</summary>
    private static List<(long From, long Minutes)> FlatRuns(SqliteConnection connection, long symbolId, long fromMinutes, long untilMinutes)
    {
        List<(long, long)> runs = [];
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT MIN(OpenTime), COUNT(*) FROM (" +
            "  SELECT OpenTime, OpenTime - ROW_NUMBER() OVER (ORDER BY OpenTime) AS Run FROM Candle " +
            "  WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime BETWEEN $From AND $Until AND (Ticks & 128) <> 0) " +
            "GROUP BY Run HAVING COUNT(*) >= $Minimum ORDER BY COUNT(*) DESC LIMIT 20";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$Interval", GlobalData.IntervalList[0].Id);
        cmd.Parameters.AddWithValue("$From", fromMinutes);
        cmd.Parameters.AddWithValue("$Until", untilMinutes);
        cmd.Parameters.AddWithValue("$Minimum", FlatRunMinutes);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            runs.Add((reader.GetInt64(0), reader.GetInt64(1)));
        return runs;
    }


    /// <summary>Removes the flat filled 1m rows between <paramref name="from"/> and <paramref name="to"/>; never a received candle</summary>
    private static long RemoveFlatRun(SqliteConnection connection, long symbolId, long from, long to)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Candle WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime BETWEEN $From AND $To AND (Ticks & 128) <> 0";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$Interval", GlobalData.IntervalList[0].Id);
        cmd.Parameters.AddWithValue("$From", from);
        cmd.Parameters.AddWithValue("$To", to);
        return cmd.ExecuteNonQuery();
    }


    internal static Dictionary<long, StoredCandle> ReadStored(SqliteConnection connection, long symbolId, int intervalId, long from, long to)
    {
        Dictionary<long, StoredCandle> rows = [];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT OpenTime, Ticks, Open, High, Low, Close, Volume FROM Candle " +
            "WHERE SymbolId = $Id AND IntervalId = $Interval AND OpenTime BETWEEN $From AND $To";
        cmd.Parameters.AddWithValue("$Id", symbolId);
        cmd.Parameters.AddWithValue("$Interval", intervalId);
        cmd.Parameters.AddWithValue("$From", from);
        cmd.Parameters.AddWithValue("$To", to);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            long ticks = reader.GetInt64(1);
            decimal scale = Pow10((int)(ticks & 15));
            rows[reader.GetInt64(0)] = new StoredCandle(reader.GetInt64(2) / scale, reader.GetInt64(3) / scale,
                reader.GetInt64(4) / scale, reader.GetInt64(5) / scale, reader.GetDouble(6), (ticks & 0x80) != 0);
        }
        return rows;
    }


    private static decimal Pow10(int decimals)
    {
        decimal value = 1;
        for (int i = 0; i < decimals; i++)
            value *= 10;
        return value;
    }


    internal static long? SymbolId(SqliteConnection connection, CryptoSymbol symbol)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT SymbolId FROM Symbol WHERE ExchangeName = $Key";
        cmd.Parameters.AddWithValue("$Key", symbol.ExchangeName);
        return cmd.ExecuteScalar() is long id ? id : null;
    }


    internal readonly record struct StoredCandle(decimal Open, decimal High, decimal Low, decimal Close, double Volume, bool IsFilled)
    {
        public string Describe() => $"O {Open} H {High} L {Low} C {Close} V {Volume:0.##}" + (IsFilled ? " (flat)" : "");
    }
}


/// <summary>What the content check found in one run, written with the check of the exchange</summary>
internal sealed class ContentResult
{
    public int Symbols { get; set; }
    public int Pages { get; set; }
    public int Failed { get; set; }
    /// <summary>Candles of the exchange laid next to the stored one</summary>
    public long Compared { get; set; }
    /// <summary>The exchange has a candle, the database had none</summary>
    public long Missing { get; set; }
    /// <summary>The database has a flat filled minute, the exchange a candle with volume</summary>
    public long FlatButTraded { get; set; }
    /// <summary>Prices or volume differ beyond the tolerance</summary>
    public long Different { get; set; }
    /// <summary>Candles replaced by the exchange's</summary>
    public long Corrected { get; set; }
    /// <summary>Candles that got the decimals back they had lost; not part of <see cref="Corrected"/></summary>
    public long Rounded { get; set; }
    /// <summary>Received candles with volume the exchange does not have (a page that was not full); only counted</summary>
    public long Extra { get; set; }
    public int HourChecked { get; set; }
    public int HourDifferent { get; set; }
    public List<FlatRun> FlatRuns { get; set; } = [];
    /// <summary>Flat rows removed because the exchange has trades in their run</summary>
    public long FlatRemoved { get; set; }
    public List<ContentFinding> Findings { get; set; } = [];

    /// <summary>Something that is wrong in the database</summary>
    //public bool Attention => Missing + FlatButTraded + Different > 0 || HourDifferent > 0 || FlatRemoved > 0;
    // Since 06-12-2026 only what stays wrong: wrong candles are replaced by the exchange's, removed flat runs
    // and the hours (compared before they are derived again from the corrected 1m) are repaired in the same run.
    public bool Attention => Missing + FlatButTraded + Different > Corrected;
}


internal sealed class ContentFinding
{
    public string Symbol { get; set; } = "";
    public DateTime Minute { get; set; }
    /// <summary>missing, flat or different</summary>
    public string Kind { get; set; } = "";
    public string Database { get; set; } = "";
    public string Exchange { get; set; } = "";
}


internal sealed class FlatRun
{
    public string Symbol { get; set; } = "";
    public DateTime From { get; set; }
    public long Minutes { get; set; }
    /// <summary>Within the history the exchange still keeps</summary>
    public bool Checkable { get; set; }
    /// <summary>Minutes with volume the exchange has in the first page of the run; null when not asked</summary>
    public long? TradedAtStart { get; set; }
    public long Removed { get; set; }
}
