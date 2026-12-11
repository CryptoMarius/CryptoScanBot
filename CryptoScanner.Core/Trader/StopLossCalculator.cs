using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Settings;

namespace CryptoScanner.Core.Trader;

/// <summary>
/// Pure, stateless stop-loss price calculator extracted from <see cref="PositionMonitor"/>.
///
/// Why this exists
/// ───────────────
/// By extracting the decision logic into a pure function with explicit inputs and no
/// dependency on GlobalData or CryptoPosition internals, every branch — signal SL, global SL,
/// fallback, and edge cases — can be covered by fast, deterministic unit tests.
///
/// The signal-SL is always preferred when present, regardless of how many DCA levels have
/// been filled. All DCA orders are placed at once when the entry fills, so the PartCount
/// has no bearing on which SL source to use. The anchor (ExtremeDcaPrice) already ensures
/// the SL sits beyond all DCA levels.
///
/// The calculator does NOT clamp to tick-size or min/max price; the caller is responsible for
/// that (keeps the pure function free of symbol-specific concerns).
/// </summary>
public static class StopLossCalculator
{
    /// <summary>
    /// Inputs for the stop-loss calculation, decoupled from <see cref="CryptoPosition"/>
    /// and <see cref="GlobalData"/> so the function is fully testable in isolation.
    /// </summary>
    public readonly record struct SlInput
    {
        // ── Position state ──────────────────────────────────────────────
        public CryptoTradeSide Side { get; init; }
        /// <summary>Signal-provided SL distance in percent (e.g. 2.5 = 2.5%). Null when the strategy does not provide one.</summary>
        public decimal? SlPercentage { get; init; }
        /// <summary>Actual entry fill price of the position (anchor when no DCA step exists).</summary>
        public decimal EntryPrice { get; init; }
        /// <summary>Price of the most extreme DCA step: lowest buy for long, highest sell for short. Null when no DCA step exists.</summary>
        public decimal? ExtremeDcaPrice { get; init; }
        /// <summary>
        /// Distance of the farthest DCA level that is placed, in percent of the entry (e.g. 10 = 10%).
        /// Null or 0 when there are no DCA's. The global stop is measured from the entry, beyond this
        /// level - see <see cref="Calculate"/>.
        /// </summary>
        public decimal? DeepestDcaPercentage { get; init; }

        // ── Global settings ─────────────────────────────────────────────
        /// <summary>Global SL distance in percent (Settings.Trading.StopLossPercentage). 0 = disabled.</summary>
        public decimal GlobalStopLossPercentage { get; init; }
        ///// <summary>Global SL limit distance in percent (Settings.Trading.StopLossLimitPercentage).</summary>
        //public decimal GlobalStopLossLimitPercentage { get; init; }
        // Removed on 09-12-2026 together with Settings.Trading.StopLossLimitPercentage: the limit of
        // a global stop now lies 1% beyond the stop, the same buffer the signal stop always had.
    }

    public enum SlSource { None, Signal, Global }

    public readonly record struct SlResult
    {
        public decimal? Stop { get; init; }
        public decimal? Limit { get; init; }
        public SlSource Source { get; init; }
    }


