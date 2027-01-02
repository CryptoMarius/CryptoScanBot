using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.Mac;

/// <summary>
/// MAC - a trend-following breakout strategy on a cloud of four moving averages. The cloud gives
/// the direction and the strength of the trend, and the entry is one of three events inside it: a
/// break through a pivot level, a crossing of the two EMAs, or a pullback to the fast line.
/// <para>
/// Everything below the four lengths is a switch that makes the bare rule stricter, and all of them
/// are off by default, so a run can turn them on one at a time and see what each one is worth. The
/// squeeze is deliberately not among them: BbSqueeze already measures that idea as a strategy of
/// its own.
/// </para>
/// </summary>
[Serializable]
/// <summary>
/// The three speeds, plus one for our own numbers.
/// <para>
/// there is exactly ONE setting for the lines - a line speed - and all it does is move three of the four
/// moving average lengths. Read off its status line on two candles of thirty minute bitcoin and
/// fitted against our own candles, every number lands on one length to the cent. The FIRST line
/// does not move: it is EMA(20) on all three.
/// </para>
/// </summary>
public enum MacSpeed
{
    /// <summary>EMA(20), EMA(40), SMA(50), SMA(150).</summary>
    Standard,

    /// <summary>EMA(20), EMA(30), SMA(40), SMA(80).</summary>
    Fast,

    /// <summary>EMA(20), EMA(50), SMA(100), SMA(200).</summary>
    Slow,

    /// <summary>The four lengths below, whatever they are set to.</summary>
    Custom,
}


/// <summary>
/// The price a MAC signal hands to the trader as its entry. Only a LIMIT entry
/// (Settings.Trading.EntryOrderType) waits for it; a market entry takes the price of the moment.
/// </summary>
public enum MacEntryPrice
{
    /// <summary>The close of the signal candle, as every other strategy does.</summary>
    Close,

    /// <summary>
    /// The nearest level behind the close: for a long the highest of the resistance and the support
    /// that lies under the close, for a short the lowest that lies above it. After a breakout that
    /// is the level just broken, so the order waits for the retest.
    /// </summary>
    Level,

    /// <summary>The second line of the cloud (EMA 40 on Standard), when it lies behind the close.</summary>
    SecondLine,
}


public class MacSettings : SettingsSignalStrategyBase
{
    // NOTE: the declaration order below is the order the settings appear on screen, and it follows
    // StrategyMacSettingsView.axaml.

    /// <summary>
    /// The four markers the strategy draws, and whether each one opens a position.
    /// <para>
    /// These are not four ideas of our own: they are exactly what the indicator puts on the chart,
    /// and the scanner reproduces all four on the candle - 4063 of 4063 markers over eleven coins
    /// and five timeframes. What is NOT known is which of them earns money, and that is why only
    /// the first is on: it is the only one the indicator itself calls an entry. The other three are
    /// worth watching and can be switched on one at a time to be measured. See Mac.md.
    /// </para>
    /// </summary>
    [SettingCaption("Signal on Open Long / Open Short", SubHeader = "Signal on marker",
        Tooltip = "The fast line crossing the second. This is the marker the indicator itself draws "
            + "as the entry.")]
    public bool EntryOnOpenMarker { get; set; } = true;

    /// <summary>
    /// The second line crossing the third: Cross Up and Cross Down.
    /// <para>
    /// It fires BEFORE the cloud has turned, so it is earlier than the entry marker and it is not
    /// confirmed by it. On the chart it reads as "the trend is turning", which is why it is off
    /// until a run says what it is worth.
    /// </para>
    /// </summary>
    [SettingCaption("Signal on Cross Up / Cross Down",
        Tooltip = "The second line crossing the third. Earlier than the Open marker, and not "
            + "confirmed by it.")]
    public bool EntryOnCrossMarker { get; set; } = false;

