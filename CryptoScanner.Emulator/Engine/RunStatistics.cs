using System.Text.Json;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// The totals of an emulator run, from the positions of the run and its capital line: the one place
/// that fills the counts, sums and summary on the run row.
/// <para>
/// Until 11-12-2026 these were SQL queries on the Position table. Since then a run keeps its rows in
/// memory (RunStore); since 12-12-2026 its closed positions are counted while the run goes
/// (<see cref="RunTally"/>), so at the end only the open positions and the capital line are left. A run
/// whose positions are in the table is counted the same way in one go, so there is one calculation. The rules
/// are the ones the queries had; RunStatisticsEquivalenceTests keeps the old queries as the reference
/// and checks that both give the same.
/// </para>
/// </summary>
public static class RunStatistics
{
    /// <summary>
    /// Fill the counts and the summary of <paramref name="run"/> from all its positions at once (a run
    /// whose positions are in the Position table). See <see cref="Apply(CryptoEmulatorRun, RunTally, IReadOnlyList{RunPosition}, int, IReadOnlyList{AssetSnapshotTools.AssetSnapshotDay})"/>.
    /// </summary>
    public static void Apply(CryptoEmulatorRun run, IReadOnlyList<RunPosition> positions, int signalCount,
        IReadOnlyList<AssetSnapshotTools.AssetSnapshotDay> days)
    {
        (RunTally closed, List<RunPosition> open) = RunTally.Of(positions);
        Apply(run, closed, open, signalCount, days);
    }


    /// <summary>
    /// Fill the counts and the summary of <paramref name="run"/>: <paramref name="tally"/> holds the
    /// closed positions, counted while the run went (RunStore); <paramref name="others"/> are the lines
    /// of the positions still open, plus - while the run is still going - those that closed this minute
    /// and are not counted yet. <paramref name="days"/> is the capital line of the run; an empty one
    /// leaves the values that come from it alone, so a recalculation without snapshots cannot wipe what
    /// a finished run stored.
    /// </summary>
    public static void Apply(CryptoEmulatorRun run, RunTally tally, IReadOnlyList<RunPosition> others, int signalCount,
        IReadOnlyList<AssetSnapshotTools.AssetSnapshotDay> days)
    {
        (RunTally closed, List<RunPosition> open) = tally.With(others);

        // Because we delete the signals afterwards (db gets way to large)
        if (signalCount > 0)
            run.SignalCount = signalCount;
        run.PositionCount = closed.Count + open.Count;

        // Outcome split. Open = no CloseTime yet. Timeout = the entry order never filled (status
        // Timeout) — it never became a real trade, so it is excluded from Won/Lost and counted on its
        // own. Cancelled = replaced by a newer signal before filling. Expired = closed at market because
        // the maximum duration ran out, a real trade, so it stays in Won/Lost. The remaining closed
        // positions are won/lost on their realised Profit (RunTally.Add).
        run.PositionsOpen = open.Count;
        run.PositionsTimeout = closed.Timeout;
        run.PositionsCancelled = closed.Cancelled;
        run.PositionsExpired = closed.Expired;
        run.PositionsWon = closed.Won;
        run.PositionsLost = closed.Lost;

        // Realised result and the capital behind it, over the closed positions (the same scope), so the
        // Results grid can show the total return as a percentage: 100 * Profit / Invested.
        run.Profit = closed.Profit;
        run.Invested = closed.Invested;

        ApplySummary(run, closed, open, days);
    }


