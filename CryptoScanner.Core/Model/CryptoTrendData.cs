using CryptoScanner.Core.Enums;

namespace CryptoScanner.Core.Model;

// Last calculated trend & date for a symbol/interval
// (needs to be calculated each time a candle is finished on a interval)
public class CryptoTrendData
{
    public CandleTime? Time { get; set; }
    public float? Percentage { get; set; } // only for symbol level
    public CryptoTrendIndicator Trend { get; set; }

    // 1 candle back
    public CandleTime? PrevTime { get; set; }
    //public float? PrevPercentage { get; set; } // only for symbol level
    public CryptoTrendIndicator LastTrend { get; set; } = CryptoTrendIndicator.Unknown;
    public CryptoTrendIndicator PrevTrend { get; set; }

    // Chronological list of BOS/CHoCH structure events detected by TrendIntervalBos.
    // Time and Price refer to the swing-point candle at which the break occurred,
    // NOT the candle on which the calculation was last run.
    public List<StructureEvent> StructureEvents { get; } = [];

    // The level a turn up (down) has to break or just broke, see TrendIntervalBos. Null when not known.
    public StructureTurn? TurnUp { get; set; }
    public StructureTurn? TurnDown { get; set; }

    public StructureEvent? LastChoCh()
    {
        for (int i = StructureEvents.Count - 1; i >= 0; i--)
            if (StructureEvents[i].Type == CryptoStructureEvent.ChoCh)
                return StructureEvents[i];
        return null;
    }
    // Tracks the event time of the last fired signal PER STRATEGY — prevents re-firing on the
    // same event. Indexed per strategy because multiple strategies share this trend-data slot
    // (e.g. choch.primary and choch.primary.pullback both read TrendBosPrimary); if they
    // shared a single field the first one to fire would block the others on the same event.
    public Dictionary<string, CandleTime> LastFiredStructureEventTimes { get; } = [];

    /// <summary>
    /// Whether this strategy already fired on the last CHoCH, or on something later than it. Comparing the
    /// two times for equality is not enough (30-12-2026):
    /// - the oldest pivots drop out of the 500 candles window, and with that the last CHoCH can become an
    ///   OLDER one than the one already fired;
    /// - the swing that broke the level can still extend, which moves the event to a later candle while it
    ///   is the same change of character. It only counts as a new one when the previous trend showed itself
    ///   again after the fired one: a structure event in the opposite direction in between.
    /// </summary>
    public bool LastChoChAlreadyFired(string strategy)
    {
        if (!LastFiredStructureEventTimes.TryGetValue(strategy, out CandleTime firedAt))
            return false;

        for (int i = StructureEvents.Count - 1; i >= 0; i--)
        {
            StructureEvent last = StructureEvents[i];
            if (last.Type != CryptoStructureEvent.ChoCh)
                continue;
            if (last.Time <= firedAt)
                return true;

            for (int j = i - 1; j >= 0; j--)
            {
                if (StructureEvents[j].TrendAfter != last.TrendAfter)
                    return firedAt > StructureEvents[j].Time;
            }
            // Nothing of the opposite trend left in the window: a fired event is not known to be the same
            return false;
        }
        return false;
    }

    // Last confirmed ZigZag pivot — used by AllowStepIn to detect pullbacks after a signal.
    // 'H' = swing high, 'L' = swing low.
    public char? LastPivotType { get; set; }
    public decimal? LastPivotValue { get; set; }
    public CandleTime? LastPivotTime { get; set; }

    // Pivot one before LastPivot — opposite type by ZigZag construction (a high is always
    // preceded by a low and vice versa). Lets consumers reach BOTH the most recent low and
    // the most recent high in one lookup, without walking the ZigZag list. Filled from
    // ZigZagList[^2] when at least two pivots exist; null until the second pivot forms.
    public char? PrevPivotType { get; set; }
    public decimal? PrevPivotValue { get; set; }
    public CandleTime? PrevPivotTime { get; set; }


    public bool HasBosAfterLastChoCh()
    {
        for (int i = StructureEvents.Count - 1; i >= 0; i--)
        {
            if (StructureEvents[i].Type == CryptoStructureEvent.Bos)
                return true;
            if (StructureEvents[i].Type == CryptoStructureEvent.ChoCh)
                return false;
        }
        return false;
    }

    /// <summary>The first BOS after the last CHoCH, the one that confirms the new trend; null when there is none yet.</summary>
    public StructureEvent? FirstBosAfterLastChoCh()
    {
        StructureEvent? first = null;
        for (int i = StructureEvents.Count - 1; i >= 0; i--)
        {
            if (StructureEvents[i].Type == CryptoStructureEvent.ChoCh)
                return first;
            if (StructureEvents[i].Type == CryptoStructureEvent.Bos)
                first = StructureEvents[i];
        }
        return null;
    }

    public void Reset()
    {
        Time = null;
        Percentage = null;
        Trend = CryptoTrendIndicator.Unknown;

        PrevTime = null;
        //PrevPercentage = null;
        LastTrend = CryptoTrendIndicator.Unknown;
        PrevTrend = CryptoTrendIndicator.Unknown;

        StructureEvents.Clear();
        TurnUp = null;
        TurnDown = null;
        LastFiredStructureEventTimes.Clear();

        LastPivotType = null;
        LastPivotValue = null;
        LastPivotTime = null;

        PrevPivotType = null;
        PrevPivotValue = null;
        PrevPivotTime = null;
    }
}
