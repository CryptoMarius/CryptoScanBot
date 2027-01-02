using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;

namespace CryptoScanner.Analyzers.Mac.Signal;

/// <summary>
/// MAC - the trend cloud, with three entries, each of which is a different idea:
/// <list type="bullet">
/// <item>the BREAKOUT: the candle closes through the last confirmed pivot level, with the cloud
/// pointing the way of the trade;</item>
/// <item>the CLOUD CROSS: the fast EMA closes on the other side of the second one;</item>
/// <item>the SPRINGBOARD BOUNCE: inside a running trend the price dips to the fast EMA and closes
/// back on our side of it.</item>
/// </list>
/// Each has its own switch, so a run measures them apart or together.
/// <para>
/// Every filter on top of those triggers is off by default, so the bare rule is measured first and
/// each filter after it on its own. See <see cref="MacSettings"/>.
/// </para>
/// <para>
/// The checks run cheapest first. Everything that reads the candle in hand comes before the single
/// step back to the previous candle, the volume average walks furthest and therefore runs last, and
/// most candles never get past the cloud.
/// </para>
/// </summary>
public class MacBase : SignalCreateBase
{
    public override bool IndicatorsOkay(MyData data)
    {
        if (data == null || data.Candle.OpenTime == 0 || data.CandleData == null)
            return false;
        MacCandleData? mac = data.CandleData.GetPluginData<MacCandleData>();
        return mac?.EmaFast != null && mac.EmaSecond != null
            && mac.SmaMedium != null && mac.SmaSlow != null;
    }

    /// <summary>
    /// Whether the position monitor asks this strategy for an exit at all. Every way out has to be
    /// named here: a way out that is switched on while this says no is never asked, the run comes
    /// back identical to one without it, and the setting reads as "measured and worthless" when it
    /// was never measured. That happened on 21-09-2026 to the second line crossing.
    /// </summary>
    public override bool HasExitSignal => Settings.ExitOnCloudFlip || Settings.ExitOnSecondLineCross;


    /// <summary>
    /// The settings this instance reads. Virtual so a variant that derives from this strategy can
    /// hand back its OWN settings object, which keeps the two tunable apart from each other.
    /// </summary>
    protected virtual MacSettings Settings => MacPlugin.Settings;


    /// <summary>The stop of the signal when StopAtrMultiplier is set, null to leave it to the trader.</summary>
    private decimal? StopPercentage;
    public override decimal? OverrideSlPercentage => StopPercentage;

    /// <summary>The take profit of the signal when TakeProfitStopMultiple is set, null to leave it to the trader.</summary>
    private decimal? ProfitPercentage;
    public override decimal? OverrideProfitPercentage => ProfitPercentage;

    /// <summary>The DCA levels of the signal when DcaOnLines is set, null to leave them to the trader.</summary>
    private List<CryptoDcaEntry>? DcaLevels;
    public override List<CryptoDcaEntry>? OverrideDcaList => DcaLevels;

    /// <summary>The limit entry price of the signal when LimitEntryPrice is set, null for the close.</summary>
    private decimal? EntryPrice;
    public override decimal? OverrideSignalPrice => EntryPrice;


    /// <summary>
    /// Whether the cloud points the way this trade wants: the fast ema above the second one for a
    /// long, under it for a short. Exactly on it counts as neither.
    /// </summary>
    private bool IsCloudOnOurSide(MacCandleData mac)
    {
        double fast = mac.EmaFast!.Value;
        double second = mac.EmaSecond!.Value;
        return SignalSide == CryptoTradeSide.Long ? fast > second : fast < second;
    }


    /// <summary>The height of the whole cloud - top line to bottom line - as a percentage of the price.</summary>
    private static decimal CloudWidthPercentage(MacCandleData mac, decimal close)
    {
        if (close <= 0)
            return 0m;
        double? top = mac.CloudTop;
        double? bottom = mac.CloudBottom;
        if (top == null || bottom == null)
            return 0m;
        return 100m * (decimal)(top.Value - bottom.Value) / close;
    }


