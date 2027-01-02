using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

using Microsoft.Data.Sqlite;

using System.Text.Json;

namespace CryptoScanner.CoreTests.Trend;


/// <summary>
/// Exports one symbol's candles, the full confirmed ZigZag pivot line, every flip, every actual
/// entry (AllowStepIn) and every abandoned setup (GiveUpStrategy) to JSON, for a chart that shows
/// the zigzag lines themselves - so the entry timing from <see
/// cref="TrendEntryPredictiveMeasurement"/> can be checked by eye, not only by number. Marius
/// asked for this after "dat is niet duidelijk, kun je de zigzag lijnen laten zien?" (28-12-2026).
///
/// <para>
/// Same state machine as TrendEntryPredictiveMeasurement.Measure, duplicated rather than shared so
/// each file stays a single, readable pass - see that file for the rules being replayed.
/// </para>
/// </summary>
[TestClass]
public class TrendEntryChartExport : TestBase
{
    private static readonly string[] CandleDatabaseCandidates =
    [
        @"F:\CryptoScanBot\Data\Emulator\Binance Perpetual.db",
        @"E:\CryptoScanBot\Data\Binance\Emulator\Binance Perpetual.db",
        @"E:\CryptoScanBot\Data\Binance\Futures\Binance Perpetual.db",
    ];

    private const string SymbolNamePattern = "%BTC%.PERP";
    private const string OutputFolder = @"F:\CryptoScanBot\Temp";
    private const int GiveUpCandles = 5;
    private const uint IntervalDurationMinutes = 60; // 1h

    private sealed class PendingSetup
    {
        public CandleTime SignalTime;
        public int SignalIndex;
    }