    /// <summary>
    /// The close crossing back through the second line: Close Long and Close Short.
    /// <para>
    /// the strategy draws this to CLOSE the position on the other side, so taking it as an entry is
    /// deliberately counter-trend - the cloud is still pointing the other way when it fires.
    /// </para>
    /// <para>
    /// It is the marker exactly, with the same three conditions the exit reads: the crossing, the
    /// cloud still pointing the old way, and the cloud stacked that way. Since 30 September 2026;
    /// before that the signal took the bare crossing and fired where the indicator draws nothing.
    /// </para>
    /// </summary>
    [SettingCaption("Signal on Close Long / Close Short",
        Tooltip = "The close crossing back through the second line with the cloud still stacked the "
            + "old way, exactly where the indicator draws the marker. It draws it to close the "
            + "opposite position, so as a signal it is counter-trend.")]
    public bool EntryOnCloseMarker { get; set; } = false;

    /// <summary>
    /// The break through the level: Breakout and Breakdown.
    /// <para>
    /// The candle closes beyond the level with its wick past the hundred candles before it, and it
    /// is one of the first <see cref="BreakoutEntriesPerRun"/> such candles since the position
    /// opened. A follow-through marker rather than an entry, so it is off by default.
    /// </para>
    /// </summary>
    [SettingCaption("Signal on Breakout / Breakdown",
        Tooltip = "The close beyond the level with the wick past the hundred candles before it. A "
            + "follow-through marker, not a signal of its own.")]
    public bool EntryOnBreakMarker { get; set; } = false;

    /// <summary>
    /// The fast line crossing the SLOW line, not the second one: a far rarer, bigger trend reversal
    /// than the Open marker above.
    /// <para>
    /// Unlike the four markers above, this is not something the indicator itself draws - it is a
    /// separate idea, measured on its own (see Mac.md). It fires while the cloud may still point
    /// the old way, which is why it is exempt from the cloud gate the same way the line cross and
    /// the close cross are.
    /// </para>
    /// </summary>
    [SettingCaption("Signal on fast line / slow line cross",
        Tooltip = "The fast line crossing the slow line. A far rarer, bigger crossing than the Open "
            + "marker above, and not something the indicator itself draws.")]
    public bool EntryOnFastSlowCross { get; set; } = false;

    /// <summary>
    /// One candle before <see cref="EntryOnFastSlowCross"/>: the gap between the fast and the slow
    /// line has not closed yet, but it is closing fast enough that projecting the last candle's
    /// closing speed one more step (times <see cref="ProjectedCrossFactor"/>) already reaches zero.
    /// <para>
    /// Measured 15-12-2026 (1785 crossings, 1D): projecting the FULL last-candle speed (factor 1.0)
    /// got the direction right 78.4% of the time but still lost to just waiting for the confirmed
    /// cross (6.31%/trade against 7.07%) - the 21.6% where the gap did not keep closing at the same
    /// speed cost more than the earlier entries won. A gentler factor of 0.5 (28-12-2026, 8h, 510
    /// coins) raises the hit rate to 94.8%, but the trades it keeps are the same quality as waiting
    /// (36.7% win rate against 36.9%, +0.66%/trade against +0.65%) - it only takes out half of them,
    /// it does not pick a better half. On its own this adds nothing over
    /// <see cref="EntryOnFastSlowCross"/>; it exists to be measured together with the other filters
    /// and stops, not as a replacement for the confirmed cross.
    /// </para>
    /// </summary>
    [SettingCaption("Signal on projected fast/slow cross",
        Tooltip = "One candle before the fast/slow cross confirms: fires when projecting the gap's "
            + "last-candle closing speed (times the factor below) already reaches zero. Measured to "
            + "add nothing over waiting for the confirmed cross - same trade quality, fewer of them.")]
    public bool EntryOnProjectedCross { get; set; } = false;

    /// <summary>
    /// How much of the last candle's gap-closing speed the projection trusts for one more candle.
    /// 1.0 trusts it fully (measured 78.4% right); 0.5 asks for roughly twice that speed relative to
    /// the remaining gap before it fires, which measured 94.8% right but on the same quality of
    /// trades as waiting for the confirmed cross - see <see cref="EntryOnProjectedCross"/>.
    /// </summary>
    [SettingCaption("Projection factor", Indented = true, EnabledWhen = nameof(EntryOnProjectedCross),
        Tooltip = "Lower asks for a relatively faster gap-closing speed before it fires (fewer, more "
            + "reliable early signals). 1.0 trusts the last candle's speed in full, 0.5 needs about "
            + "twice that speed.")]
    public decimal ProjectedCrossFactor { get; set; } = 0.5m;