    public override bool IsSignal()
    {
        ExtraText = "";
        StopPercentage = null;
        ProfitPercentage = null;
        EntryPrice = null;
        DcaLevels = null;
        MacSettings settings = Settings;
        if (!settings.EntryOnOpenMarker && !settings.EntryOnCrossMarker
            && !settings.EntryOnCloseMarker && !settings.EntryOnBreakMarker
            && !settings.EntryOnFastSlowCross && !settings.EntryOnProjectedCross)
        {
            ExtraText = "no signal marker is switched on";
            return false;
        }

        MacCandleData? mac = CandleLast.CandleData!.GetPluginData<MacCandleData>();
        if (mac?.EmaFast == null || mac.EmaSecond == null || mac.SmaSlow == null)
        {
            ExtraText = "the cloud is not there yet";
            return false;
        }

        // The line cross is settled first, because it is the one trigger that fires BEFORE the
        // cloud turns: the second line gives way to the third while the fast line is still on the
        // other side. Asking for the cloud first would make it unreachable.
        MyData? candlePrev = null;
        MacCandleData? macPrev = null;
        bool lineCrossed = false;
        bool closeCrossedSecond = false;
        bool fastSlowCrossed = false;
        bool projectedCrossed = false;
        if ((settings.EntryOnCrossMarker || settings.EntryOnCloseMarker || settings.EntryOnFastSlowCross
                || settings.EntryOnProjectedCross)
            && GetPrevCandle(CandleLast, out candlePrev) && candlePrev != null)
        {
            macPrev = candlePrev.CandleData!.GetPluginData<MacCandleData>();
            if (settings.EntryOnCrossMarker)
                lineCrossed = SecondLineCrossedTheThird(mac, macPrev);
            if (settings.EntryOnCloseMarker)
                closeCrossedSecond = CloseCrossedTheSecondLine(mac, macPrev, candlePrev);
            if (settings.EntryOnFastSlowCross)
                fastSlowCrossed = FastCrossedTheSlow(mac, macPrev);
            if (settings.EntryOnProjectedCross)
                projectedCrossed = ProjectedFastCrossesTheSlow(mac, macPrev, settings.ProjectedCrossFactor);
        }

        // Cheapest test first: on most candles the cloud simply points the other way. It holds for
        // both triggers - a cross ends with the cloud on our side, a breakout wants it there too.
        //
        // Four crossings are exempt, and for the same reason: all four fire while the cloud of
        // the Open marker (fast against the SECOND line) may still point the other way. The line
        // cross runs ahead of that cloud, the close crossing the second line is the very marker the
        // strategy draws to CLOSE the opposite position, and the fast line crossing the SLOW line
        // (confirmed or projected) is a cloud-defining event of its own rather than one the Open
        // marker's cloud confirms - the projected cross by definition fires before the fast/slow gap
        // has even closed, let alone the Open marker's cloud.
        if (!lineCrossed && !closeCrossedSecond && !fastSlowCrossed && !projectedCrossed && !IsCloudOnOurSide(mac))
        {
            ExtraText = SignalSide == CryptoTradeSide.Long
                ? "cloud points down, a long wants the fast ema above the second one"
                : "cloud points up, a short wants the fast ema under the second one";
            return false;
        }

        decimal close = CandleLast.Candle.Close;
        decimal cloudWidth = CloudWidthPercentage(mac, close);
        if (settings.MinimumCloudWidthPercentage > 0 && cloudWidth < settings.MinimumCloudWidthPercentage)
        {
            ExtraText = $"cloud only {cloudWidth:N2}% wide, {settings.MinimumCloudWidthPercentage}% wanted";
            return false;
        }

        // The slow line: how much weight the trend itself deserves. One lookup, so it sits here.
        string slopeText = "";
        if (settings.MinimumSlowLineSlopePercentage > 0)
        {
            if (mac.SlowSlopePercentage == null)
            {
                ExtraText = "the slow line has no slope yet";
                return false;
            }
            decimal slope = (decimal)mac.SlowSlopePercentage.Value;
            decimal wanted = settings.MinimumSlowLineSlopePercentage;
            bool okay = SignalSide == CryptoTradeSide.Long ? slope >= wanted : slope <= -wanted;
            if (!okay)
            {
                ExtraText = SignalSide == CryptoTradeSide.Long
                    ? $"slow line only {slope:N2}% over {settings.SlowLineLookbackCandles} candles, {wanted}% wanted"
                    : $"slow line {slope:N2}% over {settings.SlowLineLookbackCandles} candles, -{wanted}% wanted";
                return false;
            }
            slopeText = $", slow line {slope:N2}%";
        }

        // The fast line's own momentum, as a band rather than a minimum: too flat is noise, too
        // steep is a move that has likely already run its course.
        string fastSlopeText = "";
        if (settings.MinimumFastLineSlopePercentage > 0 || settings.MaximumFastLineSlopePercentage > 0)
        {
            if (mac.FastSlopePercentage == null)
            {
                ExtraText = "the fast line has no slope yet";
                return false;
            }
            decimal fastSlope = (decimal)mac.FastSlopePercentage.Value;
            decimal directional = SignalSide == CryptoTradeSide.Long ? fastSlope : -fastSlope;
            if (settings.MinimumFastLineSlopePercentage > 0 && directional < settings.MinimumFastLineSlopePercentage)
            {
                ExtraText = $"fast line only {directional:N2}% over {settings.FastLineLookbackCandles} candles, "
                    + $"{settings.MinimumFastLineSlopePercentage}% wanted";
                return false;
            }
            if (settings.MaximumFastLineSlopePercentage > 0 && directional > settings.MaximumFastLineSlopePercentage)
            {
                ExtraText = $"fast line {directional:N2}% over {settings.FastLineLookbackCandles} candles, "
                    + $"already past the {settings.MaximumFastLineSlopePercentage}% maximum";
                return false;
            }
            fastSlopeText = $", fast line {directional:N2}%";
        }

        string rsiText = "";
        if (settings.UseRsiFilter && !RsiOkay(settings, out rsiText))
            return false;

        // One step back, shared by everything below: the cross needs the cloud of the previous
        // candle, the breakout its close, and the widening test both.
        if (candlePrev == null && (!GetPrevCandle(CandleLast, out candlePrev) || candlePrev == null))
            return false;
        macPrev ??= candlePrev.CandleData!.GetPluginData<MacCandleData>();
        decimal closePrev = candlePrev.Candle.Close;

        // The triggers. Either one is enough; the reason of the one that did not fire is kept for
        // the log, so a candle that missed by a hair still says why.
        string trigger = "";
        string missed = "";
        if (settings.EntryOnCrossMarker)
        {
            if (lineCrossed)
            {
                trigger = SignalSide == CryptoTradeSide.Long
                    ? "second line crossed over the third"
                    : "second line crossed under the third";
            }
            else
            {
                missed = "no line cross, the second line stayed on its side of the third";
            }
        }
        if (trigger.Length == 0 && settings.EntryOnCloseMarker)
        {
            if (closeCrossedSecond)
            {
                trigger = SignalSide == CryptoTradeSide.Long
                    ? "close crossed over the second line"
                    : "close crossed under the second line";
            }
            else
            {
                missed = missed.Length > 0
                    ? $"{missed}; the close stayed on its side of the second line"
                    : "the close stayed on its side of the second line";
            }
        }
        if (trigger.Length == 0 && settings.EntryOnOpenMarker)
        {
            if (CloudCrossed(mac, macPrev, out string crossReason))
            {
                trigger = SignalSide == CryptoTradeSide.Long
                    ? "cloud crossed up"
                    : "cloud crossed down";
            }
            else
            {
                missed = crossReason;
            }
        }
        if (trigger.Length == 0 && settings.EntryOnFastSlowCross)
        {
            if (fastSlowCrossed)
            {
                trigger = SignalSide == CryptoTradeSide.Long
                    ? "fast line crossed over the slow line"
                    : "fast line crossed under the slow line";
            }
            else
            {
                missed = missed.Length > 0
                    ? $"{missed}; the fast line stayed on its side of the slow line"
                    : "the fast line stayed on its side of the slow line";
            }
        }
        if (trigger.Length == 0 && settings.EntryOnProjectedCross)
        {
            if (projectedCrossed)
            {
                trigger = SignalSide == CryptoTradeSide.Long
                    ? "fast line projected to cross over the slow line"
                    : "fast line projected to cross under the slow line";
            }
            else
            {
                missed = missed.Length > 0
                    ? $"{missed}; the projected gap does not reach the slow line next candle"
                    : "the projected gap does not reach the slow line next candle";
            }
        }
        if (trigger.Length == 0 && settings.EntryOnBreakMarker)
        {
            if (BrokeTheLevel(settings, mac, out string levelText, out string breakReason))
                trigger = levelText;
            else
                missed = missed.Length > 0 ? $"{missed}; {breakReason}" : breakReason;
        }
        if (trigger.Length == 0)
        {
            ExtraText = missed;
            return false;
        }

        string cloudText = "";
        if (settings.RequireCloudWidening)
        {
            if (macPrev?.EmaFast == null || macPrev.EmaSecond == null || macPrev.SmaSlow == null)
            {
                ExtraText = "no cloud on the previous candle to compare against";
                return false;
            }
            decimal widthPrev = CloudWidthPercentage(macPrev, closePrev);
            if (cloudWidth <= widthPrev)
            {
                ExtraText = $"cloud narrowing, {widthPrev:N2}% to {cloudWidth:N2}%";
                return false;
            }
            cloudText = $", widening from {widthPrev:N2}%";
        }

        // Last, because it is the only test that walks a stretch of candles.
        string volumeText = "";
        if (settings.UseVolumeFilter && !VolumeOkay(settings, out volumeText))
            return false;

        // The entry price, the stop and the take profit, only for a signal that is really there.
        if (!EntryStopAndProfit(settings, mac, close, out string stopText))
            return false;

        ExtraText = $"{trigger}, cloud {cloudWidth:N2}% wide{cloudText}{slopeText}{fastSlopeText}{rsiText}{volumeText}{stopText}";
        return true;
    }


