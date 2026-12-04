using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.TrendBreak;

/// <summary>
/// Trend breakout: a close beyond the highest high or lowest low of the previous candles, on the
/// side of a long EMA, with a stop a multiple of the ATR away and a take profit at a multiple of
/// that risk. Defaults: 20 candles, EMA 200, stop 2 x ATR(14), take profit 2R, step filter on.
/// See TrendBreak.md for the rules and what was measured.
/// </summary>
[Serializable]
public class TrendBreakSettings : SettingsSignalStrategyBase
{
    /// <summary>The number of previous candles whose highest high / lowest low the close has to beat.</summary>
    [SettingCaption("Breakout candles", SubHeader = "Entry",
        Tooltip = "A long wants a close above the highest high of this many previous candles, a short a "
            + "close below their lowest low. The candle itself does not count.")]
    public int BreakoutCandles { get; set; } = 20;

    /// <summary>Length of the trend EMA on the close: longs only above it, shorts only below it.</summary>
    [SettingCaption("Trend EMA length",
        Tooltip = "Longs only when the close is above this EMA of the close, shorts only when it is below.")]
    public int TrendEmaLength { get; set; } = 200;

    /// <summary>
    /// A new entry has to lie beyond the previous entry on the same side: a long above the previous
    /// long, a short below the previous short. Forgotten once the close crosses the trend EMA.
    /// </summary>
    [SettingCaption("Step filter",
        Tooltip = "A new long has to enter above the previous long, a new short below the previous short. "
            + "The previous entry is forgotten once the close crosses the trend EMA. The strategy follows "
            + "its own trades on the candles for this, also the ones the trader did not open.")]
    public bool StepFilter { get; set; } = true;

    /// <summary>Minimum ADX(14) on the signal candle. Zero switches it off.</summary>
    [SettingCaption("Minimum ADX (0 = off)", SeparatorBefore = true, SubHeader = "Filters",
        Tooltip = "The ADX(14) of the signal candle has to be above this value. Zero switches the filter off.")]
    public decimal MinimumAdx { get; set; } = 0m;

    /// <summary>Minimum distance between the close and the trend EMA, in ATR. Zero switches it off.</summary>
    [SettingCaption("Minimum distance from the EMA (ATR, 0 = off)",
        Tooltip = "The close has to be at least this many ATR away from the trend EMA. Zero switches the "
            + "filter off.")]
    public decimal MinimumEmaDistanceAtr { get; set; } = 0m;

    /// <summary>
    /// The volume of the signal candle has to be above this multiple of the average volume of the 20
    /// candles before it. Zero switches it off.
    /// </summary>
    [SettingCaption("Volume multiple (0 = off)",
        Tooltip = "The volume of the signal candle has to be above this multiple of the average volume of "
            + "the 20 candles before it. Zero switches the filter off.")]
    public decimal VolumeMultiple { get; set; } = 0m;

    /// <summary>Stop loss distance from the entry, in ATR(14) of the signal candle.</summary>
    [SettingCaption("Stop loss (ATR)", SeparatorBefore = true, SubHeader = "Exit",
        Tooltip = "The stop loss lies this many ATR(14) of the signal candle away from the entry. It is "
            + "handed to the trader as a percentage of the entry.")]
    public decimal StopLossAtr { get; set; } = 2.0m;

    /// <summary>Take profit as a multiple of the stop loss distance (the risk).</summary>
    [SettingCaption("Take profit (R)",
        Tooltip = "The take profit lies this many times the stop loss distance away from the entry, as one "
            + "order for the whole position. No DCA's.")]
    public decimal TakeProfitR { get; set; } = 2.0m;

    public TrendBreakSettings() : base()
    {
        // Measured positive on 4h; 1h was around zero and 15m lost on every variant (see TrendBreak.md).
        IntervalList.Add("4h");
    }
}
