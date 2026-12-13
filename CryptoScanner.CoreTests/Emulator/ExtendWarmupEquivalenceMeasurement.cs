using CryptoScanner.Analyzers.Bbma;
using CryptoScanner.Analyzers.MacdCross;
using CryptoScanner.Analyzers.Vbs;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal.Indicators;
using CryptoScanner.Core.Trend;
using CryptoScanner.Emulator.Engine;

using System.Reflection;
using System.Text;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// Can an emulator run be EXTENDED with a new period by warming up afresh at the boundary, instead of
/// replaying everything from the original start? That only gives the same answer when the state a
/// fresh warmup builds equals the state a run carries across that boundary.
///
/// <para>
/// A run in one go builds its indicator hub and its ZigZag once (from <see cref="IndicatorWarmup.WarmupDepth"/>
/// candles before the run start) and then feeds them for months. An extension would build both again from
/// WarmupDepth candles before the boundary. Window indicators (SMA, Bollinger, Stochastic, WMA) only see
/// their window and must be identical. Recursive ones (EMA, RSI, ATR, MACD, ADX, PSAR, SuperTrend) carry a
/// remainder of their seed, and the ZigZag is path dependent: its pivots depend on where it started.
/// </para>
///
/// <para>
/// This measures, on the bundled ETHUSDT 1h series, per field: how far apart the continuous and the
/// fresh value are after the boundary, and after how many candles they agree for good. The answer
/// decides whether an extension can be bit-equal to a run in one go, or needs a deeper warmup, or needs
/// the indicator state itself in the snapshot. Not part of the normal suite:
/// <c>dotnet test --filter TestCategory=Measurement</c>, and read the output.
/// </para>
/// </summary>
[TestClass]
[DoNotParallelize]
public class ExtendWarmupEquivalenceMeasurement : TestBase
{
    /// <summary>How many candles after each boundary are compared.</summary>
    private const int CompareCandles = 500;

    /// <summary>Distance between two boundaries, so the series gives several independent events.</summary>
    private const int BoundaryStep = 250;

    private static List<CryptoCandle> LoadEth1h(out CryptoInterval interval)
    {
        InitTestSession();
        using CryptoDatabase database = new();
        database.Open();

        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1h);
        interval = symbolInterval.Interval!;