    /// <summary>
    /// Determines which SL source applies and computes stop + limit prices.
    ///
    /// Priority:
    ///   1. Signal-provided SL% — always preferred when present.
    ///   2. Global SL% — when signal SL is not available and <c>GlobalStopLossPercentage &gt; 0</c>.
    ///   3. None — no SL.
    ///
    /// Anchor selection (applies to both sources):
    ///   When <see cref="SlInput.ExtremeDcaPrice"/> is set (DCA orders exist), it is always used
    ///   as anchor so the SL is placed beyond all DCA levels — never between entry and a DCA.
    ///   Otherwise the anchor falls back to <see cref="SlInput.SignalPrice"/> (signal source) or
    ///   <see cref="SlInput.EntryPrice"/> (global source).
    /// </summary>
    public static SlResult Calculate(in SlInput input)
    {
        // Determine which SL source and percentage to use
        SlSource source;
        decimal slPercent;

        if (input.SlPercentage.HasValue)
        {
            source = SlSource.Signal;
            slPercent = input.SlPercentage.Value;
        }
        else if (input.GlobalStopLossPercentage > 0)
        {
            source = SlSource.Global;
            slPercent = input.GlobalStopLossPercentage;
        }
        else
        {
            return new SlResult
            {
                Stop = null,
                Limit = null,
                Source = SlSource.None
            };
        }

        // Anchor selection:
        //   Signal SL → always anchor on EntryPrice. The strategy computed the SL relative to
        //     the entry; DCAs beyond that SL are not placed, so no conflict is possible.
        //   Global SL → anchor on ExtremeDcaPrice when available, so the SL sits beyond all
        //     placed DCA levels (the user did not express a specific SL distance from entry).
        //decimal anchor;
        //if (source == SlSource.Signal)
        //    anchor = input.EntryPrice;
        //else if (input.ExtremeDcaPrice.HasValue)
        //    anchor = input.ExtremeDcaPrice.Value;
        //else
        //    anchor = input.EntryPrice;

        // Since 15-10-2026 both sources anchor on the entry, the way Altrady does it. The global
        // stop is still "this far beyond the farthest DCA", but ADDED to that DCA's distance and
        // measured from the entry (Altrady: stop_loss_percentage = deepest DCA% + stop%, from the
        // first entry - measured on 25 positions on 25-09-2026), instead of taken again from the DCA
        // price. Stacking put the stop of DCA 10% + stop 20% at 72.00 for a long and 132.00 for a
        // short where Altrady has 70.00 and 130.00: the emulator gave shorts more room than live.
        decimal anchor = input.EntryPrice;
        decimal beyondDca = source == SlSource.Global ? Math.Max(0m, input.DeepestDcaPercentage ?? 0m) : 0m;
        slPercent += beyondDca;

        // Through PricePlacement since 26-09-2026 (open point 27): a short's stop used to be
        // anchor * (1 + p), which is closer in log terms than the long's anchor * (1 - p).
        decimal stop = PricePlacement.Adverse(input.Side, anchor, slPercent);

        // Limit: signal source uses a 1% buffer beyond the stop; global source uses
        // the configured limit percentage from the same anchor.
        //decimal limit;
        //if (source == SlSource.Signal)
        //{
        //    limit = PricePlacement.Adverse(input.Side, stop, 1m);
        //}
        //else
        //{
        //    decimal limitPctValue = input.GlobalStopLossLimitPercentage;
        //    if (limitPctValue <= input.GlobalStopLossPercentage)
        //        limitPctValue = input.GlobalStopLossPercentage + 1m;
        //    limit = PricePlacement.Adverse(input.Side, anchor, limitPctValue + beyondDca);
        //}
        // Since 09-12-2026 both sources put the limit 1% beyond the stop. The limit only matters for
        // a stop-limit order placed on an exchange directly: paper trading and the emulator fill a
        // stop at its stop price, and Altrady is only given the stop price.
        decimal limit = PricePlacement.Adverse(input.Side, stop, 1m);

        return new SlResult
        {
            Stop = stop,
            Limit = limit,
            Source = source
        };
    }


    /// <summary>
    /// The distance of the farthest DCA level that is placed, in percent: the largest percentage of
    /// the list, leaving out the levels at or beyond a signal stop (those are never placed, the same
    /// filter the Altrady webhook applies). Null when there is none.
    /// </summary>
    public static decimal? DeepestDcaPercentage(IEnumerable<CryptoDcaEntry> dcaList, decimal? signalSlPercentage)
    {
        decimal? deepest = null;
        foreach (CryptoDcaEntry dca in dcaList)
        {
            if (signalSlPercentage.HasValue && dca.Percentage >= signalSlPercentage.Value)
                continue;
            decimal distance = Math.Abs(dca.Percentage);
            if (!deepest.HasValue || distance > deepest.Value)
                deepest = distance;
        }
        return deepest;
    }
}