    /// <summary>
    /// The limit entry price, the stop and the take profit of a signal that is there.
    /// <para>
    /// The stop is a percentage measured from the entry, the way the trader and Altrady place it,
    /// so it is computed from the price the position will really enter at: the limit price when the
    /// trader enters with a limit order, the close otherwise. A stop behind the level measured from
    /// the close while the order waits at that same level would land far too close.
    /// </para>
    /// </summary>
    private bool EntryStopAndProfit(MacSettings settings, MacCandleData mac, decimal close, out string text)
    {
        text = "";

        // The limit price, when there is one behind the close. Without one the close stays.
        decimal reference = close;
        if (settings.LimitEntryPrice != MacEntryPrice.Close)
        {
            decimal? price = settings.LimitEntryPrice == MacEntryPrice.Level
                ? MacPriceLevels.NearestLevelBehind(SignalSide, close, mac.RsiLevelHigh, mac.RsiLevelLow)
                : MacPriceLevels.NearestLevelBehind(SignalSide, close, mac.EmaSecond, null);
            // Handed over only for a limit entry: the trader sizes the entry on the signal price,
            // and a market order filling at the close on an amount sized at the level would buy
            // more than the entry amount.
            if (GlobalData.Settings.Trading.EntryOrderType != CryptoOrderType.Limit)
            {
                text = $", {settings.LimitEntryPrice} ignored, the entry order type is not Limit";
            }
            else if (price is decimal limit)
            {
                EntryPrice = limit;
                reference = limit;
                text = $", limit {limit:N8} ({settings.LimitEntryPrice})";
            }
            else
            {
                text = $", no {settings.LimitEntryPrice} behind the close, entry at the close";
            }
        }

        // The ATR walks a stretch of candles, so it is only taken when one of the two stops wants it.
        bool needAtr = settings.StopAtrMultiplier > 0 || (settings.StopBehindLevel && settings.StopLevelMarginAtr > 0);
        decimal atrPercentage = 0m;
        if (needAtr && !AverageTrueRangePercentage(settings.StopAtrLength, close, out atrPercentage))
            return false;

        // The DCAs on the cloud lines behind the entry, and the stop on the line beyond the last one.
        // The lines are read on the signal candle and the levels stay where they are put.
        decimal? stop = null;
        if (settings.DcaOnLines || settings.StopOnLineBeyondDca)
        {
            List<decimal> lines = MacPriceLevels.LineDistancesBehind(SignalSide, reference,
                [mac.EmaFast, mac.EmaSecond, mac.SmaMedium, mac.SmaSlow]);
            decimal minimumGap = Math.Max(0m, settings.DcaLineMinimumPercentage);
            decimal deepest = 0m;

            List<CryptoDcaEntry> dcaList = GlobalData.Settings.Trading.DcaList;
            if (settings.DcaOnLines && dcaList.Count > 0)
            {
                //List<decimal> picked = MacPriceLevels.PickDcaDistances(lines, dcaList.Count, minimumGap);
                // With the stop on a line one line stays free for it, so a position never uses up
                // every line for its DCAs and ends up without a stop (run 282, 17-10-2026)
                List<decimal> picked = settings.StopOnLineBeyondDca
                    ? MacPriceLevels.PickDcaDistancesKeepingStopLine(lines, dcaList.Count, minimumGap, settings.StopLineMarginPercentage)
                    : MacPriceLevels.PickDcaDistances(lines, dcaList.Count, minimumGap);
                if (picked.Count > 0)
                {
                    DcaLevels = [];
                    for (int i = 0; i < picked.Count; i++)
                        DcaLevels.Add(new CryptoDcaEntry { Percentage = Math.Round(picked[i], 2), Factor = dcaList[i].Factor });
                    deepest = picked[^1];
                    text += $", dca on lines {string.Join("/", DcaLevels.Select(d => $"{d.Percentage:N2}%"))}";
                }
                else
                {
                    //text += ", no cloud line behind the entry for a dca";
                    text += ", no free cloud line behind the entry for a dca";
                }
            }

            if (settings.StopOnLineBeyondDca)
            {
                decimal? lineStop = MacPriceLevels.StopDistanceOnLineBeyond(lines, deepest, minimumGap, settings.StopLineMarginPercentage);
                if (lineStop is decimal lineStopPercentage)
                {
                    stop = lineStopPercentage;
                    text += $", sl on the line beyond the last dca";
                }
            }
        }

        // The stop behind the level next; without a level behind the entry the ATR stop applies.
        if (stop == null && settings.StopBehindLevel)
        {
            // Inclusive: a limit entry waiting ON the level keeps its stop behind that same level,
            // not behind the next one further away.
            decimal? level = MacPriceLevels.NearestLevelBehind(SignalSide, reference, mac.RsiLevelHigh, mac.RsiLevelLow, true);
            if (level is decimal levelPrice)
            {
                decimal margin = settings.StopLevelMarginAtr * atrPercentage * close / 100m;
                decimal levelStop = MacPriceLevels.StopPercentageBehindLevel(SignalSide, reference, levelPrice, margin);
                if (levelStop > 0)
                {
                    stop = levelStop;
                    text += $", sl behind level {levelPrice:N8}";
                }
            }
        }
        if (stop == null && settings.StopAtrMultiplier > 0)
        {
            stop = settings.StopAtrMultiplier * atrPercentage;
            text += $", sl {settings.StopAtrMultiplier}x ATR {atrPercentage:N2}%";
        }

        if (stop is decimal stopPercentage)
        {
            StopPercentage = Math.Round(BoundedStop(stopPercentage,
                settings.StopAtrMinimumPercentage, settings.StopAtrMaximumPercentage), 2);
            text += $" = {StopPercentage.Value:N2}%";

            // A stop that rounds to nothing would sit on the entry; leave it to the trader then.
            if (StopPercentage.Value <= 0)
            {
                StopPercentage = null;
                return true;
            }

            if (settings.TakeProfitStopMultiple > 0)
            {
                ProfitPercentage = Math.Round(settings.TakeProfitStopMultiple * StopPercentage.Value, 2);
                text += $", tp {ProfitPercentage.Value:N2}% ({settings.TakeProfitStopMultiple}x sl)";
            }
        }
        return true;
    }


