using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Trend;

/// <summary>
/// The support and resistance zones since 31-12-2026, built the way a trader draws them: where the price
/// turned sharply, more than once, from the bodies to the tip of the wick. The chart draws them, srflip
/// looks for the flips on them (<see cref="SupportResistance.Scan"/>) and the short entry condition asks
/// how much room there is above them.
/// <para>
/// The clustered pivots of <see cref="SupportResistance"/> that were drawn before counted every small
/// high and low, so the middle of a range collected the most points and became the "strongest" zone, and
/// because every pivot only had to lie close to the next one a zone could grow without a limit (6.9 ATR).
/// Marius rejected those.
/// </para>
/// <para>
/// From bodies to wick, sharp turns and "only a close beyond the zone is a break" come from
/// "Support and Resistance Are Zones, Not Lines" (MQL5 blog 783007), weighing bounces against breaks from
/// Chung and Bellotti (2021). The numbers were chosen on charts, not on profit.
/// </para>
/// </summary>
public static class SupportResistanceZones
{
    /// <summary>A turn counts when the price moved at least this many ATRs towards it and away from it.</summary>
    public const double ReactionAtr = 2.0;

    /// <summary>The move away has to happen within this many candles, a slow drift is no reaction.</summary>
    public const int ReactionCandles = 20;

    /// <summary>The height of a zone in ATRs (the median ATR of the window, so one spike does not inflate it).</summary>
    public const double MaxHeightAtr = 0.6;
    public const double MinHeightAtr = 0.2;

    /// <summary>A turn this many ATRs away from the zone still counts as a test of it.</summary>
    public const double NearAtr = 0.25;

    /// <summary>The empty space between two zones, in ATRs.</summary>
    public const double GapAtr = 1.0;

    /// <summary>How many zones there are at most on each side of the price.</summary>
    public const int PerSide = 3;

    /// <summary>The last candles the zones are made of.</summary>
    public const int Lookback = 300;

    private const int AtrLength = 14;

    /// <summary>A high (IsHigh) or low where the price turned, with the zone that turn makes on its own.</summary>
    private readonly record struct Reaction(int Index, bool IsHigh, double Low, double High);


    /// <summary>The zones, each with the indexes of the candles where the price turned, the strongest first.</summary>
    public static List<(SupportResistanceZone Zone, List<int> Reactions)> Find(IReadOnlyList<CryptoCandle> candles)
    {
        int n = candles.Count;
        double[] open = new double[n], high = new double[n], low = new double[n], close = new double[n];
        for (int i = 0; i < n; i++)
        {
            open[i] = (double)candles[i].Open;
            high[i] = (double)candles[i].High;
            low[i] = (double)candles[i].Low;
            close[i] = (double)candles[i].Close;
        }

        return Find(open, high, low, close, SupportResistance.Atr(high, low, close, AtrLength), n);
    }


    /// <summary>
    /// The zones as they stand at the close of candle <paramref name="n"/> - 1, whatever comes after it in the
    /// arrays: the scan of srflip asks for them again and again without copying the candles.
    /// </summary>
    internal static List<(SupportResistanceZone Zone, List<int> Reactions)> Find(double[] open, double[] high, double[] low,
        double[] close, double[] atr, int n)
    {
        // The first candles have no ATR yet
        int start = Math.Max(n - Lookback, AtrLength - 1);
        if (n - start < 2)
            return [];
        double unit = Median(atr[start..n]);
        if (double.IsNaN(unit) || unit <= 0)
            return [];

        List<Reaction> reactions = [];
        foreach ((int index, bool isHigh, _) in Turns(high, low, atr, start, n))
        {
            (double bottom, double top) = ZoneOf(open, high, low, close, start, n, index, isHigh, unit);
            reactions.Add(new Reaction(index, isHigh, bottom, top));
        }

        double near = NearAtr * unit;
        double last = close[n - 1];
        List<(double Score, SupportResistanceZone Zone, List<int> Reactions)> candidates = [];
        foreach (Reaction seed in reactions)
        {
            // The zone is the one of this turn and does not grow by the others
            List<int> tests = [];
            foreach (Reaction r in reactions)
            {
                // The wick reached the zone, and the bodies did not end up beyond it
                bool isTest = r.IsHigh
                    ? high[r.Index] >= seed.Low - near && r.Low <= seed.High + near && r.Low >= seed.Low - MaxHeightAtr * unit
                    : low[r.Index] <= seed.High + near && r.High >= seed.Low - near && r.High <= seed.High + MaxHeightAtr * unit;
                if (isTest)
                    tests.Add(r.Index);
            }
            if (tests.Count < 2 || !Holds(close, n, seed, tests, out int ignored))
                continue;

            // More turns and fresher turns weigh more, being ignored weighs against it
            double weight = tests.Sum(i => 0.5 + 0.5 * (i - start) / (n - start));
            double score = weight * (tests.Count + 1) / (tests.Count + ignored + 2);
            double middle = (seed.Low + seed.High) / 2;
            candidates.Add((score, new SupportResistanceZone(seed.Low, seed.High, middle, tests.Count, tests[0], middle < last), tests));
        }

        double gap = GapAtr * unit;
        List<(SupportResistanceZone Zone, List<int> Reactions)> result = [];
        foreach ((_, SupportResistanceZone zone, List<int> tests) in candidates.OrderByDescending(c => c.Score))
        {
            if (result.Count(r => r.Zone.IsSupport == zone.IsSupport) >= PerSide)
                continue;
            if (result.Any(r => zone.Low - gap < r.Zone.High && zone.High + gap > r.Zone.Low))
                continue;
            result.Add((zone, tests));
        }
        return result;
    }