    /// <summary>
    /// How many break entries one POSITION may carry, counted from the candle the fast line crossed
    /// the second.
    /// <para>
    /// Until 25 September 2026 this counted inside a stretch beyond the level, and that was the
    /// wrong anchor. Measured against its own markers on eleven coins over five
    /// timeframes, 747 of them: counted per stretch the best reading reaches 93% of the markers
    /// while only 43% of what it fires is right; counted per position it reaches 89% at 81%.
    /// </para>
    /// <para>
    /// And three is the number, not two and not four: two reaches 64% of the markers, four reaches
    /// 96% but its precision falls from 87% to 75%. See Mac.md.
    /// </para>
    /// </summary>
    [SettingCaption("Breakout signals per position",
        Tooltip = "At most this many break signals between one Open marker and the next. Three is "
            + "what the indicator draws.")]
    public int BreakoutEntriesPerRun { get; set; } = 3;

    /// <summary>
    /// Which set of lengths the four lines use.
    /// <para>
    /// This does NOT write the four numbers below: nothing here quietly changes another setting.
    /// The speed and the numbers are read together in <see cref="Lines"/>, and the numbers are
    /// what counts only on <see cref="MacSpeed.Custom"/>.
    /// </para>
    /// </summary>
    [SettingCaption("Line speed", SeparatorBefore = true, SubHeader = "Cloud",
        Tooltip = "The three speeds. Standard is 20/40/50/150, Fast is "
            + "20/30/40/80, Slow is 20/50/100/200. Choose Custom to use the four numbers below.")]
    public MacSpeed Speed { get; set; } = MacSpeed.Standard;

    /// <summary>
    /// The four lengths the lines are actually built from: the preset of <see cref="Speed"/>, or
    /// the four settings below when that is <see cref="MacSpeed.Custom"/>.
    /// <para>
    /// One place decides this, so the indicator and the chart overlay cannot drift apart. Clamping
    /// stays where it was, at the two places that build the lines.
    /// </para>
    /// </summary>
    public (int Fast, int Second, int Medium, int Slow) Lines() => Speed switch
    {
        MacSpeed.Fast => (20, 30, 40, 80),
        MacSpeed.Slow => (20, 50, 100, 200),
        MacSpeed.Custom => (FastEmaLength, SecondEmaLength, MediumSmaLength, SlowSmaLength),
        _ => (20, 40, 50, 150),
    };

    /// <summary>
    /// The fast line: EMA(20) on the close. A pullback bounces off this one, and it is the first
    /// half of the crossing that drives the cross trigger.
    /// <para>
    /// The four lengths belong together - see the note on <see cref="SlowSmaLength"/> before
    /// changing one of them.
    /// </para>
    /// </summary>
    [SettingCaption("Fast EMA", Indented = true,
        Tooltip = "The fast line, EMA(20) on the close. Counts only when the speed is "
            + "Custom. The four lengths belong together.")]
    public int FastEmaLength { get; set; } = 20;

    /// <summary>
    /// The second line: EMA(40) on the close. The fast line crossing THIS one is the cross trigger.
    /// </summary>
    [SettingCaption("Second EMA", Indented = true,
        Tooltip = "The second line, EMA(40) on the close. The fast line crossing this one is the "
            + "cross trigger."
            + " Counts only when the speed is Custom.")]
    public int SecondEmaLength { get; set; } = 40;

    /// <summary>The third line: SMA(50) on the close.</summary>
    [SettingCaption("Medium SMA", Indented = true,
        Tooltip = "The third line, SMA(50) on the close."
            + " Counts only when the speed is Custom.")]
    public int MediumSmaLength { get; set; } = 50;