    /// <summary>
    /// The second line crossing the third: EMA(40) through SMA(50), above it for a long and under
    /// it for a short. It is the earliest event in the cloud - the second line gives way before the
    /// fast line does - and the strategy draws it as its own marker.
    /// </summary>
    private bool SecondLineCrossedTheThird(MacCandleData mac, MacCandleData? macPrev)
    {
        if (mac.EmaSecond == null || mac.SmaMedium == null
            || macPrev?.EmaSecond == null || macPrev.SmaMedium == null)
            return false;
        double second = mac.EmaSecond.Value;
        double medium = mac.SmaMedium.Value;
        double secondPrev = macPrev.EmaSecond.Value;
        double mediumPrev = macPrev.SmaMedium.Value;
        return SignalSide == CryptoTradeSide.Long
            ? secondPrev <= mediumPrev && second > medium
            : secondPrev >= mediumPrev && second < medium;
    }


    /// <summary>
    /// The close crossing the second line the way this signal wants to trade.
    /// <para>
    /// This is the SAME crossing the exit reads, taken from the other side: the marker the strategy
    ///  draws as "Close Long" is the close falling through the second line, and entering
    /// a SHORT on it is entering on what closes a long. So a long entry wants the close to cross
    /// UP through that line, which is the strategy's Close Short.
    /// </para>
    /// <para>
    /// It is the marker itself, with everything the marker asks: the crossing, the cloud still
    /// pointing the way of the position being closed, and the cloud stacked that way. Until
    /// 30 September 2026 the entry read the bare crossing and left the other two out, on the
    /// reasoning that they exist to stop an exit firing against a running trend. The effect was a
    /// signal on every close through the second line, on candles where the indicator draws
    /// nothing - WDCUSDT on six hours was the one that showed it. A signal named after a marker
    /// fires where the marker is, so the one rule is shared with the exit in
    /// <see cref="IsCloseMarker"/>. What applies on top is everything <see cref="IsSignal"/> asks
    /// of every trigger: the cloud width, the slope of the slow line, and the rest.
    /// </para>
    /// </summary>
    private bool CloseCrossedTheSecondLine(MacCandleData mac, MacCandleData? macPrev,
        MyData? candlePrev)
    {
        if (candlePrev == null)
            return false;

        // A long enters on Close Short, a short on Close Long: the marker of the OTHER side.
        CryptoTradeSide markerSide = SignalSide == CryptoTradeSide.Long
            ? CryptoTradeSide.Short
            : CryptoTradeSide.Long;
        return IsCloseMarker(markerSide, mac, macPrev, CandleLast.Candle.Close, candlePrev.Candle.Close);
    }


