using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

using Microsoft.Data.Sqlite;

using System.Text;

namespace CryptoScanner.CoreTests.Trend;


/// <summary>
/// Repeats <see cref="TrendFlipPredictiveMeasurement"/>, but anchors the forward-move measurement
/// on the moment the "trend" strategy would ACTUALLY enter, instead of on the raw flip candle.
///
/// <para>
/// The original measurement showed a real flip-moment edge (on average 1.43 percentage points,
/// 2026-09-15). But the strategy never trades at the flip candle: <see
/// cref="CryptoScanner.Analyzers.Trend.Signal.SignalTrendLongBase.AllowStepIn"/> /
/// <c>SignalTrendShortBase.AllowStepIn</c> wait for a pullback pivot to form AFTER the flip (a
/// ZigZag Low for a long, a High for a short), then wait for a candle that closes back through
/// that pivot in the trend's direction - within <c>GiveUpCandles</c> (5) candles of the pivot
/// itself, or the setup is abandoned. This replays that exact state machine against real candles
/// and real pivots, and measures forward moves from the candle where <c>AllowStepIn</c> would
/// actually have returned true - the only moment that is ever tradable.
/// </para>
///
/// <para>
/// Simplification: the shared trader gates run inside the real <c>base.AllowStepIn</c>
/// (WaitForStochRecovery, CheckTrendPrimaryDirection, ...) are not replayed here - they can only
/// delay or remove entries further, never move one earlier, so leaving them out is the generous
/// direction for whatever edge survives.
/// </para>
///
/// <para>
/// Not part of the normal suite: it needs a candles.db that only exists on a machine that has run
/// the scanner. Run it explicitly:
/// <c>dotnet test --filter TestCategory=Measurement</c>, and read the output.
/// </para>
/// </summary>
[TestClass]
public class TrendEntryPredictiveMeasurement : TestBase
{
    private static readonly string[] CandleDatabaseCandidates =
    [
        @"F:\CryptoScanBot\Data\Emulator\Binance Perpetual.db",
        @"E:\CryptoScanBot\Data\Binance\Emulator\Binance Perpetual.db",
        @"E:\CryptoScanBot\Data\Binance\Futures\Binance Perpetual.db",
    ];

    /// <summary>The intervals the strategy is actually run on (SignalTrendLongBase.IsSignal
    /// refuses below 10m), with the interval's own duration in minutes for the GiveUpCandles
    /// expiry arithmetic.</summary>
    private static readonly (string Name, CryptoIntervalPeriod Period, uint DurationMinutes)[] Intervals =
    [
        ("15m", CryptoIntervalPeriod.interval15m, 15),
        ("30m", CryptoIntervalPeriod.interval30m, 30),
        ("1h", CryptoIntervalPeriod.interval1h, 60),
    ];

    private static readonly int[] Horizons = [1, 5, 10, 20, 50];

    private const int MaxSymbols = 40;
    private const int MinimumCandles = 500;

    /// <summary>Same rolling window the live scanner keeps - see
    /// TrendFlipPredictiveMeasurement.TrendWindowCandles for why.</summary>
    private const int TrendWindowCandles = CandleTools.CandleCountFetch;

    /// <summary>SignalTrendLongBase.GiveUpCandles / SignalTrendShortBase.GiveUpCandles.</summary>
    private const int GiveUpCandles = 5;


    /// <summary>One bucket of forward moves - see TrendFlipPredictiveMeasurement.Bucket.</summary>
    private sealed class Bucket
    {
        private readonly List<double> Moves = [];
        private long Positive;

        public void Add(double movePercentage)
        {
            Moves.Add(movePercentage);
            if (movePercentage > 0)
                Positive++;
        }

        public long Count => Moves.Count;
        public double Mean => Moves.Count == 0 ? 0 : Moves.Sum() / Moves.Count;
        public double HitRate => Moves.Count == 0 ? 0 : (double)Positive / Moves.Count;

        public double Median()
        {
            if (Moves.Count == 0)
                return 0;
            Moves.Sort();
            return Moves[Moves.Count / 2];
        }
    }


    /// <summary>Pending setup for one side (long or short), waiting on the state machine
    /// AllowStepIn/GiveUpStrategy actually run.</summary>
    private sealed class PendingSetup
    {
        public CandleTime SignalTime;
        public int SignalIndex;
    }


    [TestMethod]
    [TestCategory("Measurement")]
    public void MeasureWhetherTheActualEntryPredictsAnything()
    {
        string? databasePath = CandleDatabaseCandidates.FirstOrDefault(File.Exists);
        if (databasePath == null)
        {
            Assert.Inconclusive($"No candle database found. Looked for: {string.Join(", ", CandleDatabaseCandidates)}");
            return;
        }

        using SqliteConnection connection = new($"Data Source={databasePath};Mode=ReadOnly");
        connection.Open();

        StringBuilder report = new();
        report.AppendLine($"database : {databasePath}");
        report.AppendLine($"symbols  : at most {MaxSymbols} per interval, at least {MinimumCandles} candles each");
        report.AppendLine($"entry    : pullback pivot after the flip, then a close back through it in the trend's");
        report.AppendLine($"           direction, within {GiveUpCandles} candles of the pivot (SignalTrendLong/ShortBase)");
        report.AppendLine();

        foreach (TrendType trendType in new[] { TrendType.Primary, TrendType.Secondary })
        {
            foreach ((string intervalName, CryptoIntervalPeriod period, uint durationMinutes) in Intervals)
            {
                Measure(connection, trendType, intervalName, period, durationMinutes, report);
            }
        }

        Console.WriteLine(report.ToString());
    }