    /// <summary>
    /// The slow line and the far edge of the cloud: SMA(150) on the close. Its slope drives the
    /// trend filter further down.
    /// <para>
    /// The four lengths are a SET, not four independent knobs: 20, 40, 50 and 150 together are what
    /// this strategy is. A run that wants a faster or a slower cloud scales all four in proportion.
    /// A test fails when one of the defaults moves, so changing one is always a deliberate act.
    /// </para>
    /// </summary>
    [SettingCaption("Slow SMA", Indented = true,
        Tooltip = "The slow line, SMA(150) on the close, whose slope drives the trend filter."
            + " Counts only when the speed is Custom.")]
    public int SlowSmaLength { get; set; } = 150;

    /// <summary>
    /// The candle has to close on the side of the WHOLE cloud the trade wants: above all four lines
    /// for a long, under all four for a short. A price between the edges is consolidation, not a
    /// trend.
    /// <para>
    /// Applies to the BREAKOUT trigger only. At a cloud cross the price sits on the cloud by
    /// definition, so asking it to be outside as well would switch that trigger off entirely.
    /// </para>
    /// </summary>
    [SettingCaption("Price outside the cloud",
        Tooltip = "The candle has to close above all four lines for a long, under all four for a "
            + "short. Applies to the breakout trigger only - at a cross the price is on the cloud.")]
    public bool RequirePriceOutsideCloud { get; set; } = true;

    /// <summary>
    /// How far the top and the bottom of the cloud have to be apart at the signal candle, as a
    /// percentage OF THE PRICE, so the same number means the same thing on a coin at 65 000 and one
    /// at 0.01. Zero accepts any width - which includes the flat market where the lines sit on top
    /// of each other.
    /// </summary>
    [SettingCaption("Minimum cloud width %",
        Tooltip = "How far the top and bottom of the cloud have to be apart at the signal candle, "
            + "as a percentage of the price. Zero accepts any width, including a flat market.")]
    public decimal MinimumCloudWidthPercentage { get; set; } = 0m;

    /// <summary>
    /// The cloud has to be WIDENING: top and bottom further apart at the signal candle than at the
    /// candle before it, so the trend is gaining strength. A cloud that is narrowing is a trend
    /// running out of breath.
    /// </summary>
    [SettingCaption("Cloud must be widening",
        Tooltip = "The cloud has to be wider than on the candle before, so the trend is gaining "
            + "strength rather than running out of it.")]
    public bool RequireCloudWidening { get; set; } = false;

    /// <summary>
    /// How far the slow line has to have moved over <see cref="SlowLineLookbackCandles"/> candles,
    /// as a percentage of its own value, in the direction of the trade. Zero switches the check off.
    /// <para>
    /// The slow line says how much weight every other signal deserves: a trade in the direction of a
    /// slow line that is going nowhere is a trade in a range. Which is why this is a filter rather
    /// than a trigger of its own.
    /// </para>
    /// </summary>
    [SettingCaption("Minimum slow line slope %", SubHeader = "Slow line", ColumnBreak = true,
        Tooltip = "How far the slow line has to have moved over the lookback, as a percentage of "
            + "its own value, in the direction of the trade. Zero switches the check off.")]
    public decimal MinimumSlowLineSlopePercentage { get; set; } = 0m;

    /// <summary>Over how many candles that movement is measured.</summary>
    [SettingCaption("Slow line lookback candles", Indented = true,
        Tooltip = "Over how many candles the movement of the slow line is measured. Changing this "
            + "rebuilds the indicator, like the line lengths do.")]
    public int SlowLineLookbackCandles { get; set; } = 10;

    /// <summary>
    /// How far the fast line has to have moved over <see cref="FastLineLookbackCandles"/> candles,
    /// as a percentage of its own value, in the direction of the trade. Zero switches the check off.
    /// <para>
    /// Drives the fast/slow cross, not the trend weight the slow line slope above gives: how much
    /// MOMENTUM the fast line itself carries at the moment it crosses. Works together with
    /// <see cref="MaximumFastLineSlopePercentage"/> as a band rather than a bare minimum - measured
    /// on 1D 3463 crossings, a slope under about 4% is noise and one over about 12.5% has usually
    /// already run its course, so the middle of the range is where the edge sits.
    /// </para>
    /// </summary>
    [SettingCaption("Minimum fast line slope %", SubHeader = "Fast line",
        Tooltip = "How far the fast line has to have moved over the lookback, as a percentage of "
            + "its own value, in the direction of the trade. Zero switches the check off.")]
    public decimal MinimumFastLineSlopePercentage { get; set; } = 0m;