    /// <summary>
    /// Whether the candle in hand carries the Close Long (<paramref name="markerSide"/> long) or
    /// Close Short marker: the close crossing back through the second line against that side, with
    /// the cloud still pointing and stacked that side's way. One function for the exit and the
    /// signal, so the two can never drift apart again.
    /// </summary>
    private static bool IsCloseMarker(CryptoTradeSide markerSide, MacCandleData mac,
        MacCandleData? macPrev, decimal closeNow, decimal closeBefore)
    {
        if (mac.EmaSecond == null || macPrev?.EmaSecond == null)
            return false;

        double close = (double)closeNow;
        double closePrev = (double)closeBefore;
        bool crossed = markerSide == CryptoTradeSide.Long
            ? closePrev >= macPrev.EmaSecond.Value && close < mac.EmaSecond.Value
            : closePrev <= macPrev.EmaSecond.Value && close > mac.EmaSecond.Value;
        if (!crossed)
            return false;

        // Two conditions that belong to the crossing, both measured against the marker the strategy
        //  draws for it, over 629 crossings on four coins.
        //
        // The cloud has to still point the way of the position. Without it the same crossing fires
        // on BOTH sides - a long and a short exit on one candle - which is why this fired 314 times
        // against the 134 the strategy draws.
        if (mac.EmaFast == null)
            return false;
        bool cloudWithUs = markerSide == CryptoTradeSide.Long
            ? mac.EmaFast.Value > mac.EmaSecond.Value
            : mac.EmaFast.Value < mac.EmaSecond.Value;
        if (!cloudWithUs)
            return false;

        // And the cloud has to be STACKED the way of the position, all the way down: the second
        // line on our side of the third AND the third on our side of the slow one. Together with
        // the fast line over the second that is the FULL stack - fast > second > medium > slow for
        // a long - and that turns out to be the whole rule.
        //
        // A close falling back through the second line only means something while the lines
        // behind it are still in order. Once the third line has given way, the trend it was part of
        // has gone and the crossing is noise.
        //
        // What stood here until 25 September 2026 asked instead that the CLOSE was still on the
        // position's side of the slow line. That is a near miss of the same idea: over 4282
        // crossings it turns away one exit in twenty that the stack keeps, and lets about as many
        // through that the stack does not.
        if (mac.SmaMedium == null || mac.SmaSlow == null)
            return false;
        bool cloudStacked = markerSide == CryptoTradeSide.Long
            ? mac.EmaSecond.Value > mac.SmaMedium.Value && mac.SmaMedium.Value > mac.SmaSlow.Value
            : mac.EmaSecond.Value < mac.SmaMedium.Value && mac.SmaMedium.Value < mac.SmaSlow.Value;
        return cloudStacked;
    }


