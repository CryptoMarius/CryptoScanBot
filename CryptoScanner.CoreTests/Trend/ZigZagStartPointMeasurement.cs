using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

using Microsoft.Data.Sqlite;

using System.Text;

namespace CryptoScanner.CoreTests.Trend;

/// <summary>
/// Why does the trend of a symbol differ between a run in one go and the same run extended month by
/// month (runs 2830 and 2831, 12-12-2026)? The emulator builds the ZigZag of an interval once, from
/// the warmup candles before the first trend calculation, and then feeds it candle by candle. A run in
/// one go builds it before 1 January, an extension before the first of its month. This replays both
/// for one symbol and one moment, per interval, and writes the trend and the last pivots of each.
/// <para>
/// Not part of the normal suite: it needs the emulator candle database. Run it explicitly with
/// <c>dotnet test --filter FullyQualifiedName~ZigZagStartPointMeasurement</c>; the report goes to
/// the file named by CRYPTOSCANBOT_MEASUREMENT_REPORT (default %TEMP%\zigzag-start-point.txt).
/// </para>
/// </summary>
[TestClass]
public class ZigZagStartPointMeasurement : TestBase
{
    private const string CandleDatabase = @"E:\CryptoScanBot\Data\Emulator\Binance Perpetual.db";

    /// <summary>The warmup depth of the emulator for the intervals above 1m (IndicatorWarmup.WarmupDepth).</summary>
    private const int WarmupDepth = 270;