    /// <summary>
    /// How far the fast line may have moved AT MOST over <see cref="FastLineLookbackCandles"/>
    /// candles, in the direction of the trade. Zero switches the check off.
    /// <para>
    /// Together with <see cref="MinimumFastLineSlopePercentage"/> this makes the slope a BAND: a
    /// crossing on a fast line already this steep has likely run its course rather than just
    /// started, and measured it performs about as poorly as one with no slope at all.
    /// </para>
    /// </summary>
    [SettingCaption("Maximum fast line slope %", Indented = true,
        Tooltip = "How far the fast line may have moved at most over the lookback, as a percentage "
            + "of its own value, in the direction of the trade. Zero switches the check off. A "
            + "crossing already this steep has likely run its course.")]
    public decimal MaximumFastLineSlopePercentage { get; set; } = 0m;

    /// <summary>Over how many candles that movement is measured.</summary>
    [SettingCaption("Fast line lookback candles", Indented = true,
        Tooltip = "Over how many candles the movement of the fast line is measured. Changing this "
            + "rebuilds the indicator, like the line lengths do.")]
    public int FastLineLookbackCandles { get; set; } = 10;

    /// <summary>
    /// How many candles left and right of a candle have to be lower (higher) before it counts as a
    /// pivot high (low). Larger means fewer and more important levels, and a level that is
    /// confirmed later: a pivot is only known once its right-hand candles are in.
    /// <para>
    /// Chart only. Since the breakout markers moved onto the RSI levels (see BrokeTheLevel), the
    /// strategy itself no longer reads this pivot - only the chart overlay draws it as the
    /// support/resistance line. See Mac.md.
    /// </para>
    /// </summary>
    [SettingCaption("Pivot candles left", SeparatorBefore = true, SubHeader = "Support and resistance (chart only)",
        Tooltip = "How many candles to the left have to be lower than the pivot candle. Chart only - "
            + "draws the support/resistance line, does not affect the strategy's own signals.")]
    public int PivotLeftCandles { get; set; } = 5;

    /// <summary>
    /// The right-hand side of the pivot. Also the delay: the level is only confirmed this many
    /// candles after the fact, which is why a break can never be measured against the candle that
    /// made the level.
    /// <para>
    /// Chart only, same as <see cref="PivotLeftCandles"/>.
    /// </para>
    /// </summary>
    [SettingCaption("Pivot candles right",
        Tooltip = "How many candles to the right have to be lower. Also the delay before the level "
            + "is confirmed, so a break is always against a level that was already there. Chart "
            + "only - draws the support/resistance line, does not affect the strategy's own signals.")]
    public int PivotRightCandles { get; set; } = 5;

    /// <summary>The RSI the levels are read from. Wilder's, the same one the RSI filter uses.</summary>
    [SettingCaption("RSI length for levels", SeparatorBefore = true, SubHeader = "Levels",
        Tooltip = "Length of the RSI the levels are taken from.")]
    public int RsiLevelLength { get; set; } = 14;

    /// <summary>
    /// The RSI level a support crossing goes up through. Measured at 35: the readings sit between
    /// 30.1 and 34.9 the candle before and 37.2 and 45.0 on the candle itself, so 30 misses every
    /// one of them and 40 misses half.
    /// </summary>
    [SettingCaption("RSI cross for support", Indented = true,
        Tooltip = "The RSI level that has to be crossed upwards for the candle's low to become "
            + "the support.")]
    public decimal RsiLevelSupportCross { get; set; } = 35m;

    /// <summary>The RSI level a resistance crossing comes down through. Measured at 65.</summary>
    [SettingCaption("RSI cross for resistance", Indented = true,
        Tooltip = "The RSI level that has to be crossed downwards for the candle's high to become "
            + "the resistance.")]
    public decimal RsiLevelResistanceCross { get; set; } = 65m;