    /// <summary>
    /// The cloud cross. The cloud is already known to be on our side at the candle in hand, so the
    /// cross is there when it was NOT on our side at the candle before.
    /// </summary>
    private bool CloudCrossed(MacCandleData mac, MacCandleData? macPrev, out string reason)
    {
        if (macPrev?.EmaFast == null || macPrev.EmaSecond == null || macPrev.SmaSlow == null)
        {
            reason = "no cloud on the previous candle to cross from";
            return false;
        }
        if (IsCloudOnOurSide(macPrev))
        {
            reason = "no cross, the cloud already pointed this way";
            return false;
        }
        reason = "";
        return true;
    }


    /// <summary>
    /// The fast line crossing the SLOW line directly - a different, far rarer event than the Open
    /// marker's fast-over-second cross. Computed independently rather than relying on the Open
    /// marker's cloud, because this trigger is exempt from that cloud gate: at the exact moment of
    /// this crossing the fast/second cloud may still point either way.
    /// </summary>
    private bool FastCrossedTheSlow(MacCandleData mac, MacCandleData? macPrev)
    {
        if (mac.EmaFast == null || mac.SmaSlow == null
            || macPrev?.EmaFast == null || macPrev.SmaSlow == null)
            return false;
        double fast = mac.EmaFast.Value;
        double slow = mac.SmaSlow.Value;
        double fastPrev = macPrev.EmaFast.Value;
        double slowPrev = macPrev.SmaSlow.Value;
        return SignalSide == CryptoTradeSide.Long
            ? fastPrev <= slowPrev && fast > slow
            : fastPrev >= slowPrev && fast < slow;
    }