    private static void Measure(SqliteConnection connection, TrendType trendType,
        string intervalName, CryptoIntervalPeriod period, uint durationMinutes, StringBuilder report)
    {
        int intervalId = (int)period + 1;
        List<(int SymbolId, string Name)> symbols = ReadSymbols(connection, intervalId);
        if (symbols.Count == 0)
        {
            report.AppendLine($"{trendType} {intervalName}: no symbol with enough candles.");
            return;
        }

        // Three buckets per horizon, measured from the real entry candle - see class comment.
        Dictionary<int, Bucket> bullishEntry = Horizons.ToDictionary(h => h, _ => new Bucket());
        Dictionary<int, Bucket> bearishEntry = Horizons.ToDictionary(h => h, _ => new Bucket());
        Dictionary<int, Bucket> baseline = Horizons.ToDictionary(h => h, _ => new Bucket());
        long symbolsUsed = 0;
        long candlesFed = 0;

        long flipsBullish = 0, flipsBearish = 0;
        long enteredBullish = 0, enteredBearish = 0;
        long gaveUpOnRevertBullish = 0, gaveUpOnRevertBearish = 0;
        long gaveUpOnExpiryBullish = 0, gaveUpOnExpiryBearish = 0;
        List<int> delayCandlesBullish = [];
        List<int> delayCandlesBearish = [];

        foreach ((int symbolId, string _) in symbols.Take(MaxSymbols))
        {
            List<CryptoCandle> candles = ReadCandles(connection, symbolId, intervalId);
            if (candles.Count < MinimumCandles)
                continue;
            symbolsUsed++;

            ZigZagIndicator indicator = new(trendType, useHighLow: true);
            CryptoTrendIndicator previousTrend = CryptoTrendIndicator.Unknown;

            PendingSetup? longPending = null;
            PendingSetup? shortPending = null;

            for (int i = 0; i < candles.Count; i++)
            {
                indicator.Calculate(candles[i], batchProcess: true);
                indicator.FinishBatch();
                candlesFed++;

                int cutoffIndex = i - TrendWindowCandles;
                if (cutoffIndex >= 0)
                    indicator.TrimBefore(candles[cutoffIndex].OpenTime);

                if (i < TrendWindowCandles)
                {
                    previousTrend = CryptoTrendIndicator.Unknown;
                    continue;
                }

                CryptoTrendIndicator trend = TrendInterval.InterpretZigZagPoints(indicator, null);

                foreach (int horizon in Horizons)
                {
                    double? baselineMove = ForwardMove(candles, i, horizon);
                    if (baselineMove != null)
                        baseline[horizon].Add(baselineMove.Value);
                }

                (char? pivotType, decimal pivotValue, CandleTime pivotTime) = GetLastPivot(indicator);

                // --- long side: armed on a flip to bullish, pullback pivot is a ZigZag Low ---
                if (longPending != null)
                {
                    if (trend == CryptoTrendIndicator.Bearish)
                    {
                        longPending = null;
                        gaveUpOnRevertBullish++;
                    }
                    else if (pivotType == 'L' && pivotTime > longPending.SignalTime)
                    {
                        CandleTime expiry = pivotTime + GiveUpCandles * durationMinutes;
                        if (candles[i].OpenTime >= expiry)
                        {
                            longPending = null;
                            gaveUpOnExpiryBullish++;
                        }
                        else if (candles[i].Close > pivotValue && candles[i].Close > candles[i].Open)
                        {
                            delayCandlesBullish.Add(i - longPending.SignalIndex);
                            foreach (int horizon in Horizons)
                            {
                                double? move = ForwardMove(candles, i, horizon);
                                if (move != null)
                                    bullishEntry[horizon].Add(move.Value);
                            }
                            enteredBullish++;
                            longPending = null;
                        }
                    }
                }

                // --- short side: armed on a flip to bearish, pullback pivot is a ZigZag High ---
                if (shortPending != null)
                {
                    if (trend == CryptoTrendIndicator.Bullish)
                    {
                        shortPending = null;
                        gaveUpOnRevertBearish++;
                    }
                    else if (pivotType == 'H' && pivotTime > shortPending.SignalTime)
                    {
                        CandleTime expiry = pivotTime + GiveUpCandles * durationMinutes;
                        if (candles[i].OpenTime >= expiry)
                        {
                            shortPending = null;
                            gaveUpOnExpiryBearish++;
                        }
                        else if (candles[i].Close < pivotValue && candles[i].Close < candles[i].Open)
                        {
                            delayCandlesBearish.Add(i - shortPending.SignalIndex);
                            foreach (int horizon in Horizons)
                            {
                                double? move = ForwardMove(candles, i, horizon);
                                if (move != null)
                                    bearishEntry[horizon].Add(move.Value);
                            }
                            enteredBearish++;
                            shortPending = null;
                        }
                    }
                }

                // A new flip arms a fresh setup. Can only happen once the previous one on that
                // side has already ended (revert-to-bearish both ends a pending long AND is a
                // precondition for the next bullish flip), so there is never a conflict.
                if (trend != previousTrend && previousTrend != CryptoTrendIndicator.Unknown)
                {
                    if (trend == CryptoTrendIndicator.Bullish)
                    {
                        flipsBullish++;
                        longPending = new PendingSetup { SignalTime = candles[i].OpenTime, SignalIndex = i };
                    }
                    else if (trend == CryptoTrendIndicator.Bearish)
                    {
                        flipsBearish++;
                        shortPending = new PendingSetup { SignalTime = candles[i].OpenTime, SignalIndex = i };
                    }
                }
                previousTrend = trend;
            }
        }

        report.AppendLine($"=== {trendType} trend, {intervalName} candles");
        report.AppendLine($"    symbols {symbolsUsed}, candles {candlesFed:N0}");
        report.AppendLine($"    bullish flips {flipsBullish:N0}: entered {enteredBullish:N0} " +
                          $"({Share(enteredBullish, flipsBullish)}), gave up on revert {gaveUpOnRevertBullish:N0}, " +
                          $"gave up on {GiveUpCandles}-candle expiry {gaveUpOnExpiryBullish:N0}, " +
                          $"median delay flip->entry {MedianOf(delayCandlesBullish)} candles");
        report.AppendLine($"    bearish flips {flipsBearish:N0}: entered {enteredBearish:N0} " +
                          $"({Share(enteredBearish, flipsBearish)}), gave up on revert {gaveUpOnRevertBearish:N0}, " +
                          $"gave up on {GiveUpCandles}-candle expiry {gaveUpOnExpiryBearish:N0}, " +
                          $"median delay flip->entry {MedianOf(delayCandlesBearish)} candles");
        report.AppendLine("    horizon |        na echte long-entry |       na echte short-entry |          elke candle");
        report.AppendLine("            | mediaan    gem.  stijgt%   | mediaan    gem.  stijgt%   | mediaan    gem.  stijgt%");
        foreach (int horizon in Horizons)
        {
            report.AppendLine(
                $"    {horizon,6}c | {Row(bullishEntry[horizon])} | {Row(bearishEntry[horizon])} | {Row(baseline[horizon])}");
        }
        report.AppendLine();
    }