    /// <summary>
    /// A long wants the RSI at or above its minimum, a short at or below its maximum: the momentum
    /// has to agree with the entry. Applies to whichever trigger fires.
    /// </summary>
    [SettingCaption("Use RSI filter", SeparatorBefore = true, SubHeader = "RSI filter",
        Tooltip = "Ask the RSI to agree with the entry: at or above the minimum for a long, at or "
            + "below the maximum for a short.")]
    public bool UseRsiFilter { get; set; } = false;

    /// <summary>The RSI a long needs at least, on the 0..100 scale.</summary>
    [SettingCaption("RSI minimum (long)", Indented = true, VisibleWhen = nameof(UseRsiFilter),
        Tooltip = "The RSI a long needs at least, on the 0..100 scale.")]
    public decimal RsiLongMinimum { get; set; } = 50m;

    /// <summary>The RSI a short may have at most, on the 0..100 scale.</summary>
    [SettingCaption("RSI maximum (short)", Indented = true, VisibleWhen = nameof(UseRsiFilter),
        Tooltip = "The RSI a short may have at most, on the 0..100 scale.")]
    public decimal RsiShortMaximum { get; set; } = 50m;

    /// <summary>
    /// The volume of the signal candle against a moving average of the volume before it: a break
    /// nobody trades is a break that does not hold. Off by default.
    /// </summary>
    [SettingCaption("Use volume filter", SeparatorBefore = true, SubHeader = "Volume",
        Tooltip = "The signal candle has to trade at a multiple of the average volume before it.")]
    public bool UseVolumeFilter { get; set; } = false;

    /// <summary>How many times the average volume the signal candle has to trade.</summary>
    [SettingCaption("Volume multiplier", Indented = true, VisibleWhen = nameof(UseVolumeFilter),
        Tooltip = "How many times the average volume the signal candle has to trade.")]
    public decimal VolumeMultiplier { get; set; } = 3m;

    /// <summary>
    /// How many candles the average is taken over. The signal candle itself is left out of it, so a
    /// spike is not part of its own average.
    /// </summary>
    [SettingCaption("Volume average candles", Indented = true, VisibleWhen = nameof(UseVolumeFilter),
        Tooltip = "How many candles before the signal candle the average volume is taken over. The "
            + "signal candle is left out of it.")]
    public int VolumeAverageCandles { get; set; } = 20;

    /// <summary>
    /// Leave the position when the close crosses back through the SECOND line against it: down
    /// through it for a long, up through it for a short.
    /// <para>
    /// This is the strategy's Close Long and Close Short, measured rather than invented: over
    /// twelve catalogued markers on four coins the close crossing the second line hits every one,
    /// eight of eight on the short side and four of four on the long side. Its own guide calls
    /// these the signals to act on, and a cluster of them near a level its best setup.
    /// </para>
    /// <para>
    /// Off by default, and it stacks with <see cref="ExitOnCloudFlip"/>: whichever fires first
    /// ends the position.
    /// </para>
    /// </summary>
    [SettingCaption("Exit on second line cross", SeparatorBefore = true, SubHeader = "Exit",
        Tooltip = "Leave when the close crosses back through the second line against the position.")]
    public bool ExitOnSecondLineCross { get; set; } = false;

    /// <summary>
    /// Leave when the cloud turns against the position. Off by default: the position is left to the
    /// stop loss and the take profit first, which is the setup every other strategy is measured in.
    /// Switching it on adds an extra way out, it does not replace the stop loss or the take profit.
    /// </summary>
    [SettingCaption("Exit on cloud flip", SeparatorBefore = true, SubHeader = "Exit",
        Tooltip = "Leave when the cloud turns against the position. Stop loss and take profit keep "
            + "working next to it.")]
    public bool ExitOnCloudFlip { get; set; } = false;

    /// <summary>
    /// How many closed candles the cloud has to be against the position before it leaves. Zero
    /// leaves on the first candle the EMAs cross back.
    /// </summary>
    [SettingCaption("Exit confirmation candles", Indented = true, EnabledWhen = nameof(ExitOnCloudFlip),
        Tooltip = "How many closed candles the cloud has to be against the position before it "
            + "leaves. Zero leaves on the first candle the EMAs cross back.")]
    public int ExitConfirmationCandles { get; set; } = 0;

