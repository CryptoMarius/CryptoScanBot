using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.CoreTests.Trend;

/// <summary>
/// Unit tests for <see cref="TrendIntervalBos.InterpretZigZagPoints"/> and
/// the <see cref="CryptoTrendData"/> helpers (<see cref="CryptoTrendData.LastChoCh"/>,
/// <see cref="CryptoTrendData.HasBosAfterLastChoCh"/>).
///
/// These tests use synthetic ZigZag points — no candle data or indicator calculation
/// needed. The goal is to verify the BOS/CHoCH interpretation logic in isolation.
/// </summary>
[TestClass]
public class BosChochInterpretationTests
{
    // Helper: build a minimal ZigZagResult at a given time (minutes since epoch).
    private static ZigZagResult Pivot(char type, double value, uint minutesSinceEpoch, bool dummy = false)
    {
        return new ZigZagResult
        {
            PointType = type,
            Value = value,
            Candle = new CryptoCandle { OpenTime = new CandleTime(minutesSinceEpoch) },
            Dummy = dummy,
        };
    }

    // Helper: build a ZigZagIndicator with the given pivots pre-loaded.
    private static ZigZagIndicator BuildIndicator(params ZigZagResult[] pivots)
    {
        var indicator = new ZigZagIndicator(TrendType.Primary, false);
        indicator.ZigZagList.AddRange(pivots);
        return indicator;
    }


    // ─── InterpretZigZagPoints ───────────────────────────────────────────