    private static string Share(long part, long total) => total == 0 ? "n/a" : $"{(double)part / total:P1}";

    private static double MedianOf(List<int> values)
    {
        if (values.Count == 0)
            return 0;
        List<int> sorted = [.. values];
        sorted.Sort();
        return sorted[sorted.Count / 2];
    }

    private static string Row(Bucket bucket) =>
        $"{bucket.Median(),7:+0.00;-0.00}% {bucket.Mean,6:+0.00;-0.00}% {bucket.HitRate,8:P1}";


    /// <summary>The most recent CONFIRMED (non-dummy) ZigZag pivot, from
    /// TrendCalculator.WritePivotData itself: the value the trend strategy reads.</summary>
    private static (char? Type, decimal Value, CandleTime Time) GetLastPivot(ZigZagIndicator indicator)
    {
        CryptoTrendData data = new();
        TrendCalculator.WritePivotData(indicator, data);
        return (data.LastPivotType, data.LastPivotValue ?? 0m, data.LastPivotTime ?? default);
    }


    private static double? ForwardMove(List<CryptoCandle> candles, int index, int horizon)
    {
        int target = index + horizon;
        if (target >= candles.Count)
            return null;
        decimal from = candles[index].Close;
        if (from <= 0 || candles[target].Close <= 0)
            return null;
        return (double)((candles[target].Close - from) / from) * 100.0;
    }


    private static List<(int SymbolId, string Name)> ReadSymbols(SqliteConnection connection, int intervalId)
    {
        // See TrendFlipPredictiveMeasurement.ReadSymbols for why the "$"-prefixed index series
        // are excluded and ordering is on candle count.
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT s.SymbolId, s.Name, count(*) as Candles " +
            "FROM Symbol s JOIN Candle c ON c.SymbolId = s.SymbolId AND c.IntervalId = $IntervalId " +
            "WHERE s.Name LIKE '%.PERP' AND s.Name NOT LIKE '$%' " +
            "GROUP BY s.SymbolId, s.Name HAVING count(*) >= $Minimum AND min(c.Low) > 0 " +
            "ORDER BY Candles DESC, s.Name";
        command.Parameters.AddWithValue("$IntervalId", intervalId);
        command.Parameters.AddWithValue("$Minimum", MinimumCandles);

        List<(int, string)> result = [];
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            result.Add((reader.GetInt32(0), reader.IsDBNull(1) ? $"#{reader.GetInt32(0)}" : reader.GetString(1)));
        return result;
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