    /// <summary>
    /// One candle before <see cref="FastCrossedTheSlow"/>: the gap between the fast and the slow
    /// line (EmaFast - SmaSlow) has NOT crossed zero yet as of this candle, but projecting its last
    /// candle's closing speed <paramref name="factor"/> times further already reaches zero - so the
    /// candle after this one is expected to be the confirmed cross. See
    /// <see cref="MacSettings.EntryOnProjectedCross"/> for what was measured.
    /// </summary>
    private bool ProjectedFastCrossesTheSlow(MacCandleData mac, MacCandleData? macPrev, decimal factor)
    {
        if (mac.EmaFast == null || mac.SmaSlow == null
            || macPrev?.EmaFast == null || macPrev.SmaSlow == null)
            return false;
        double diff = mac.EmaFast.Value - mac.SmaSlow.Value;
        double diffPrev = macPrev.EmaFast.Value - macPrev.SmaSlow.Value;
        double rate = diff - diffPrev;
        double projected = diff + (double)factor * rate;
        return SignalSide == CryptoTradeSide.Long
            ? diffPrev <= 0 && diff <= 0 && projected > 0
            : diffPrev >= 0 && diff >= 0 && projected < 0;
    }


    /// <summary>
    /// The Breakout and Breakdown markers: the close beyond the level with the wick past the
    /// hundred candles before it, the third of them at most since the position opened. All of the
    /// counting is done in the indicator, so there is nothing to walk here.
    /// <para>
    /// A second reading stood here until 25 September 2026 - fire on the candle whose close crosses
    /// the level, with a buffer and a maximum age around it. That reading is simply wrong: it lands
    /// on its own candle far less often, and now that the rule is known exactly there is no
    /// reason to keep it. The buffer and the age went with it.
    /// </para>
    /// </summary>
    private bool BrokeTheLevel(MacSettings settings, MacCandleData mac, out string text,
        out string reason)
    {
        text = "";

        // Applies to the break only: at a cloud cross the price sits on the cloud by definition.
        if (settings.RequirePriceOutsideCloud)
        {
            decimal close = CandleLast.Candle.Close;
            double edge = SignalSide == CryptoTradeSide.Long ? mac.CloudTop!.Value : mac.CloudBottom!.Value;
            bool outside = SignalSide == CryptoTradeSide.Long ? (double)close > edge : (double)close < edge;
            if (!outside)
            {
                reason = SignalSide == CryptoTradeSide.Long
                    ? $"close {close:N8} is not above the cloud ({edge:N8})"
                    : $"close {close:N8} is not under the cloud ({edge:N8})";
                return false;
            }
        }

        int rank = SignalSide == CryptoTradeSide.Long ? mac.BreakoutRank : mac.BreakdownRank;
        int allowed = Math.Max(1, settings.BreakoutEntriesPerRun);
        if (rank == 0)
        {
            reason = "this candle is not one the rule marks";
            return false;
        }
        if (rank > allowed)
        {
            reason = $"this is number {rank} of the position, {allowed} is the limit";
            return false;
        }

        reason = "";
        text = SignalSide == CryptoTradeSide.Long
            ? $"break number {rank} beyond the resistance"
            : $"break number {rank} beyond the support";
        return true;
    }


    /// <summary>
    /// The volume condition: the signal candle has to trade at VolumeMultiplier times the average
    /// volume of the VolumeAverageCandles candles BEFORE it. The signal candle is left out of that
    /// average on purpose - a spike that is part of its own average is a smaller spike.
    /// </summary>
    /// <summary>
    /// The ATR stop kept between its lower and upper bound; a bound of 0 or less is not used.
    /// </summary>
    public static decimal BoundedStop(decimal stopPercentage, decimal minimumPercentage, decimal maximumPercentage)
    {
        if (minimumPercentage > 0 && stopPercentage < minimumPercentage)
            stopPercentage = minimumPercentage;
        if (maximumPercentage > 0 && stopPercentage > maximumPercentage)
            stopPercentage = maximumPercentage;
        return stopPercentage;
    }


    /// <summary>
    /// The average true range of the last closed candles, the signal candle included, as a
    /// percentage of the close. A plain average of the true ranges: the true range of a candle is the
    /// largest of its own range and the gaps to the previous close, so a gap counts as movement.
    /// </summary>
    private bool AverageTrueRangePercentage(int length, decimal close, out decimal percentage)
    {
        percentage = 0m;
        length = Math.Max(1, length);
        decimal sum = 0m;
        MyData? walk = CandleLast;
        for (int i = 0; i < length; i++)
        {
            if (!GetPrevCandle(walk, out MyData? previous) || previous == null)
            {
                ExtraText = $"not enough candles for the average true range ({i} of {length})";
                return false;
            }
            decimal high = walk!.Candle.High;
            decimal low = walk.Candle.Low;
            decimal previousClose = previous.Candle.Close;
            sum += Math.Max(high - low, Math.Max(Math.Abs(high - previousClose), Math.Abs(low - previousClose)));
            walk = previous;
        }

        if (close <= 0 || sum <= 0)
        {
            ExtraText = "no range to set the stop from";
            return false;
        }
        percentage = sum / length / close * 100m;
        return true;
    }


