using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using System.Text;

namespace CryptoScanner.Core.Trend;


/// <summary>
/// Trend interpretation using BOS (Break of Structure) and CHoCH (Change of Character).
///
/// Unlike Dow Theory which requires two consecutive confirming swing points (e.g. HH + HL),
/// a single structural break is sufficient here:
///   - In a bearish trend: a Higher High → CHoCH → switches trend to Bullish
///   - In a bullish trend: a Lower Low  → CHoCH → switches trend to Bearish
///   - Same direction:     Higher High in uptrend / Lower Low in downtrend → BOS (continuation)
///
/// This makes BOS/CHoCH faster than Dow Theory, at the cost of potentially more reversals.
///
/// The window/indicator setup used to live here in CalculateAsync; that orchestration
/// is now shared with the Dow interpretation through <see cref="TrendCalculator.CalculateBothAsync"/>.
/// </summary>
public class TrendIntervalBos
{
    /// <summary>
    /// Interpret zigzag swing points using BOS/CHoCH logic.
    /// Returns the resulting trend (Bullish/Bearish/Unknown) and reports the most
    /// recent structural event (its swing-point candle and price) via out parameters.
    /// Callers use that event info so downstream signals can report the actual
    /// break-candle price instead of the close of the latest candle.
    /// </summary>
    public static CryptoTrendIndicator InterpretZigZagPoints(ZigZagIndicator indicator, StringBuilder? log,
        out List<StructureEvent> structureEvents)
        => InterpretZigZagPoints(indicator, log, out structureEvents, out _, out _);

