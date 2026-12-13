using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.CoreTests.Trend;

/// <summary>
/// An emulator run that goes on from a stored state gets its ZigZag indicators back through
/// ZigZagIndicator.SaveState/LoadState (12-12-2026). That only helps if the indicator that comes back
/// goes on EXACTLY like the one that was stored: same points, same swing references, same buffer.
/// These tests feed the ETHUSDT 1h candles in blocks with a trim every week, the way the replay does,
/// store the indicator halfway, load it into a new instance and feed both the rest: the stored state of
/// both has to be identical after every block, and so does the trend read from them.
/// </summary>
[TestClass]
public class ZigZagIndicatorStateTests : TestBase
{
    private static List<CryptoCandle> LoadCandles()
    {
        InitTestSession();
        using CryptoDatabase database = new();
        database.Open();

        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1h);

        string path = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)
            ?? throw new Exception("Error assembly");
        LoadCandleDataFromDisk(symbolInterval.CandleList, Path.Combine(path, "Trend\\ETHUSDT\\ETHUSDT-1h.json"));
        return [.. symbolInterval.CandleList.Values];
    }


    private const int BlockSize = 7;
    private const int TrimEvery = 168; // a week of 1h candles
    private const int TrimDepth = 270; // IndicatorWarmup.WarmupDepth


    /// <summary>Feeds candles [from, to) in blocks, with a trim on every week boundary, as the replay does.</summary>
    private static void Feed(ZigZagIndicator indicator, List<CryptoCandle> candles, int from, int to, Action? afterBlock = null)
    {
        int inBlock = 0;
        for (int i = from; i < to; i++)
        {
            indicator.Calculate(candles[i], batchProcess: true);
            if (++inBlock >= BlockSize || i == to - 1)
            {
                indicator.FinishBatch();
                indicator.LastFedCandleTime = candles[i].OpenTime;
                inBlock = 0;
                if ((i + 1) % TrimEvery == 0 && i + 1 > TrimDepth)
                    indicator.TrimBefore(candles[i + 1 - TrimDepth].OpenTime);
                afterBlock?.Invoke();
            }
        }
    }


    [TestMethod]
    [DataRow(TrendType.Primary, true)]
    [DataRow(TrendType.Primary, false)]
    [DataRow(TrendType.Secondary, true)]
    public void StoredIndicatorGoesOnExactlyLikeTheOriginal(TrendType trendType, bool useHighLow)
    {
        List<CryptoCandle> candles = LoadCandles();
        Assert.IsTrue(candles.Count > 3000, $"expected the ETHUSDT history, got {candles.Count} candles");

        // Halfway a block boundary (multiples of the block size), on a trim boundary, and early on
        foreach (int split in new[] { 14, 168 * 3, 1197, 2506 })
        {
            ZigZagIndicator original = new(trendType, useHighLow, 1.0);
            Feed(original, candles, 0, split);

            string state = original.SaveState() ?? throw new AssertFailedException($"split {split}: no state");
            ZigZagIndicator restored = ZigZagIndicator.LoadState(state, Hour, (from, to) => Range(candles, from, to))
                ?? throw new AssertFailedException($"split {split}: not loaded");
            Assert.AreEqual(state, restored.SaveState(), $"split {split}: the loaded indicator does not write the same state");

            // Both go on with the same candles, block by block, and are compared after every block
            int blocks = 0;
            int at = split;
            while (at < candles.Count)
            {
                int to = Math.Min(at + BlockSize, candles.Count);
                Feed(original, candles, at, to);
                // The trim of the replay depends on the candle position, so feed the copy the same block
                Feed(restored, candles, at, to);
                at = to;
                blocks++;

                Assert.AreEqual(original.SaveState(), restored.SaveState(),
                    $"split {split}: the two indicators differ after block {blocks} (candle {at})");
                Assert.AreEqual(TrendInterval.InterpretZigZagPoints(original, null), TrendInterval.InterpretZigZagPoints(restored, null),
                    $"split {split}: Dow trend differs after block {blocks}");
                TrendIntervalBos.InterpretZigZagPoints(original, null, out var eventsOriginal);
                TrendIntervalBos.InterpretZigZagPoints(restored, null, out var eventsRestored);
                CollectionAssert.AreEqual(eventsOriginal, eventsRestored, $"split {split}: BOS/CHoCH events differ after block {blocks}");
            }
        }
    }


    /// <summary>
    /// The emulator feeds an indicator only the candles it still holds when the trend is asked for, so
    /// candles pruned in between are never fed (run 2838, 12-12-2026: 237 of 3.565 indicators refused).
    /// The candle database on load does have them; the stretches the feed skipped must be skipped again.
    /// </summary>
    [TestMethod]
    [DataRow(TrendType.Primary, true)]
    [DataRow(TrendType.Secondary, false)]
    public void StretchesTheFeedSkippedAreSkippedOnLoad(TrendType trendType, bool useHighLow)
    {
        List<CryptoCandle> candles = LoadCandles();
        // What the indicator was fed: everything except a few stretches (one candle, a day, a week, two weeks)
        (int From, int To)[] skipped = [(400, 401), (650, 674), (1100, 1268), (1900, 2236)];
        List<CryptoCandle> fed = [.. candles.Where((_, i) => !skipped.Any(s => i >= s.From && i < s.To))];

        foreach (int split in new[] { 700, 1500, 1900, 2400 })
        {
            ZigZagIndicator original = new(trendType, useHighLow, 1.0);
            Feed(original, fed, 0, split);
            string state = original.SaveState() ?? throw new AssertFailedException($"split {split}: no state");

            // The database hands every candle, also the ones that were never fed
            string? reason = null;
            ZigZagIndicator restored = ZigZagIndicator.LoadState(state, Hour, (from, to) => Range(candles, from, to), why => reason = why)
                ?? throw new AssertFailedException($"split {split}: not loaded ({reason})");
            Assert.AreEqual(state, restored.SaveState(), $"split {split}: the loaded indicator does not write the same state");

            int at = split;
            while (at < fed.Count)
            {
                int to = Math.Min(at + BlockSize, fed.Count);
                Feed(original, fed, at, to);
                Feed(restored, fed, at, to);
                at = to;
                Assert.AreEqual(original.SaveState(), restored.SaveState(), $"split {split}: the two indicators differ at candle {at}");
            }
        }
    }


    private const uint Hour = 60;


    /// <summary>The candles from <paramref name="from"/> up to and including <paramref name="to"/>, as the candle database hands them.</summary>
    private static List<CryptoCandle> Range(List<CryptoCandle> candles, CandleTime from, CandleTime to)
        => [.. candles.Where(c => c.OpenTime >= from && c.OpenTime <= to)];


    /// <summary>
    /// Since 13-12-2026 the emulator feeds every ZigZag at the start, before every chunk prune and before
    /// every stored state, on top of the feeds a signal asks for. That is only harmless when the pieces do
    /// not matter: fed in one go or in pieces of any size, the indicator and the trend read from it are the same.
    /// </summary>
    [TestMethod]
    [DataRow(TrendType.Primary, true)]
    [DataRow(TrendType.Primary, false)]
    [DataRow(TrendType.Secondary, true)]
    public void FeedingInPiecesGivesTheSameIndicator(TrendType trendType, bool useHighLow)
    {
        List<CryptoCandle> candles = LoadCandles();

        ZigZagIndicator whole = new(trendType, useHighLow, 1.0);
        foreach (CryptoCandle candle in candles)
            whole.Calculate(candle, batchProcess: true);
        whole.FinishBatch();
        whole.LastFedCandleTime = candles[^1].OpenTime;

        foreach (int seed in new[] { 13, 1312, 2026 })
        {
            Random random = new(seed);
            ZigZagIndicator pieces = new(trendType, useHighLow, 1.0);
            int at = 0;
            int count = 0;
            while (at < candles.Count)
            {
                // From a single candle (a signal every candle) up to a few weeks of 1h candles
                int to = Math.Min(at + random.Next(1, 500), candles.Count);
                for (int i = at; i < to; i++)
                    pieces.Calculate(candles[i], batchProcess: true);
                pieces.FinishBatch();
                pieces.LastFedCandleTime = candles[to - 1].OpenTime;
                at = to;
                count++;
            }

            Assert.AreEqual(whole.SaveState(), pieces.SaveState(), $"seed {seed}: {count} pieces give another indicator than one go");
            Assert.AreEqual(TrendInterval.InterpretZigZagPoints(whole, null), TrendInterval.InterpretZigZagPoints(pieces, null),
                $"seed {seed}: Dow trend differs");
            TrendIntervalBos.InterpretZigZagPoints(whole, null, out var eventsWhole);
            TrendIntervalBos.InterpretZigZagPoints(pieces, null, out var eventsPieces);
            CollectionAssert.AreEqual(eventsWhole, eventsPieces, $"seed {seed}: BOS/CHoCH events differ");
        }
    }


    [TestMethod]
    public void UnknownVersionIsNotLoaded()
    {
        ZigZagIndicator indicator = new(TrendType.Primary, true, 1.0);
        string state = indicator.SaveState()!;
        byte[] bytes = Convert.FromBase64String(state);
        bytes[0] = 99;
        Assert.IsNull(ZigZagIndicator.LoadState(Convert.ToBase64String(bytes), Hour, (_, _) => []));
    }


    /// <summary>
    /// The candles come from elsewhere on restore, and the raw pivots are worked out from them again, so
    /// a missing candle or a candle with another price must be refused, not used.
    /// </summary>
    [TestMethod]
    public void OtherCandlesAreRefused()
    {
        List<CryptoCandle> candles = LoadCandles();
        ZigZagIndicator indicator = new(TrendType.Primary, true, 1.0);
        Feed(indicator, candles, 0, 500);
        string state = indicator.SaveState()!;

        Assert.IsNotNull(ZigZagIndicator.LoadState(state, Hour, (from, to) => Range(candles, from, to)));
        Assert.IsNull(ZigZagIndicator.LoadState(state, Hour, (_, _) => null), "no candles");

        // A candle of a raw pivot, and one of a zigzag point, with another price
        foreach (CandleTime changed in new[] { indicator.PivotList[indicator.PivotList.Count / 2].Candle.OpenTime, indicator.ZigZagList[^2].Candle.OpenTime })
        {
            Assert.IsNull(ZigZagIndicator.LoadState(state, Hour, (from, to) =>
            {
                List<CryptoCandle> found = Range(candles, from, to);
                int index = found.FindIndex(c => c.OpenTime == changed);
                CryptoCandle candle = found[index];
                candle.Open += 1;
                found[index] = candle;
                return found;
            }), $"a candle at {changed.Minutes} with another open price");
            Assert.IsNull(ZigZagIndicator.LoadState(state, Hour, (from, to) => [.. Range(candles, from, to).Where(c => c.OpenTime != changed)]),
                $"the candle at {changed.Minutes} missing");
        }
    }
}