    [TestMethod]
    [TestCategory("Measurement")]
    public void CompareTheZigZagOfARunInOneGoWithAnExtendedRun()
    {
        if (!File.Exists(CandleDatabase))
        {
            Assert.Inconclusive($"No candle database at {CandleDatabase}");
            return;
        }
        string symbolName = Environment.GetEnvironmentVariable("CRYPTOSCANBOT_MEASUREMENT_SYMBOL") ?? "KITEUSDT.PERP";
        DateTime moment = DateTime.Parse(Environment.GetEnvironmentVariable("CRYPTOSCANBOT_MEASUREMENT_MOMENT") ?? "2026-02-02T00:00:00Z").ToUniversalTime();
        DateTime runStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime extensionStart = new(moment.Year, moment.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        using SqliteConnection connection = new($"Data Source={CandleDatabase};Mode=ReadOnly");
        connection.Open();
        int symbolId = ReadSymbolId(connection, symbolName);

        StringBuilder report = new();
        report.AppendLine($"{symbolName}, trend at {moment:yyyy-MM-dd HH:mm} UTC");
        report.AppendLine($"A = run in one go (ZigZag built from {WarmupDepth} candles before {runStart:yyyy-MM-dd}, then fed)");
        report.AppendLine($"B = extended run (ZigZag built from {WarmupDepth} candles before {extensionStart:yyyy-MM-dd}, then fed)");
        report.AppendLine();
        int weightSumA = 0, weightSumB = 0, weightMax = 0;
        foreach (CryptoIntervalPeriod period in Enum.GetValues<CryptoIntervalPeriod>())
        {
            if (period == CryptoIntervalPeriod.interval1m || period == CryptoIntervalPeriod.interval1w)
                continue;
            int duration = IntervalDuration(period);
            List<CryptoCandle> candles = ReadCandles(connection, symbolId, (int)period + 1);
            CandleTime end = CandleTime.FromDateTime(moment) - duration;

            ZigZagIndicator a = Build(candles, CandleTime.FromDateTime(runStart), end, duration);
            ZigZagIndicator b = Build(candles, CandleTime.FromDateTime(extensionStart), end, duration);
            CryptoTrendIndicator trendA = TrendInterval.InterpretZigZagPoints(a, null);
            CryptoTrendIndicator trendB = TrendInterval.InterpretZigZagPoints(b, null);
            weightMax += duration;
            weightSumA += trendA == CryptoTrendIndicator.Bullish ? duration : trendA == CryptoTrendIndicator.Bearish ? -duration : 0;
            weightSumB += trendB == CryptoTrendIndicator.Bullish ? duration : trendB == CryptoTrendIndicator.Bearish ? -duration : 0;

            report.AppendLine($"{period,-12} weight {duration,5}  A {trendA,-8} ({a.ZigZagList.Count} points, first {First(a)})   B {trendB,-8} ({b.ZigZagList.Count} points, first {First(b)})"
                + (trendA != trendB ? "   <-- different trend" : ""));
            report.AppendLine($"    A last points: {Last(a, 6)}");
            report.AppendLine($"    B last points: {Last(b, 6)}");
            report.AppendLine($"    first point where A and B agree from there to the end: {CommonTail(a, b)}");
        }
        report.AppendLine();
        report.AppendLine($"trend percentage A {100f * weightSumA / weightMax:N3}   B {100f * weightSumB / weightMax:N3}");

        string output = Environment.GetEnvironmentVariable("CRYPTOSCANBOT_MEASUREMENT_REPORT")
            ?? Path.Combine(Path.GetTempPath(), "zigzag-start-point.txt");
        File.WriteAllText(output, report.ToString());
        Console.WriteLine(report.ToString());
    }


    /// <summary>
    /// How large the stored ZigZag state (ZigZagIndicator.SaveState) of one symbol is: every interval but
    /// 1w, the primary and secondary trend (high/low) and the DLZ ZigZag (open/close), fed from the warmup
    /// before the run start up to the moment with a trim on every weekly chunk boundary, as the replay does.
    /// </summary>
    [TestMethod]
    [TestCategory("Measurement")]
    public void SizeOfTheStoredZigZagState()
    {
        if (!File.Exists(CandleDatabase))
        {
            Assert.Inconclusive($"No candle database at {CandleDatabase}");
            return;
        }
        string symbolName = Environment.GetEnvironmentVariable("CRYPTOSCANBOT_MEASUREMENT_SYMBOL") ?? "KITEUSDT.PERP";
        DateTime moment = DateTime.Parse(Environment.GetEnvironmentVariable("CRYPTOSCANBOT_MEASUREMENT_MOMENT") ?? "2026-02-01T00:00:00Z").ToUniversalTime();
        CandleTime runStart = CandleTime.FromDateTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        const uint week = 7 * 24 * 60;

        using SqliteConnection connection = new($"Data Source={CandleDatabase};Mode=ReadOnly");
        connection.Open();
        int symbolId = ReadSymbolId(connection, symbolName);

        StringBuilder report = new();
        report.AppendLine($"{symbolName}, stored ZigZag state at {moment:yyyy-MM-dd HH:mm} UTC");
        long total = 0;
        int restoreFailures = 0;
        StringBuilder all = new();
        foreach (CryptoIntervalPeriod period in Enum.GetValues<CryptoIntervalPeriod>())
        {
            if (period == CryptoIntervalPeriod.interval1w)
                continue;
            int duration = IntervalDuration(period);
            List<CryptoCandle> candles = ReadCandles(connection, symbolId, (int)period + 1);
            CandleTime end = CandleTime.FromDateTime(moment) - duration;
            int first = candles.FindIndex(c => c.OpenTime >= runStart);
            if (first < 0)
                continue;
            int from = Math.Max(0, first - WarmupDepth);

            StringBuilder line = new($"{period,-12}");
            foreach ((TrendType trendType, bool useHighLow) in new[] { (TrendType.Primary, true), (TrendType.Secondary, true), (TrendType.Primary, false) })
            {
                ZigZagIndicator indicator = new(trendType, useHighLow, 1.0);
                CandleTime nextBoundary = runStart + week;
                foreach (CryptoCandle candle in candles.Skip(from))
                {
                    if (candle.OpenTime > end)
                        break;
                    if (candle.OpenTime >= nextBoundary)
                    {
                        indicator.FinishBatch();
                        uint cutoff = nextBoundary.Minutes - (uint)(WarmupDepth * duration);
                        indicator.TrimBefore(new CandleTime(cutoff - cutoff % (uint)duration));
                        nextBoundary += week;
                    }
                    indicator.Calculate(candle, true);
                    indicator.LastFedCandleTime = candle.OpenTime;
                }
                indicator.FinishBatch();
                string state = indicator.SaveState() ?? "";
                total += state.Length;
                // Back from the candles of the database, as an extended run does: it must write the same state
                ZigZagIndicator? restored = ZigZagIndicator.LoadState(state, (uint)duration,
                    (rangeFrom, rangeTo) => [.. candles.Where(c => c.OpenTime >= rangeFrom && c.OpenTime <= rangeTo)]);
                if (restored == null || restored.SaveState() != state)
                    restoreFailures++;
                all.Append('"').Append(state).Append("\",");
                line.Append($"  {trendType}/{(useHighLow ? "hl" : "oc")} {indicator.PivotList.Count,4} pivots {indicator.ZigZagList.Count,4} points {state.Length,7:N0} chars");
            }
            report.AppendLine(line.ToString());
        }
        report.AppendLine();
        report.AppendLine($"total {total:N0} characters of base64 for this symbol, {restoreFailures} indicator(s) not restored identically from the candles");
        using (MemoryStream compressed = new())
        {
            using (System.IO.Compression.GZipStream zip = new(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(all.ToString());
                zip.Write(bytes, 0, bytes.Length);
            }
            report.AppendLine($"gzip {compressed.Length:N0} bytes");
        }

        string output = Environment.GetEnvironmentVariable("CRYPTOSCANBOT_MEASUREMENT_REPORT")
            ?? Path.Combine(Path.GetTempPath(), "zigzag-state-size.txt");
        File.WriteAllText(output, report.ToString());
        Console.WriteLine(report.ToString());
    }



    /// <summary>
    /// Why are ZigZag indicators of a stored run state not put back (run 2838, 12-12-2026: 134 to 395 of
    /// about 3.300 a month)? Reads the indicators from a file written by a small script out of
    /// EmulatorRun.RunStateJson (CRYPTOSCANBOT_MEASUREMENT_ZIGZAGS: {"time", "items": [{Symbol, Interval,
    /// TrendType, UseHighLow, State}]}), loads each one from the candle database as the extended run does,
    /// and counts the reasons it is refused.
    /// </summary>
    [TestMethod]
    [TestCategory("Measurement")]
    public void WhyStoredZigZagsAreRefused()
    {
        string? input = Environment.GetEnvironmentVariable("CRYPTOSCANBOT_MEASUREMENT_ZIGZAGS");
        if (input == null || !File.Exists(input) || !File.Exists(CandleDatabase))
        {
            Assert.Inconclusive("No stored zigzags or no candle database");
            return;
        }
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(input));
        using SqliteConnection connection = new($"Data Source={CandleDatabase};Mode=ReadOnly");
        connection.Open();

        Dictionary<string, int> reasons = [];
        Dictionary<string, int> perInterval = [];
        StringBuilder examples = new();
        int total = 0, refusedCount = 0;
        Dictionary<(string, string), List<CryptoCandle>> cache = [];
        foreach (System.Text.Json.JsonElement item in document.RootElement.GetProperty("items").EnumerateArray())
        {
            string symbolName = item.GetProperty("Symbol").GetString()!;
            string intervalName = item.GetProperty("Interval").GetString()!;
            string state = item.GetProperty("State").GetString()!;
            CryptoIntervalPeriod period = Enum.Parse<CryptoIntervalPeriod>("interval" + intervalName);
            int duration = IntervalDuration(period);
            if (!cache.TryGetValue((symbolName, intervalName), out List<CryptoCandle>? candles))
            {
                if (cache.Count > 40)
                    cache.Clear();
                candles = ReadCandles(connection, ReadSymbolId(connection, symbolName), (int)period + 1);
                cache[(symbolName, intervalName)] = candles;
            }
            total++;
            string? reason = null;
            ZigZagIndicator? restored = ZigZagIndicator.LoadState(state, (uint)duration,
                (from, to) => [.. candles.Where(c => c.OpenTime >= from && c.OpenTime <= to)], why => reason = why);
            if (restored != null && restored.SaveState() != state)
                reason = "loaded, but writes another state";
            if (reason == null)
                continue;
            refusedCount++;
            string kind = System.Text.RegularExpressions.Regex.Replace(reason, @"[0-9][0-9:\- ]*[0-9]", "#");
            reasons[kind] = reasons.GetValueOrDefault(kind) + 1;
            perInterval[intervalName] = perInterval.GetValueOrDefault(intervalName) + 1;
            if (examples.Length < 6000)
                examples.AppendLine($"{symbolName} {intervalName} {item.GetProperty("TrendType").GetInt32()}/{item.GetProperty("UseHighLow").GetBoolean()}: {reason}");
        }

        StringBuilder report = new();
        report.AppendLine($"{total} stored, {refusedCount} refused (state of {document.RootElement.GetProperty("time").GetString()})");
        foreach (var (kind, count) in reasons.OrderByDescending(r => r.Value))
            report.AppendLine($"  {count,5}  {kind}");
        report.AppendLine("per interval: " + string.Join(", ", perInterval.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value}")));
        report.AppendLine();
        report.Append(examples);
        string output = Environment.GetEnvironmentVariable("CRYPTOSCANBOT_MEASUREMENT_REPORT")
            ?? Path.Combine(Path.GetTempPath(), "zigzag-refused.txt");
        File.WriteAllText(output, report.ToString());
        Console.WriteLine(report.ToString());
    }

    private static ZigZagIndicator Build(List<CryptoCandle> candles, CandleTime start, CandleTime end, int duration)
    {
        // The warmup: the last WarmupDepth candles that closed before the start, then every candle up to the end
        int first = candles.FindIndex(c => c.OpenTime >= start);
        if (first < 0)
            first = candles.Count;
        int from = Math.Max(0, first - WarmupDepth);
        ZigZagIndicator indicator = new(TrendType.Primary, false, 1.0);
        foreach (CryptoCandle candle in candles.Skip(from))
        {
            if (candle.OpenTime > end)
                break;
            indicator.Calculate(candle, true);
        }
        indicator.FinishBatch();
        return indicator;
    }


    private static string First(ZigZagIndicator indicator)
        => indicator.ZigZagList.Count == 0 ? "-" : indicator.ZigZagList[0].Candle.OpenTime.ToDateTime().ToString("yyyy-MM-dd HH:mm");


    private static string Last(ZigZagIndicator indicator, int count)
        => string.Join("  ", indicator.ZigZagList.Skip(Math.Max(0, indicator.ZigZagList.Count - count))
            .Select(z => $"{z.PointType}{(z.Dummy ? "*" : "")} {z.Candle.OpenTime.ToDateTime():MM-dd HH:mm} {z.Value:G6}"));


    private static string CommonTail(ZigZagIndicator a, ZigZagIndicator b)
    {
        int i = a.ZigZagList.Count - 1, j = b.ZigZagList.Count - 1, same = 0;
        while (i >= 0 && j >= 0 && a.ZigZagList[i].PointType == b.ZigZagList[j].PointType
            && a.ZigZagList[i].Candle.OpenTime == b.ZigZagList[j].Candle.OpenTime && a.ZigZagList[i].Value == b.ZigZagList[j].Value)
        {
            i--;
            j--;
            same++;
        }
        if (same == 0)
            return "none, even the last point differs";
        return $"the last {same} points are the same (A has {i + 1} before them, B {j + 1})";
    }


    private static int IntervalDuration(CryptoIntervalPeriod period) => period switch
    {
        CryptoIntervalPeriod.interval1m => 1,
        CryptoIntervalPeriod.interval2m => 2,
        CryptoIntervalPeriod.interval3m => 3,
        CryptoIntervalPeriod.interval5m => 5,
        CryptoIntervalPeriod.interval10m => 10,
        CryptoIntervalPeriod.interval15m => 15,
        CryptoIntervalPeriod.interval30m => 30,
        CryptoIntervalPeriod.interval1h => 60,
        CryptoIntervalPeriod.interval2h => 120,
        CryptoIntervalPeriod.interval3h => 180,
        CryptoIntervalPeriod.interval4h => 240,
        CryptoIntervalPeriod.interval6h => 360,
        CryptoIntervalPeriod.interval8h => 480,
        CryptoIntervalPeriod.interval12h => 720,
        CryptoIntervalPeriod.interval1d => 1440,
        _ => 10080,
    };


    private static int ReadSymbolId(SqliteConnection connection, string name)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT SymbolId FROM Symbol WHERE Name = $Name";
        command.Parameters.AddWithValue("$Name", name);
        return Convert.ToInt32(command.ExecuteScalar());
    }


    private static List<CryptoCandle> ReadCandles(SqliteConnection connection, int symbolId, int intervalId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT OpenTime, Ticks, Open, High, Low, Close, Volume FROM Candle " +
            "WHERE SymbolId = $SymbolId AND IntervalId = $IntervalId ORDER BY OpenTime";
        command.Parameters.AddWithValue("$SymbolId", symbolId);
        command.Parameters.AddWithValue("$IntervalId", intervalId);

        List<CryptoCandle> candles = [];
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            byte ticksRaw = (byte)reader.GetInt32(1);
            decimal tickSize = 1m;
            for (int decimals = ticksRaw & 0x0F; decimals > 0; decimals--)
                tickSize /= 10m;

            CryptoCandle candle = new()
            {
                OpenTime = new CandleTime((uint)reader.GetInt64(0)),
                TickDecimalsRaw = ticksRaw,
                Open = reader.GetInt64(2) * tickSize,
                High = reader.GetInt64(3) * tickSize,
                Low = reader.GetInt64(4) * tickSize,
                Close = reader.GetInt64(5) * tickSize,
                Volume = (decimal)reader.GetDouble(6),
            };
            candles.Add(candle);
        }
        return candles;
    }
}