    [TestMethod]
    [TestCategory("Measurement")]
    public void ExportZigZagExampleData()
    {
        string? databasePath = CandleDatabaseCandidates.FirstOrDefault(File.Exists);
        if (databasePath == null)
        {
            Assert.Inconclusive($"No candle database found. Looked for: {string.Join(", ", CandleDatabaseCandidates)}");
            return;
        }

        using SqliteConnection connection = new($"Data Source={databasePath};Mode=ReadOnly");
        connection.Open();

        (int symbolId, string symbolName) = ReadSymbol(connection, SymbolNamePattern);
        int intervalId = (int)CryptoIntervalPeriod.interval1h + 1;
        List<CryptoCandle> candles = ReadCandles(connection, symbolId, intervalId);
        Assert.IsTrue(candles.Count > 500, $"not enough 1h candles for {symbolName}");

        Directory.CreateDirectory(OutputFolder);
        foreach (TrendType trendType in new[] { TrendType.Primary, TrendType.Secondary })
        {
            object export = Simulate(candles, trendType);
            string path = Path.Combine(OutputFolder, $"trend-zigzag-{symbolName.Replace(".", "_")}-{trendType}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = false }));
            Console.WriteLine($"-> {path}");
        }
    }


    private static object Simulate(List<CryptoCandle> candles, TrendType trendType)
    {
        int trendWindowCandles = CandleTools.CandleCountFetch;
        ZigZagIndicator indicator = new(trendType, useHighLow: true);
        CryptoTrendIndicator previousTrend = CryptoTrendIndicator.Unknown;

        PendingSetup? longPending = null;
        PendingSetup? shortPending = null;

        List<object> candleOut = [];
        List<object> flipOut = [];
        List<object> entryOut = [];
        List<object> giveUpOut = [];

        for (int i = 0; i < candles.Count; i++)
        {
            indicator.Calculate(candles[i], batchProcess: true);
            indicator.FinishBatch();

            int cutoffIndex = i - trendWindowCandles;
            if (cutoffIndex >= 0)
                indicator.TrimBefore(candles[cutoffIndex].OpenTime);

            candleOut.Add(new
            {
                t = candles[i].OpenTime.Minutes,
                o = candles[i].Open,
                h = candles[i].High,
                l = candles[i].Low,
                c = candles[i].Close,
            });

            if (i < trendWindowCandles)
            {
                previousTrend = CryptoTrendIndicator.Unknown;
                continue;
            }

            CryptoTrendIndicator trend = TrendInterval.InterpretZigZagPoints(indicator, null);
            (char? pivotType, decimal pivotValue, CandleTime pivotTime) = GetLastPivot(indicator);

            if (longPending != null)
            {
                if (trend == CryptoTrendIndicator.Bearish)
                {
                    giveUpOut.Add(new { t = candles[i].OpenTime.Minutes, side = "long", reason = "revert", signalT = longPending.SignalTime.Minutes });
                    longPending = null;
                }
                else if (pivotType == 'L' && pivotTime > longPending.SignalTime)
                {
                    CandleTime expiry = pivotTime + GiveUpCandles * IntervalDurationMinutes;
                    if (candles[i].OpenTime >= expiry)
                    {
                        giveUpOut.Add(new { t = candles[i].OpenTime.Minutes, side = "long", reason = "expiry", signalT = longPending.SignalTime.Minutes, pivotT = pivotTime.Minutes, pivots = Snapshot(indicator) });
                        longPending = null;
                    }
                    else if (candles[i].Close > pivotValue && candles[i].Close > candles[i].Open)
                    {
                        entryOut.Add(new
                        {
                            t = candles[i].OpenTime.Minutes,
                            side = "long",
                            signalT = longPending.SignalTime.Minutes,
                            pivotT = pivotTime.Minutes,
                            pivotValue,
                            delayCandles = i - longPending.SignalIndex,
                            pivots = Snapshot(indicator),
                        });
                        longPending = null;
                    }
                }
            }

            if (shortPending != null)
            {
                if (trend == CryptoTrendIndicator.Bullish)
                {
                    giveUpOut.Add(new { t = candles[i].OpenTime.Minutes, side = "short", reason = "revert", signalT = shortPending.SignalTime.Minutes });
                    shortPending = null;
                }
                else if (pivotType == 'H' && pivotTime > shortPending.SignalTime)
                {
                    CandleTime expiry = pivotTime + GiveUpCandles * IntervalDurationMinutes;
                    if (candles[i].OpenTime >= expiry)
                    {
                        giveUpOut.Add(new { t = candles[i].OpenTime.Minutes, side = "short", reason = "expiry", signalT = shortPending.SignalTime.Minutes, pivotT = pivotTime.Minutes, pivots = Snapshot(indicator) });
                        shortPending = null;
                    }
                    else if (candles[i].Close < pivotValue && candles[i].Close < candles[i].Open)
                    {
                        entryOut.Add(new
                        {
                            t = candles[i].OpenTime.Minutes,
                            side = "short",
                            signalT = shortPending.SignalTime.Minutes,
                            pivotT = pivotTime.Minutes,
                            pivotValue,
                            delayCandles = i - shortPending.SignalIndex,
                            pivots = Snapshot(indicator),
                        });
                        shortPending = null;
                    }
                }
            }

            if (trend != previousTrend && previousTrend != CryptoTrendIndicator.Unknown)
            {
                if (trend == CryptoTrendIndicator.Bullish)
                {
                    flipOut.Add(new { t = candles[i].OpenTime.Minutes, side = "long" });
                    longPending = new PendingSetup { SignalTime = candles[i].OpenTime, SignalIndex = i };
                }
                else if (trend == CryptoTrendIndicator.Bearish)
                {
                    flipOut.Add(new { t = candles[i].OpenTime.Minutes, side = "short" });
                    shortPending = new PendingSetup { SignalTime = candles[i].OpenTime, SignalIndex = i };
                }
            }
            previousTrend = trend;
        }

        return new { candles = candleOut, flips = flipOut, entries = entryOut, giveUps = giveUpOut };
    }


    /// <summary>
    /// The real, settled zigzag as the engine holds it RIGHT NOW: every non-dummy
    /// <see cref="ZigZagIndicator.ZigZagList"/> entry, oldest first. By construction
    /// (<see cref="ZigZagIndicator.AddZigZagPoint"/> reuses the current swing point in place for as
    /// long as the same side keeps extending, and only appends once the other side is confirmed in
    /// between) this list strictly alternates H/L - it is NOT the same as recording "the last pivot
    /// changed" on every candle, which falsely turns one sliding, not-yet-superseded swing point into
    /// several. That incremental approach was tried first and produced a chart with several same-
    /// type pivots in a row (Marius, 28-12-2026: "dat is echt geen zigzag"); reading the list directly,
    /// as the engine itself holds it, does not have that problem.
    /// </summary>
    private static List<object> Snapshot(ZigZagIndicator indicator) =>
        [.. indicator.ZigZagList.Where(p => !p.Dummy)
            .Select(p => new { t = p.Candle.OpenTime.Minutes, type = p.PointType.ToString(), value = (decimal)p.Value })];


    private static (char? Type, decimal Value, CandleTime Time) GetLastPivot(ZigZagIndicator indicator)
    {
        CryptoTrendData data = new();
        TrendCalculator.WritePivotData(indicator, data);
        return (data.LastPivotType, data.LastPivotValue ?? 0m, data.LastPivotTime ?? default);
    }


    private static (int SymbolId, string Name) ReadSymbol(SqliteConnection connection, string namePattern)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT s.SymbolId, s.Name, count(*) as Candles " +
            "FROM Symbol s JOIN Candle c ON c.SymbolId = s.SymbolId " +
            "WHERE s.Name LIKE $Pattern AND s.Name NOT LIKE '$%' " +
            "GROUP BY s.SymbolId, s.Name ORDER BY Candles DESC LIMIT 1";
        command.Parameters.AddWithValue("$Pattern", namePattern);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException($"no symbol matching {namePattern}");
        return (reader.GetInt32(0), reader.GetString(1));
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