    /// <summary>
    /// The part of the run row that is DERIVED from its positions: peak capital and peak position
    /// count, the long/short split, the average winner and loser, the position durations, the DCA
    /// breakdown, the digest with the risk checks, and the capital use.
    /// <para>
    /// Everything but the digest and the capital use is scoped to the positions that actually put money
    /// to work (<see cref="RunPosition.IsTraded"/>): a cancelled or timed-out entry never became a trade
    /// and would otherwise drag every average towards zero.
    /// </para>
    /// </summary>
    private static void ApplySummary(CryptoEmulatorRun run, RunTally closed, IReadOnlyList<RunPosition> open,
        IReadOnlyList<AssetSnapshotTools.AssetSnapshotDay> days)
    {
        (decimal peakMoney, int peakPositions) = closed.Peak();
        run.PeakInvested = peakMoney;
        run.PeakPositions = peakPositions;

        // The deepest fall from an earlier high, over the daily capital totals of the run (open point 47)
        run.MaxDrawdownPercentage = EmulatorDb.MaxDrawdownPercentage(days);

        // The same series in USDT, and the series itself, so what was under water outlives the
        // snapshots. Left alone when there are no snapshots: an empty series says nothing, and it
        // must not wipe the values a finished run already stored.
        if (days.Count > 0)
        {
            (decimal amount, DateTime? day) = EmulatorDb.OpenDrawdown(days);
            run.OpenDrawdown = amount;
            run.OpenDrawdownDate = day;
            run.UlcerIndex = AccountReturn.UlcerIndex(days.Select(d => d.Value).ToList());
            run.EquityCurveJson = EmulatorDb.EquityCurveJson(days);
        }

        // Long and short kept apart. A short's stop sits nearer and its target further, so a
        // directional claim can only be made per side - the aggregate hides exactly that.
        run.PositionsLong = closed.TradedLong;
        run.PositionsShort = closed.TradedShort;
        run.ProfitLong = closed.ProfitLong;
        run.ProfitShort = closed.ProfitShort;

        // The still-open positions per side, valued at the price of the last snapshot day - the same
        // price the equity curve (and with it the run's Unrealized/Total PnL) uses. Left alone without
        // snapshots, like the equity curve.
        int longSide = (int)CryptoTradeSide.Long;
        if (days.Count > 0)
        {
            run.UnrealizedPnlLong = open.Where(p => p.OpenPnl != null && p.Side == longSide).Sum(p => p.OpenPnl!.Value);
            run.UnrealizedPnlShort = open.Where(p => p.OpenPnl != null && p.Side != longSide).Sum(p => p.OpenPnl!.Value);
        }

        // Mean winner and mean loser. With PositionsOpen they say what the run becomes if every
        // still-open position ends as the average winner, and as the average loser.
        run.AverageWin = closed.WinCount > 0 ? closed.WinSum / closed.WinCount : 0m;
        run.AverageLoss = closed.LossCount > 0 ? closed.LossSum / closed.LossCount : 0m;

        // Durations, so the Results grid does not have to aggregate the positions on every refresh
        run.AvgDurationSec = closed.DurationCount > 0 ? closed.DurationSum / closed.DurationCount : null;
        run.MinDurationSec = closed.DurationCount > 0 ? closed.DurationMin : null;
        run.MaxDurationSec = closed.DurationCount > 0 ? closed.DurationMax : null;

        // The DCA breakdown, on PartCount (the parts that actually FILLED) and not on ActiveDca -
        // that one is a bool saying a DCA order is still pending.
        List<CryptoDcaBucket> breakdown = [.. closed.DcaBuckets];
        run.DcaBreakdownJson = breakdown.Count > 0 ? JsonSerializer.Serialize(breakdown) : null;

        // One line per position; the risk checks are read from it before it is stored compressed
        string? digest = closed.Digest(open);
        EmulatorDb.ApplyRiskMetrics(run, RunRiskMetrics.FromDigest(digest, run.FromDate, run.ToDate));
        run.PositionDigestJson = PositionDigest.Pack(digest);

        // How much of the account was at work in trades, exact from the fills, against the average
        // account value of the equity curve - the one already stored when there are no snapshots.
        decimal? accountValue = days.Count > 0 ? days.Average(d => d.Value) : RunCapitalUse.AverageAccountValue(run.EquityCurveJson);
        EmulatorDb.ApplyCapitalUse(run, closed.CapitalUse(open, run.FromDate, run.ToDate, accountValue));
    }


    /// <summary>
    /// Peak capital and the peak number of simultaneously open positions, in one pass: every traded
    /// position is an open event (its final Invested, at its CreateTime) and a close event, a running
    /// total goes over them in time order and the high-water mark of both is kept.
    /// <para>
    /// At an identical moment the closes go first (ordered on the amount, the negative ones in front),
    /// so a position that frees its money in the same minute another one takes it does not stack -
    /// the conservative reading, stable when many positions open on the same candle.
    /// </para>
    /// <para>
    /// Note 31-10-2026: a different basis than the capital use next to it (RunCapitalUse: every
    /// filled entry and DCA from its own fill, a position still open until the end of the period), so
    /// the two do not add up. Pinned down by RunSummaryPeakTests, including that an open position is
    /// left out.
    /// </para>
    /// </summary>
    public static (decimal Money, int Positions) Peak(IEnumerable<RunPosition> traded) =>
        RunTally.Of(traded.Where(p => p.CloseTime != null)).Closed.Peak();
}