    /// <summary>
    /// The same, plus the turn up and the turn down: the level that is to be broken while the trend still
    /// goes the other way, and after the CHoCH the level that was broken, up to the next CHoCH back. A level
    /// is thereby known before the swing that breaks it is confirmed (choch.primary.pullback, 30-12-2026).
    /// </summary>
    public static CryptoTrendIndicator InterpretZigZagPoints(ZigZagIndicator indicator, StringBuilder? log,
        out List<StructureEvent> structureEvents, out StructureTurn? turnUp, out StructureTurn? turnDown)
    {
        turnUp = null;
        turnDown = null;
        // Skip dummy pivots — these are provisional points added by TryAddDummyPoints when
        // price has ALREADY broken the last swing high/low but the underlying pivot candle
        // is not yet confirmed by the Lance Beggs buffer (it can still shift to a later
        // candle as price continues to extend). Treating them as real pivots makes BOS/CHoCH
        // fire prematurely AND repeatedly with shifting timestamps, which defeats the
        // LastFiredStructureEventTimes guard in SignalChoch.
        // TrendInterval (Dow) gets away with not filtering dummies because its 'count > 1'
        // damping requires two consecutive contra-trend pivots before flipping — BOS lacks
        // that buffer and flips on a single break, so dummies must be excluded here.
        //var zigZagList = indicator.ZigZagList.Where(z => !z.Dummy).ToList();
        // Walked in place instead of copied: this runs for every stale interval on every trend
        // recalculation, and the copy was a new list each time for the same points.
        List<ZigZagResult> zigZagList = indicator.ZigZagList;
        int realCount = 0;
        int first = -1;
        int second = -1;
        for (int i = 0; i < zigZagList.Count; i++)
        {
            if (zigZagList[i].Dummy)
                continue;
            if (first < 0)
                first = i;
            else if (second < 0)
                second = i;
            realCount++;
        }

        CryptoTrendIndicator trend = CryptoTrendIndicator.Unknown;
        structureEvents = [];

        if (log != null)
        {
            log.AppendLine("");
            log.AppendLine($"BOS/CHoCH ZigZag points={realCount} (dummies excluded):");
        }

        if (realCount < 2)
        {
            log?.AppendLine($"Not enough zigzag points, trend={trend}");
            return trend;
        }


        // Two parallel tracking pairs:
        //   protectedHigh / protectedLow  — the STRUCTURAL level: only updated on an actual
        //                                   break (HH > protectedHigh or LL < protectedLow).
        //                                   This is what BOS/CHoCH compares against.
        //   recentHigh / recentLow        — the MOST RECENT pivot of each type: updated on
        //                                   every pivot. Used to reset the protected level
        //                                   of the OPPOSITE type when a CHoCH flips the trend.
        //
        // The old implementation updated lastHigh/lastLow on every pivot, which made the
        // protected level drift down with every LH inside a downtrend (and up with every HL
        // inside an uptrend), eventually triggering a false CHoCH on a minor reactionary move
        // even though price never actually broke the structural high/low.
        //
        // Since 30-12-2026 a BOS moves the OPPOSITE protected level along with the trend: a new high in an
        // uptrend puts the protected low on the lowest low since the previous protected high, the low the
        // rise to that new high started from (a downtrend mirrored). It used to stay at the start of the
        // whole trend, so a trend practically never ended, and the events that did come out depended on
        // which pivot happened to be the oldest one in the 500 candles window. A higher low without a new
        // high still moves nothing, so the false CHoCH described above does not come back.
        //   lowSinceHigh / highSinceLow   — the extreme since the protected level of the other side was set.
        double protectedHigh;
        double protectedLow;
        double recentHigh;
        double recentLow;
        double? lowSinceHigh = null;
        double? highSinceLow = null;
        // The candles of the two protected levels, only read for the side the trend goes to
        CandleTime protectedHighTime = zigZagList[zigZagList[first].PointType == 'H' ? first : second].Candle.OpenTime;
        CandleTime protectedLowTime = zigZagList[zigZagList[first].PointType == 'L' ? first : second].Candle.OpenTime;
        if (zigZagList[second].Value > zigZagList[first].Value)
        {
            recentLow = protectedLow = zigZagList[first].Value;
            recentHigh = protectedHigh = zigZagList[second].Value;
            trend = CryptoTrendIndicator.Bullish;
        }
        else
        {
            recentLow = protectedLow = zigZagList[second].Value;
            recentHigh = protectedHigh = zigZagList[first].Value;
            trend = CryptoTrendIndicator.Bearish;
        }

        for (int i = second + 1; i < zigZagList.Count; i++)
        {
            var zigZag = zigZagList[i];
            if (zigZag.Dummy)
                continue;
            CryptoStructureEvent structureEvent = CryptoStructureEvent.None;
            // The level this swing has to break, taken before a break moves it
            double brokenLevel = zigZag.PointType == 'H' ? protectedHigh : protectedLow;

            if (zigZag.PointType == 'H')
            {
                if (zigZag.Value > protectedHigh)
                {
                    if (trend == CryptoTrendIndicator.Bearish)
                    {
                        // Higher High beyond the protected high in a downtrend
                        //   = Change of Character → reversal to Bullish.
                        // Reset the opposite protected level to the most recent low (= the
                        // bottom of the just-ended downtrend leg) so a future CHoCH-back to
                        // bearish can fire when price breaks THAT low, not the prehistoric one.
                        structureEvent = CryptoStructureEvent.ChoCh;
                        trend = CryptoTrendIndicator.Bullish;
                        turnUp = new((decimal)protectedHigh, (decimal)protectedLow, protectedLowTime);
                        protectedLow = recentLow;
                    }
                    else
                    {
                        // Higher High in an uptrend = Break of Structure (continuation)
                        structureEvent = CryptoStructureEvent.Bos;
                        if (lowSinceHigh != null)
                            protectedLow = lowSinceHigh.Value;
                    }
                    protectedHigh = zigZag.Value;
                    protectedHighTime = zigZag.Candle.OpenTime;
                    lowSinceHigh = null;
                }
                // else: this is a Lower High inside the current trend — no event, and the
                // protected high stays put. Only the recent tracker moves.
                recentHigh = zigZag.Value;
                if (highSinceLow == null || zigZag.Value > highSinceLow)
                    highSinceLow = zigZag.Value;
            }
            else // 'L'
            {
                if (zigZag.Value < protectedLow)
                {
                    if (trend == CryptoTrendIndicator.Bullish)
                    {
                        // Lower Low beyond the protected low in an uptrend → CHoCH to Bearish.
                        // Reset opposite protected level to the most recent high.
                        structureEvent = CryptoStructureEvent.ChoCh;
                        trend = CryptoTrendIndicator.Bearish;
                        turnDown = new((decimal)protectedLow, (decimal)protectedHigh, protectedHighTime);
                        protectedHigh = recentHigh;
                    }
                    else
                    {
                        // Lower Low in a downtrend = Break of Structure (continuation)
                        structureEvent = CryptoStructureEvent.Bos;
                        if (highSinceLow != null)
                            protectedHigh = highSinceLow.Value;
                    }
                    protectedLow = zigZag.Value;
                    protectedLowTime = zigZag.Candle.OpenTime;
                    highSinceLow = null;
                }
                // else: Higher Low inside the current trend — no event, protected low stays.
                recentLow = zigZag.Value;
                if (lowSinceHigh == null || zigZag.Value < lowSinceHigh)
                    lowSinceHigh = zigZag.Value;
            }

            if (structureEvent != CryptoStructureEvent.None)
            {
                structureEvents.Add(new StructureEvent(zigZag.Candle!.OpenTime, structureEvent, (decimal)zigZag.Value, trend, (decimal)brokenLevel));
            }

            if (log != null)
            {
                if (structureEvent != CryptoStructureEvent.None)
                    log.AppendLine($"date={zigZag.Candle!.Date.ToLocalTime()} {zigZag.PointType} {zigZag.Value:N8} {structureEvent}, trend={trend}");
                else
                    log.AppendLine($"date={zigZag.Candle!.Date.ToLocalTime()} {zigZag.PointType} {zigZag.Value:N8} trend={trend}");
            }
        }

        // The turn that is still to come, against the trend of now
        if (trend == CryptoTrendIndicator.Bearish)
            turnUp = new((decimal)protectedHigh, (decimal)protectedLow, protectedLowTime);
        else
            turnDown = new((decimal)protectedLow, (decimal)protectedHigh, protectedHighTime);

        log?.AppendLine("");
        return trend;
    }
}