    private bool VolumeOkay(MacSettings settings, out string text)
    {
        text = "";
        int length = Math.Max(1, settings.VolumeAverageCandles);
        decimal sum = 0m;
        MyData? walk = CandleLast;
        for (int i = 0; i < length; i++)
        {
            if (!GetPrevCandle(walk, out walk) || walk == null)
            {
                ExtraText = $"not enough candles for the volume average ({i} of {length})";
                return false;
            }
            sum += walk.Candle.Volume;
        }

        decimal average = sum / length;
        if (average <= 0)
        {
            ExtraText = "no volume to compare against";
            return false;
        }

        decimal ratio = CandleLast.Candle.Volume / average;
        if (ratio < settings.VolumeMultiplier)
        {
            ExtraText = $"volume {ratio:N2}x the average, {settings.VolumeMultiplier}x wanted";
            return false;
        }

        text = $", volume {ratio:N2}x";
        return true;
    }


    /// <summary>
    /// The RSI has to agree with the break: at or above the minimum for a long, at or below the
    /// maximum for a short. An RSI that is not there yet is a no, said out loud.
    /// </summary>
    private bool RsiOkay(MacSettings settings, out string text)
    {
        text = "";
        double? rsi = CandleLast.CandleData!.Rsi;
        if (rsi == null)
        {
            ExtraText = "rsi not available yet";
            return false;
        }

        if (SignalSide == CryptoTradeSide.Long && (decimal)rsi.Value < settings.RsiLongMinimum)
        {
            ExtraText = $"rsi {rsi.Value:N1} under the minimum of {settings.RsiLongMinimum}";
            return false;
        }
        if (SignalSide == CryptoTradeSide.Short && (decimal)rsi.Value > settings.RsiShortMaximum)
        {
            ExtraText = $"rsi {rsi.Value:N1} above the maximum of {settings.RsiShortMaximum}";
            return false;
        }

        text = $", rsi {rsi.Value:N1}";
        return true;
    }


    /// <summary>
    /// Out when the cloud is against the position. Deliberately "is against" rather than "flipped on
    /// this candle": after a flip the cloud stays against the position until it turns back, so a
    /// candle the monitor did not get to see (a restart, a skipped candle) is not a lost exit.
    /// </summary>
    /// <summary>
    /// The close crossing back through the second line against the position: down through it for a
    /// long, up through it for a short. The previous candle has to have been on the other side, so
    /// this is the crossing itself and not the state that follows it.
    /// </summary>
    private bool CrossedTheSecondLine()
    {
        MacCandleData? mac = CandleLast.CandleData!.GetPluginData<MacCandleData>();
        if (mac?.EmaSecond == null)
            return false;
        if (!GetPrevCandle(CandleLast, out MyData? candlePrev) || candlePrev == null)
            return false;
        MacCandleData? macPrev = candlePrev.CandleData!.GetPluginData<MacCandleData>();

        // The marker of our own side: Close Long ends a long. The conditions live in IsCloseMarker,
        // where the signal on the same marker reads them too.
        decimal close = CandleLast.Candle.Close;
        if (!IsCloseMarker(SignalSide, mac, macPrev, close, candlePrev.Candle.Close))
            return false;

        ExtraText = SignalSide == CryptoTradeSide.Long
            ? $"close {close:N8} crossed under the second line ({mac.EmaSecond.Value:N8})"
            : $"close {close:N8} crossed over the second line ({mac.EmaSecond.Value:N8})";
        return true;
    }


    public override bool IsExitSignal()
    {
        ExtraText = "";
        MacSettings settings = Settings;
        // Two ways out, and they stack: whichever fires first ends the position.
        if (settings.ExitOnSecondLineCross && CrossedTheSecondLine())
            return true;
        if (!settings.ExitOnCloudFlip)
            return false;

        int confirm = Math.Max(0, settings.ExitConfirmationCandles);
        MyData? walk = CandleLast;
        for (int i = 0; i <= confirm; i++)
        {
            if (i > 0 && (!GetPrevCandle(walk, out walk) || walk == null))
                return false;

            MacCandleData? mac = walk!.CandleData!.GetPluginData<MacCandleData>();
            if (mac?.EmaFast == null || mac.EmaSecond == null || mac.SmaSlow == null)
            {
                ExtraText = "the cloud is not there";
                return false;
            }
            if (IsCloudOnOurSide(mac))
            {
                ExtraText = i == 0
                    ? "cloud still points our way"
                    : $"flip not held for {confirm} candle(s)";
                return false;
            }
        }

        ExtraText = SignalSide == CryptoTradeSide.Long
            ? "cloud flipped down"
            : "cloud flipped up";
        return true;
    }
}


public class MacLong : MacBase
{
}


public class MacShort : MacBase
{
}