    /// <summary>
    /// The stop loss as a multiple of the average true range of the signal interval instead of a
    /// fixed percentage, 0 = off (the trader's stop loss applies). A fixed 5% is nothing on a daily
    /// candle of one coin and a week of movement on another; the ATR scales the stop to how much the
    /// coin really moves. The percentage it comes to travels with the signal, so the trader and the
    /// Altrady webhook use it as the stop of that position, measured from the entry.
    /// </summary>
    [SettingCaption("Stop at ATR multiple", SeparatorBefore = true, SubHeader = "Stop loss",
        Tooltip = "The stop loss of the position as a multiple of the average true range of the signal interval, measured from the entry. 0 leaves the stop to the trader settings. Sent to Altrady as the stop of the position.")]
    public decimal StopAtrMultiplier { get; set; } = 0m;

    /// <summary>How many closed candles the average true range is taken over.</summary>
    [SettingCaption("ATR candles", Indented = true, Tooltip = "How many closed candles of the signal interval the average true range is taken over.")]
    public int StopAtrLength { get; set; } = 14;

    /// <summary>
    /// The stop never closer than this percentage from the entry, 0 = no lower bound. Holds for the
    /// ATR stop and for the stop behind the level alike.
    /// </summary>
    [SettingCaption("Stop minimum %", Indented = true, Tooltip = "Higher is a wider stop. The stop (ATR or behind the level) is never placed closer than this percentage from the entry, 0 = no lower bound. Keeps a quiet coin from getting a stop every small swing reaches.")]
    public decimal StopAtrMinimumPercentage { get; set; } = 0m;

    /// <summary>
    /// The stop never further than this percentage from the entry, 0 = no upper bound. Holds for the
    /// ATR stop and for the stop behind the level alike.
    /// </summary>
    [SettingCaption("Stop maximum %", Indented = true, Tooltip = "Lower is a tighter stop. The stop (ATR or behind the level) is never placed further than this percentage from the entry, 0 = no upper bound. Keeps a wild coin from running far against the position.")]
    public decimal StopAtrMaximumPercentage { get; set; } = 0m;

    /// <summary>
    /// Place the stop behind the nearest level instead of at a distance: for a long under the
    /// highest of the resistance and the support that lies under the entry, for a short above the
    /// lowest that lies above it. After a breakout that is the level just broken - the classic place
    /// for the stop, because a close back under it means the break failed.
    /// <para>
    /// Takes precedence over the ATR stop; when there is no level behind the entry the ATR stop
    /// applies (when set), and otherwise the trader's own stop. The bounds above hold for it too.
    /// </para>
    /// </summary>
    [SettingCaption("Stop behind the level", Tooltip = "Puts the stop just behind the level the price broke (or the nearest level behind the entry). Without such a level the ATR stop or the trader's stop applies.")]
    public bool StopBehindLevel { get; set; } = false;

    /// <summary>
    /// How far beyond the level the stop goes, in average true ranges (over <see cref="StopAtrLength"/>
    /// candles), so a wick that just touches the level does not stop the position out. 0 puts the
    /// stop exactly on the level.
    /// </summary>
    [SettingCaption("Margin beyond the level (ATR)", Indented = true, EnabledWhen = nameof(StopBehindLevel),
        Tooltip = "Higher is a wider stop. How many average true ranges beyond the level the stop lies, for example 0.5 is half an average candle range. 0 puts it exactly on the level.")]
    public decimal StopLevelMarginAtr { get; set; } = 0.5m;

    /// <summary>
    /// Place the DCA levels on the cloud lines behind the entry instead of at the fixed percentages
    /// of the trader: for a long the lines under the entry, near to far, for a short the lines above
    /// it. As many levels as the trader's DCA list has, with its factors; a line closer than
    /// <see cref="DcaLineMinimumPercentage"/> to the entry or to the level before it is skipped. The
    /// levels are fixed at the entry (the percentages travel with the signal to the trader and to
    /// Altrady); they do not follow the lines afterwards. Without a line behind the entry the
    /// trader's own DCA list applies.
    /// </summary>
    [SettingCaption("DCAs on the cloud lines", SeparatorBefore = true, SubHeader = "Levels on the cloud lines",
        Tooltip = "Puts the DCA orders on the price of the cloud lines behind the entry (under it for a long), near to far, with the factors of the trader's DCA list. Fixed at the entry, also for Altrady. Without a line behind the entry the trader's DCA list applies.")]
    public bool DcaOnLines { get; set; } = false;