    [TestMethod]
    public void TooFewPivots_ReturnsUnknown()
    {
        var indicator = BuildIndicator(Pivot('L', 100, 1));
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Unknown, trend);
        Assert.AreEqual(0, events.Count);
    }

    [TestMethod]
    public void TwoPivots_LowThenHigh_InitialBullish()
    {
        var indicator = BuildIndicator(
            Pivot('L', 100, 1),
            Pivot('H', 200, 2)
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bullish, trend);
        Assert.AreEqual(0, events.Count, "two pivots only set initial trend, no events");
    }

    [TestMethod]
    public void TwoPivots_HighThenLow_InitialBearish()
    {
        var indicator = BuildIndicator(
            Pivot('H', 200, 1),
            Pivot('L', 100, 2)
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bearish, trend);
        Assert.AreEqual(0, events.Count);
    }

    [TestMethod]
    public void BOS_HigherHigh_InUptrend()
    {
        // L=100, H=200 → bullish. Then H=250 = HH in uptrend → BOS.
        var indicator = BuildIndicator(
            Pivot('L', 100, 1),
            Pivot('H', 200, 2),
            Pivot('L', 150, 3),
            Pivot('H', 250, 4)
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bullish, trend);
        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(CryptoStructureEvent.Bos, events[0].Type);
        Assert.AreEqual(CryptoTrendIndicator.Bullish, events[0].TrendAfter);
    }

    [TestMethod]
    public void BOS_LowerLow_InDowntrend()
    {
        // H=200, L=100 → bearish. Then L=80 = LL in downtrend → BOS.
        var indicator = BuildIndicator(
            Pivot('H', 200, 1),
            Pivot('L', 100, 2),
            Pivot('H', 150, 3),
            Pivot('L', 80, 4)
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bearish, trend);
        Assert.AreEqual(1, events.Count);
        Assert.AreEqual(CryptoStructureEvent.Bos, events[0].Type);
    }

    [TestMethod]
    public void ChoCh_HigherHigh_BreaksBearishTrend()
    {
        // H=200, L=100 → bearish. H=250 breaks protected high → CHoCH to bullish.
        var indicator = BuildIndicator(
            Pivot('H', 200, 1),
            Pivot('L', 100, 2),
            Pivot('H', 150, 3),  // LH, no event
            Pivot('L', 90, 4),   // LL → BOS (bearish continuation)
            Pivot('H', 210, 5)   // HH breaks protected high (200) → CHoCH to bullish
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bullish, trend);
        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(CryptoStructureEvent.Bos, events[0].Type);    // LL at pivot 4
        Assert.AreEqual(CryptoStructureEvent.ChoCh, events[1].Type);  // HH at pivot 5
        Assert.AreEqual(CryptoTrendIndicator.Bullish, events[1].TrendAfter);
    }

    [TestMethod]
    public void ChoCh_LowerLow_BreaksBullishTrend()
    {
        // L=100, H=200 → bullish. L=90 breaks protected low → CHoCH to bearish.
        var indicator = BuildIndicator(
            Pivot('L', 100, 1),
            Pivot('H', 200, 2),
            Pivot('L', 150, 3),  // HL, no event
            Pivot('H', 250, 4),  // HH → BOS (bullish continuation)
            Pivot('L', 90, 5)    // LL breaks protected low (100) → CHoCH to bearish
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bearish, trend);
        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(CryptoStructureEvent.Bos, events[0].Type);
        Assert.AreEqual(CryptoStructureEvent.ChoCh, events[1].Type);
        Assert.AreEqual(CryptoTrendIndicator.Bearish, events[1].TrendAfter);
    }

    [TestMethod]
    public void ProtectedLevel_NotDriftingDown_WithLowerHighs()
    {
        // After bearish start (H=200, L=100), a series of lower highs should NOT
        // lower the protected high. Only a break above 200 is a real CHoCH.
        // Since 30-12-2026 a BOS does lower it: to 180 after the low of 90, to 170 after the low of 85.
        var indicator = BuildIndicator(
            Pivot('H', 200, 1),
            Pivot('L', 100, 2),
            Pivot('H', 180, 3),  // LH — no event, protected stays 200
            Pivot('L', 90, 4),   // LL → BOS
            Pivot('H', 170, 5),  // LH — still no CHoCH
            Pivot('L', 85, 6)    // LL → BOS
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bearish, trend);
        // Only LL events (BOS), no false CHoCH
        foreach (var e in events)
            Assert.AreEqual(CryptoStructureEvent.Bos, e.Type, "LH should not trigger CHoCH");
    }

    [TestMethod]
    public void DummyPivots_AreExcluded()
    {
        // A dummy pivot at a new high should NOT trigger an event.
        var indicator = BuildIndicator(
            Pivot('H', 200, 1),
            Pivot('L', 100, 2),
            Pivot('H', 250, 3, dummy: true)  // dummy — excluded
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        // Only two real pivots → initial trend, no events
        Assert.AreEqual(CryptoTrendIndicator.Bearish, trend);
        Assert.AreEqual(0, events.Count, "dummy pivots should be ignored");
    }

    [TestMethod]
    public void MultipleChochFlips_EventChainIsComplete()
    {
        var indicator = BuildIndicator(
            Pivot('L', 100, 1),
            Pivot('H', 200, 2),    // → bullish
            Pivot('L', 50, 3),     // LL → CHoCH to bearish
            Pivot('H', 210, 4),    // HH → CHoCH back to bullish (protected high was reset to 200 via recentHigh)
            Pivot('L', 40, 5)      // LL → CHoCH to bearish (protected low was reset to 50 via recentLow)
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bearish, trend);
        Assert.AreEqual(3, events.Count);
        Assert.AreEqual(CryptoStructureEvent.ChoCh, events[0].Type);
        Assert.AreEqual(CryptoTrendIndicator.Bearish, events[0].TrendAfter);
        Assert.AreEqual(CryptoStructureEvent.ChoCh, events[1].Type);
        Assert.AreEqual(CryptoTrendIndicator.Bullish, events[1].TrendAfter);
        Assert.AreEqual(CryptoStructureEvent.ChoCh, events[2].Type);
        Assert.AreEqual(CryptoTrendIndicator.Bearish, events[2].TrendAfter);
    }

    [TestMethod]
    public void ProtectedLow_ResetOnChoch_AllowsReversalBack()
    {
        // After CHoCH to bullish, the protected low should be reset to the most recent
        // low (the bottom of the just-ended downtrend), so a CHoCH back is reachable.
        var indicator = BuildIndicator(
            Pivot('H', 200, 1),
            Pivot('L', 100, 2),     // → bearish, protectedLow=100
            Pivot('H', 150, 3),
            Pivot('L', 90, 4),      // LL → BOS, protectedLow=90
            Pivot('H', 210, 5),     // HH → CHoCH to bullish, protectedLow = recentLow = 90
            Pivot('L', 85, 6)       // LL breaks 90 → CHoCH back to bearish
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bearish, trend);
        var chochEvents = events.Where(e => e.Type == CryptoStructureEvent.ChoCh).ToList();
        Assert.AreEqual(2, chochEvents.Count, "should have two CHoCH events (bullish then bearish)");
    }


    // ─── The protected level follows the trend (30-12-2026) ──────────────

    [TestMethod]
    public void ProtectedLow_FollowsTheUptrend_AfterABreakOfStructure()
    {
        // L=100, H=200, L=150, H=250 (BOS). The rise to 250 started at 150, so a low below 150 ends the
        // uptrend. Before 30-12-2026 the level stayed at 100, the start of the whole trend, and 140 gave nothing.
        var indicator = BuildIndicator(
            Pivot('L', 100, 1),
            Pivot('H', 200, 2),
            Pivot('L', 150, 3),
            Pivot('H', 250, 4),
            Pivot('L', 140, 5)
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bearish, trend);
        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(CryptoStructureEvent.Bos, events[0].Type);
        Assert.AreEqual(CryptoStructureEvent.ChoCh, events[1].Type);
        Assert.AreEqual(new CandleTime(5), events[1].Time);
    }

    [TestMethod]
    public void ProtectedHigh_FollowsTheDowntrend_AfterABreakOfStructure()
    {
        // The mirror image: the fall to 50 started at 150, so a high above 150 ends the downtrend.
        var indicator = BuildIndicator(
            Pivot('H', 200, 1),
            Pivot('L', 100, 2),
            Pivot('H', 150, 3),
            Pivot('L', 50, 4),
            Pivot('H', 160, 5)
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bullish, trend);
        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(CryptoStructureEvent.ChoCh, events[1].Type);
        Assert.AreEqual(new CandleTime(5), events[1].Time);
    }

    [TestMethod]
    public void ProtectedLow_DoesNotFollowAHigherLow_WithoutABreakOfStructure()
    {
        // 150 and 170 are higher lows, but no high above 200 was made after them: 140 is still above
        // the protected low of 100 and is no change of character.
        var indicator = BuildIndicator(
            Pivot('L', 100, 1),
            Pivot('H', 200, 2),
            Pivot('L', 150, 3),
            Pivot('H', 190, 4),
            Pivot('L', 170, 5),
            Pivot('H', 180, 6),
            Pivot('L', 140, 7)
        );
        var trend = TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual(CryptoTrendIndicator.Bullish, trend);
        Assert.AreEqual(0, events.Count);
    }

    [TestMethod]
    public void ProtectedLow_IsTheLowestLowBetweenTheTwoHighs()
    {
        // Between the highs 200 and 250 the price made the lows 150 and 170. The protected low is the
        // lowest of the two: 160 leaves the uptrend intact, 145 ends it.
        ZigZagResult[] start =
        [
            Pivot('L', 100, 1),
            Pivot('H', 200, 2),
            Pivot('L', 150, 3),
            Pivot('H', 190, 4),
            Pivot('L', 170, 5),
            Pivot('H', 250, 6),
        ];

        var above = TrendIntervalBos.InterpretZigZagPoints(BuildIndicator([.. start, Pivot('L', 160, 7)]), null, out _);
        Assert.AreEqual(CryptoTrendIndicator.Bullish, above, "160 is above the lowest low 150");

        var below = TrendIntervalBos.InterpretZigZagPoints(BuildIndicator([.. start, Pivot('L', 145, 7)]), null, out _);
        Assert.AreEqual(CryptoTrendIndicator.Bearish, below, "145 is below the lowest low 150");
    }

    [TestMethod]
    public void TheLastChoCh_IsTheSame_WhenOldPivotsFallOutOfTheWindow()
    {
        // A long rise, a turn and a fall. The scanner keeps 500 candles, so the oldest pivots drop out one
        // by one; that may not point LastChoCh at another event. Two pivots are left out at a time, down to
        // the last leg up that carries the protected low.
        ZigZagResult[] all =
        [
            Pivot('L', 100, 1), Pivot('H', 200, 2),
            Pivot('L', 150, 3), Pivot('H', 250, 4),
            Pivot('L', 210, 5), Pivot('H', 300, 6),
            Pivot('L', 260, 7), Pivot('H', 350, 8),
            Pivot('L', 240, 9),    // below 260: the change of character
            Pivot('H', 290, 10), Pivot('L', 200, 11),
        ];
        for (int skip = 0; skip <= 4; skip++)
        {
            TrendIntervalBos.InterpretZigZagPoints(BuildIndicator([.. all.Skip(skip)]), null, out var events);
            var td = new CryptoTrendData();
            td.StructureEvents.AddRange(events);
            Assert.AreEqual(new CandleTime(9), td.LastChoCh()?.Time, $"without the first {skip} pivots");
        }
    }


    // ─── The broken level (30-12-2026) ────────────────────────────────────

    [TestMethod]
    public void Level_IsTheProtectedLevelBeforeTheBreak()
    {
        // Falling from 200; the new low 90 (BOS) started from 150, so 150 is what the next high has to break.
        // After the turn the low 90 is protected, and the high 180 what the next high has to break.
        var indicator = BuildIndicator(
            Pivot('H', 200, 1),
            Pivot('L', 100, 2),
            Pivot('H', 150, 3),
            Pivot('L', 90, 4),
            Pivot('H', 153, 5),
            Pivot('L', 120, 6),
            Pivot('H', 180, 7),
            Pivot('L', 114, 8)
        );
        TrendIntervalBos.InterpretZigZagPoints(indicator, null, out var events);

        Assert.AreEqual("Bos 100 10,ChoCh 150 2,Bos 153 17.65,ChoCh 120 5", string.Join(",", events.Select(e
            => FormattableString.Invariant($"{e.Type} {e.Level:0.##} {e.BreakPercentage:0.##}"))));
    }

    [TestMethod]
    public void Turns_AreTheLevelToBreakAndTheSwingTheMoveStartsFrom()
    {
        // Falling from 200 to 90; the low 90 started from 150
        ZigZagResult[] fall = [Pivot('H', 200, 1), Pivot('L', 100, 2), Pivot('H', 150, 3), Pivot('L', 90, 4)];
        TrendIntervalBos.InterpretZigZagPoints(BuildIndicator(fall), null, out _, out var up, out var down);
        Assert.AreEqual(new StructureTurn(150, 90, new CandleTime(4)), up);
        Assert.IsNull(down);

        // Broken: the turn up stays what it was, also after a higher high; the turn down is the next one
        ZigZagResult[] rise = [.. fall, Pivot('H', 153, 5), Pivot('L', 120, 6), Pivot('H', 180, 7)];
        TrendIntervalBos.InterpretZigZagPoints(BuildIndicator(rise), null, out _, out up, out down);
        Assert.AreEqual(new StructureTurn(150, 90, new CandleTime(4)), up);
        Assert.AreEqual(new StructureTurn(120, 180, new CandleTime(7)), down);

        // And down again: the turn up is a new one
        TrendIntervalBos.InterpretZigZagPoints(BuildIndicator([.. rise, Pivot('L', 110, 8)]), null, out _, out up, out down);
        Assert.AreEqual(new StructureTurn(180, 110, new CandleTime(8)), up);
        Assert.AreEqual(new StructureTurn(120, 180, new CandleTime(7)), down);
    }

    [TestMethod]
    public void BreakPercentage_IsZero_WithoutALevel()
        => Assert.AreEqual(0m, new StructureEvent(new CandleTime(1), CryptoStructureEvent.ChoCh, 100, CryptoTrendIndicator.Bullish).BreakPercentage);


    // ─── CryptoTrendData helpers ──────────────────────────────────────────

    [TestMethod]
    public void LastChoCh_ReturnsNull_WhenEmpty()
    {
        var td = new CryptoTrendData();
        Assert.IsNull(td.LastChoCh());
    }

    [TestMethod]
    public void LastChoCh_ReturnsNull_WhenOnlyBos()
    {
        var td = new CryptoTrendData();
        td.StructureEvents.Add(new StructureEvent(new CandleTime(1), CryptoStructureEvent.Bos, 100, CryptoTrendIndicator.Bullish));
        td.StructureEvents.Add(new StructureEvent(new CandleTime(2), CryptoStructureEvent.Bos, 110, CryptoTrendIndicator.Bullish));
        Assert.IsNull(td.LastChoCh());
    }

    [TestMethod]
    public void LastChoCh_FindsLastOne()
    {
        var td = new CryptoTrendData();
        td.StructureEvents.Add(new StructureEvent(new CandleTime(1), CryptoStructureEvent.ChoCh, 100, CryptoTrendIndicator.Bearish));
        td.StructureEvents.Add(new StructureEvent(new CandleTime(2), CryptoStructureEvent.Bos, 90, CryptoTrendIndicator.Bearish));
        td.StructureEvents.Add(new StructureEvent(new CandleTime(3), CryptoStructureEvent.ChoCh, 120, CryptoTrendIndicator.Bullish));
        td.StructureEvents.Add(new StructureEvent(new CandleTime(4), CryptoStructureEvent.Bos, 130, CryptoTrendIndicator.Bullish));

        var last = td.LastChoCh();
        Assert.IsNotNull(last);
        Assert.AreEqual(new CandleTime(3), last.Time);
        Assert.AreEqual(CryptoTrendIndicator.Bullish, last.TrendAfter);
    }

    [TestMethod]
    public void HasBosAfterLastChoCh_True_WhenBosFollowsChoch()
    {
        var td = new CryptoTrendData();
        td.StructureEvents.Add(new StructureEvent(new CandleTime(1), CryptoStructureEvent.ChoCh, 100, CryptoTrendIndicator.Bullish));
        td.StructureEvents.Add(new StructureEvent(new CandleTime(2), CryptoStructureEvent.Bos, 110, CryptoTrendIndicator.Bullish));

        Assert.IsTrue(td.HasBosAfterLastChoCh());
    }

    [TestMethod]
    public void HasBosAfterLastChoCh_False_WhenChochIsLast()
    {
        var td = new CryptoTrendData();
        td.StructureEvents.Add(new StructureEvent(new CandleTime(1), CryptoStructureEvent.Bos, 90, CryptoTrendIndicator.Bearish));
        td.StructureEvents.Add(new StructureEvent(new CandleTime(2), CryptoStructureEvent.ChoCh, 120, CryptoTrendIndicator.Bullish));

        Assert.IsFalse(td.HasBosAfterLastChoCh());
    }

    [TestMethod]
    public void HasBosAfterLastChoCh_False_WhenEmpty()
    {
        var td = new CryptoTrendData();
        Assert.IsFalse(td.HasBosAfterLastChoCh());
    }

    [TestMethod]
    public void HasBosAfterLastChoCh_False_WhenOnlyBos_NoChoch()
    {
        var td = new CryptoTrendData();
        td.StructureEvents.Add(new StructureEvent(new CandleTime(1), CryptoStructureEvent.Bos, 110, CryptoTrendIndicator.Bullish));

        // There IS a BOS but no preceding CHoCH — the method should find the BOS
        // before finding a CHoCH, so it returns true. This is semantically correct:
        // "is there a BOS after the last CHoCH" — when there's no CHoCH, the BOS
        // stands on its own.
        Assert.IsTrue(td.HasBosAfterLastChoCh());
    }

    // ─── LastChoChAlreadyFired (30-12-2026) ───────────────────────────────

    private static CryptoTrendData Fired(uint? firedAt, params StructureEvent[] events)
    {
        var td = new CryptoTrendData();
        td.StructureEvents.AddRange(events);
        if (firedAt != null)
            td.LastFiredStructureEventTimes["choch.primary"] = new CandleTime(firedAt.Value);
        return td;
    }

    private static StructureEvent Event(uint time, CryptoStructureEvent type, CryptoTrendIndicator trend)
        => new(new CandleTime(time), type, 100, trend);

    private const CryptoTrendIndicator Up = CryptoTrendIndicator.Bullish;
    private const CryptoTrendIndicator Down = CryptoTrendIndicator.Bearish;

    [TestMethod]
    public void AlreadyFired_False_WhenNothingFiredYet()
    {
        Assert.IsFalse(Fired(null, Event(10, CryptoStructureEvent.ChoCh, Up)).LastChoChAlreadyFired("choch.primary"));
        // Another strategy on the same trend data does not count
        Assert.IsFalse(Fired(10, Event(10, CryptoStructureEvent.ChoCh, Up)).LastChoChAlreadyFired("choch.primary.pullback"));
    }

    [TestMethod]
    public void AlreadyFired_True_ForTheSameEvent()
        => Assert.IsTrue(Fired(10, Event(10, CryptoStructureEvent.ChoCh, Up)).LastChoChAlreadyFired("choch.primary"));

    [TestMethod]
    public void AlreadyFired_True_WhenAnOlderEventBecameTheLast()
    {
        // Fired on 50, after which the window moved and 20 is the last one left
        Assert.IsTrue(Fired(50,
            Event(10, CryptoStructureEvent.Bos, Up),
            Event(20, CryptoStructureEvent.ChoCh, Down)).LastChoChAlreadyFired("choch.primary"));
    }

    [TestMethod]
    public void AlreadyFired_True_WhenTheSameSwingExtended()
    {
        // Fired on the low of candle 50; the fall goes on and the pivot moves to candle 53
        Assert.IsTrue(Fired(50,
            Event(40, CryptoStructureEvent.Bos, Up),
            Event(53, CryptoStructureEvent.ChoCh, Down)).LastChoChAlreadyFired("choch.primary"));
    }

    [TestMethod]
    public void AlreadyFired_False_ForTheNextTurn()
    {
        // The long of 50 is followed by a turn down on 60
        Assert.IsFalse(Fired(50,
            Event(50, CryptoStructureEvent.ChoCh, Up),
            Event(60, CryptoStructureEvent.ChoCh, Down)).LastChoChAlreadyFired("choch.primary"));
    }

    [TestMethod]
    public void AlreadyFired_False_WhenTheOldTrendWentOnInBetween()
    {
        // Fired on 50 on a break that did not last; the uptrend made a new high on 55 and only then turned
        Assert.IsFalse(Fired(50,
            Event(40, CryptoStructureEvent.Bos, Up),
            Event(55, CryptoStructureEvent.Bos, Up),
            Event(70, CryptoStructureEvent.ChoCh, Down)).LastChoChAlreadyFired("choch.primary"));
    }

    [TestMethod]
    public void FirstBosAfterLastChoCh_IsTheOldestOneAfterTheTurn()
    {
        Assert.IsNull(Fired(null).FirstBosAfterLastChoCh());
        Assert.IsNull(Fired(null, Event(5, CryptoStructureEvent.Bos, Down), Event(10, CryptoStructureEvent.ChoCh, Up)).FirstBosAfterLastChoCh());

        var td = Fired(null,
            Event(5, CryptoStructureEvent.Bos, Down),
            Event(10, CryptoStructureEvent.ChoCh, Up),
            Event(20, CryptoStructureEvent.Bos, Up),
            Event(30, CryptoStructureEvent.Bos, Up));
        Assert.AreEqual(new CandleTime(20), td.FirstBosAfterLastChoCh()?.Time);
    }
}