    /// <summary>
    /// How far <paramref name="price"/> is above the top of the nearest support, in ATRs: zero inside the zone.
    /// A zone is a support when its middle lies under the price. Null without one, nothing is in the way then.
    /// </summary>
    public static double? RoomAboveSupport(IEnumerable<SupportResistanceZone> zones, double atr, double price,
        out SupportResistanceZone support)
    {
        support = default;
        if (double.IsNaN(atr) || atr <= 0)
            return null;

        double? best = null;
        foreach (SupportResistanceZone zone in zones)
        {
            if (zone.Price >= price)
                continue;
            double room = Math.Max(0, price - zone.High) / atr;
            if (best == null || room < best)
            {
                best = room;
                support = zone;
            }
        }
        return best;
    }


    /// <summary>
    /// Per candle whether its close completed a turn, the only moment a new zone can appear. Nothing here
    /// looks past that candle.
    /// </summary>
    internal static bool[] TurnCompleted(double[] high, double[] low, double[] atr)
    {
        bool[] result = new bool[high.Length];
        if (high.Length >= AtrLength)
        {
            foreach ((_, _, int confirmed) in Turns(high, low, atr, AtrLength - 1, high.Length))
                result[confirmed] = true;
        }
        return result;
    }


    /// <summary>
    /// The highs and lows with a move of ReactionAtr towards and away from them, the move away within
    /// ReactionCandles. Only a turn that has happened: the running high or low is not one yet.
    /// </summary>
    private static List<(int Index, bool IsHigh, int Confirmed)> Turns(double[] high, double[] low, double[] atr, int start, int n)
    {
        List<(int Index, bool IsHigh, int Confirmed)> result = [];
        int direction = 0; // +1 looking for a high, -1 for a low, 0 for whichever comes first
        int top = start, bottom = start;
        for (int i = start + 1; i < n; i++)
        {
            if (direction >= 0 && high[i] >= high[top])
                top = i;
            if (direction <= 0 && low[i] <= low[bottom])
                bottom = i;

            if (direction >= 0 && i > top && high[top] - low[i] >= ReactionAtr * atr[top])
            {
                if (i - top <= ReactionCandles)
                    result.Add((top, true, i));
                direction = -1;
                bottom = top + 1;
                for (int j = top + 2; j <= i; j++)
                {
                    if (low[j] < low[bottom])
                        bottom = j;
                }
            }
            else if (direction <= 0 && i > bottom && high[i] - low[bottom] >= ReactionAtr * atr[bottom])
            {
                if (i - bottom <= ReactionCandles)
                    result.Add((bottom, false, i));
                direction = 1;
                top = bottom + 1;
                for (int j = bottom + 2; j <= i; j++)
                {
                    if (high[j] > high[top])
                        top = j;
                }
            }
        }
        return result;
    }


    /// <summary>
    /// The zone of one turn: from the outermost body of the turn and the candle on either side to the
    /// tip of the wick. A long wick is cut at MaxHeightAtr, seen from the bodies.
    /// </summary>
    private static (double Low, double High) ZoneOf(double[] open, double[] high, double[] low, double[] close,
        int start, int n, int index, bool isHigh, double unit)
    {
        int from = Math.Max(start, index - 1);
        int to = Math.Min(n - 1, index + 1);
        if (isHigh)
        {
            double body = double.MinValue;
            for (int j = from; j <= to; j++)
                body = Math.Max(body, Math.Max(open[j], close[j]));
            double top = Math.Min(Math.Max(high[index], body), body + MaxHeightAtr * unit);
            return (Math.Min(body, top - MinHeightAtr * unit), top);
        }
        else
        {
            double body = double.MaxValue;
            for (int j = from; j <= to; j++)
                body = Math.Min(body, Math.Min(open[j], close[j]));
            double bottom = Math.Max(Math.Min(low[index], body), body - MaxHeightAtr * unit);
            return (bottom, Math.Max(body, bottom + MinHeightAtr * unit));
        }
    }


    /// <summary>
    /// Whether the price still respects the zone. A break followed by a turn from the other side is a role
    /// reversal and fine; going through it twice without a turn in between means it was ignored. Gone when
    /// it was ignored as often as it held, or when the price went through and came back since the last turn.
    /// </summary>
    private static bool Holds(double[] close, int n, Reaction zone, List<int> tests, out int ignored)
    {
        ignored = 0;
        int side = 0;
        int breaksSinceTest = 0;
        bool testedSinceBreak = false;
        int next = 0;
        for (int i = tests[0]; i < n; i++)
        {
            if (next < tests.Count && tests[next] == i)
            {
                next++;
                testedSinceBreak = true;
                breaksSinceTest = 0;
            }

            int now = close[i] > zone.High ? 1 : close[i] < zone.Low ? -1 : 0;
            if (now == 0)
                continue;
            if (side != 0 && now != side)
            {
                breaksSinceTest++;
                if (!testedSinceBreak)
                    ignored++;
                testedSinceBreak = false;
            }
            side = now;
        }
        return ignored < tests.Count && breaksSinceTest <= 1;
    }


    private static double Median(double[] values)
    {
        Array.Sort(values);
        int half = values.Length / 2;
        return values.Length % 2 == 1 ? values[half] : (values[half - 1] + values[half]) / 2;
    }
}