        string path = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
            ?? throw new Exception("Error assembly");
        LoadCandleDataFromDisk(symbolInterval.CandleList, Path.Combine(path, "Trend\\ETHUSDT\\ETHUSDT-1h.json"));
        return symbolInterval.CandleList.Values.ToList();
    }


    private static IEnumerable<int> Boundaries(int depth, int count)
    {
        // The continuous run needs history of its own before the boundary, or it IS a fresh warmup.
        for (int b = 2 * depth; b + CompareCandles <= count; b += BoundaryStep)
            yield return b;
    }


    private static readonly PropertyInfo[] DataFields = typeof(CryptoData)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.GetIndexParameters().Length == 0
            && (p.PropertyType == typeof(double?) || p.PropertyType == typeof(short?)))
        .ToArray();


    /// <param name="depthOverride">0 = the emulator's own depth for 1h; 280 = the depth of the
    /// intervals without zones or the short filter (2m, 5m, 15m), measured on the same series.</param>
    [TestMethod]
    [TestCategory("Measurement")]
    [DataRow(0)]
    [DataRow(280)]
    public void IndicatorsAfterAFreshWarmupAgainstAContinuousRun(int depthOverride)
    {
        // First the session (InitTestSession sets the settings the first time it runs), then the
        // plugins - enabled, not only registered: the hub builds a plugin's indicators (EMA50, ATR,
        // ADX, SuperTrend, WMA) only for plugins with an enabled strategy.
        List<CryptoCandle> candles = LoadEth1h(out CryptoInterval interval);
        TestBase.RegisterAndEnablePlugin(new VbsPlugin());
        TestBase.RegisterAndEnablePlugin(new BbmaPlugin());
        TestBase.RegisterAndEnablePlugin(new MacdCrossPlugin());

        int depth = depthOverride > 0 ? depthOverride : IndicatorWarmup.WarmupDepth(interval);

        // Per field: largest relative difference, candles that were not bit-equal, and the latest
        // candle (counted from the boundary) on which they still differed.
        var maxRel = new Dictionary<string, double>();
        var unequal = new Dictionary<string, int>();
        var lastDiff = new Dictionary<string, int>();
        int events = 0;

        foreach (int boundary in Boundaries(depth, candles.Count))
        {
            events++;
            // Continuous: warmed up depth candles before the START of the series, fed ever since.
            var continuous = new IntervalIndicatorHub();
            for (int i = 0; i < boundary; i++)
                continuous.Add(candles[i]);

            // Fresh: what an extension would build, depth candles before the boundary.
            var fresh = new IntervalIndicatorHub();
            for (int i = boundary - depth; i < boundary; i++)
                fresh.Add(candles[i]);

            for (int k = 0; k < CompareCandles; k++)
            {
                continuous.Add(candles[boundary + k]);
                fresh.Add(candles[boundary + k]);
                CryptoData a = continuous.BuildCurrent();
                CryptoData b = fresh.BuildCurrent();
                foreach (PropertyInfo field in DataFields)
                {
                    object? va = field.GetValue(a);
                    object? vb = field.GetValue(b);
                    if (va == null && vb == null)
                        continue;
                    double x = va == null ? double.NaN : Convert.ToDouble(va);
                    double y = vb == null ? double.NaN : Convert.ToDouble(vb);
                    double rel = double.IsNaN(x) || double.IsNaN(y)
                        ? 1.0
                        : x == y ? 0.0 : Math.Abs(x - y) / Math.Max(Math.Abs(x), Math.Abs(y));
                    if (!maxRel.ContainsKey(field.Name))
                    {
                        maxRel[field.Name] = 0;
                        unequal[field.Name] = 0;
                        lastDiff[field.Name] = -1;
                    }
                    if (rel > 0)
                    {
                        unequal[field.Name]++;
                        lastDiff[field.Name] = Math.Max(lastDiff[field.Name], k);
                        maxRel[field.Name] = Math.Max(maxRel[field.Name], rel);
                    }
                }
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"ETHUSDT 1h, {candles.Count} candles, warmup depth {depth}, {events} boundaries, {CompareCandles} candles compared after each");
        sb.AppendLine("field                      max rel. diff   not bit-equal   last candle that differed");
        foreach (string name in maxRel.Keys.OrderBy(n => n))
            sb.AppendLine($"{name,-26} {maxRel[name],13:E2}   {unequal[name],7} / {events * CompareCandles,-6} {(lastDiff[name] < 0 ? "-" : lastDiff[name].ToString())}");
        Console.WriteLine(sb.ToString());

        Assert.IsTrue(events > 0, "the series is too short to place a single boundary");
        // The window indicators see nothing older than their window, so they must agree exactly.
        foreach (string window in new[] { "Sma20", "Sma50", "Sma200", "BollingerBandsDeviation", "StochOscillator", "StochSignal" })
        {
            if (maxRel.TryGetValue(window, out double rel))
                Assert.AreEqual(0.0, rel, $"{window} is a window indicator and must not depend on the warmup start\n{sb}");
        }
    }


    [TestMethod]
    [TestCategory("Measurement")]
    [DataRow(false, 0)]
    [DataRow(true, 0)]
    [DataRow(false, 280)]
    [DataRow(true, 280)]
    public void TrendAfterAFreshWarmupAgainstAContinuousRun(bool useHighLow, int depthOverride)
    {
        List<CryptoCandle> candles = LoadEth1h(out CryptoInterval interval);
        int depth = depthOverride > 0 ? depthOverride : IndicatorWarmup.WarmupDepth(interval);

        int events = 0, compared = 0, differed = 0, neverAgreed = 0;
        var agreeAfter = new List<int>();
        foreach (int boundary in Boundaries(depth, candles.Count))
        {
            events++;
            ZigZagIndicator continuous = new(TrendType.Primary, useHighLow);
            for (int i = 0; i < boundary; i++)
                continuous.Calculate(candles[i], batchProcess: true);
            continuous.FinishBatch();

            ZigZagIndicator fresh = new(TrendType.Primary, useHighLow);
            for (int i = boundary - depth; i < boundary; i++)
                fresh.Calculate(candles[i], batchProcess: true);
            fresh.FinishBatch();

            int last = -1;
            for (int k = 0; k < CompareCandles; k++)
            {
                // A candle at a time, as the live scanner and a 1h base replay feed it.
                continuous.Calculate(candles[boundary + k], batchProcess: true);
                continuous.FinishBatch();
                fresh.Calculate(candles[boundary + k], batchProcess: true);
                fresh.FinishBatch();

                compared++;
                var a = TrendInterval.InterpretZigZagPoints(continuous, null);
                var b = TrendInterval.InterpretZigZagPoints(fresh, null);
                if (a != b)
                {
                    differed++;
                    last = k;
                }
            }
            if (last == CompareCandles - 1)
                neverAgreed++;
            agreeAfter.Add(last + 1);
        }

        agreeAfter.Sort();
        string text = $"ETHUSDT 1h ZigZag trend (useHighLow={useHighLow}), warmup depth {depth}, {events} boundaries: " +
            $"{differed} of {compared} candles gave another trend; agree for good after " +
            $"median {agreeAfter[agreeAfter.Count / 2]}, max {agreeAfter[^1]} candles; " +
            $"{neverAgreed} boundaries still differed after {CompareCandles} candles";
        Console.WriteLine(text);
        Assert.IsTrue(events > 0, "the series is too short to place a single boundary");
    }
}