    /// <summary>
    /// The smallest distance, in percent, of a DCA on a line from the entry and from the DCA before
    /// it. Two lines close together then give one DCA, not two orders on almost the same price.
    /// Also the smallest distance of the stop line beyond the last DCA.
    /// </summary>
    [SettingCaption("Minimum distance %", Indented = true,
        Tooltip = "Higher spreads the levels further. A line closer than this percentage to the entry or to the level before it is skipped, for the DCAs as well as for the stop on the line.", Minimum = 0)]
    public decimal DcaLineMinimumPercentage { get; set; } = 0.5m;

    /// <summary>
    /// Place the stop on the first cloud line beyond the deepest DCA (beyond the entry when there are
    /// no DCAs), plus <see cref="StopLineMarginPercentage"/>. A close through that line means the
    /// trend the entry bet on has broken. Takes precedence over the stop behind the level and the ATR
    /// stop; without such a line those apply. The stop bounds above hold for it too.
    /// </summary>
    [SettingCaption("Stop on the line beyond the last DCA", Indented = true,
        Tooltip = "Puts the stop on the first cloud line beyond the deepest DCA (under it for a long), plus the margin below. Fixed at the entry, also for Altrady. Without such a line the stop behind the level, the ATR stop or the trader's stop applies.")]
    public bool StopOnLineBeyondDca { get; set; } = false;

    /// <summary>How far beyond that line the stop lies, in percent of the entry. 0 puts it on the line.</summary>
    [SettingCaption("Margin beyond the line %", Indented = true, EnabledWhen = nameof(StopOnLineBeyondDca),
        Tooltip = "Higher is a wider stop. How many percent beyond the line the stop lies, so a wick that just touches the line does not stop the position out. 0 puts it exactly on the line.", Minimum = 0)]
    public decimal StopLineMarginPercentage { get; set; } = 0.5m;

    /// <summary>
    /// The take profit as a multiple of the stop of THIS signal (the ATR stop or the stop behind
    /// the level), 0 = off and the trader's take profit grid applies. Set, it replaces that grid by
    /// one target that closes the whole position. A signal without its own stop keeps the grid.
    /// </summary>
    [SettingCaption("Take profit at stop multiple", SeparatorBefore = true, SubHeader = "Take profit",
        Tooltip = "Higher is a further target. The take profit as a multiple of the stop of the signal, for example 2 with a stop of 4% gives a target of 8%. 0 leaves the take profit to the trader settings. Only works with the ATR stop or the stop behind the level.")]
    public decimal TakeProfitStopMultiple { get; set; } = 0m;

    /// <summary>
    /// The price the signal hands over as its entry. Only used when the trader enters with a LIMIT
    /// order (Settings.Trading.EntryOrderType): the order then waits at this price until it fills or
    /// Trading.EntryRemoveTime candles have passed. A market entry ignores it.
    /// <para>
    /// A MAC position often dips once more after the signal; a limit at the level or at the second
    /// line buys that dip instead of the close. The price it cannot buy is a breakout that runs on
    /// without looking back.
    /// </para>
    /// </summary>
    [SettingCaption("Limit entry price", SeparatorBefore = true, SubHeader = "Limit entry",
        Tooltip = "Where the limit entry waits: Close is the close of the signal candle, Level is the level just broken (the retest), SecondLine is the second line of the cloud. Needs the entry order type Limit in the trader settings.")]
    public MacEntryPrice LimitEntryPrice { get; set; } = MacEntryPrice.Close;

    public MacSettings() : base()
    {
        SoundFileLong = "sound-signal-oversold.wav";
        SoundFileShort = "sound-signal-overbought.wav";

        // A breakout strategy: the mean-reversion entry conditions of the global fallback would
        // fight the idea, so this strategy brings its own (empty) set.
        EntryConditions = new SettingsEntryConditions();
    }
}
