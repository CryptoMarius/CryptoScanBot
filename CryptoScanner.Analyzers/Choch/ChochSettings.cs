using CryptoScanner.Core.Enums;

namespace CryptoScanner.Core.Settings.Strategy;

[Serializable]
public class ChochSettings : SettingsSignalStrategyBase
{
    // The signal classes skip everything under 5m ("the very noisy lower timeframes"). Saying so
    // here greys those intervals out in the interval picker, where before 1m and 3m were offered
    // and then produced zero signals without a word (open point 110).
    public override CryptoIntervalPeriod MinimumInterval => CryptoIntervalPeriod.interval5m;

    // When true the pullback variants require a BOS (Break of Structure) confirmation
    // in the new trend direction AFTER the CHoCH event before the signal fires.
    // Flow: CHoCH → pullback pivot → BOS confirms new trend → candle breaks pivot → signal.
    [SettingCaption("Require a Break of Structure confirmation",
        Tooltip = "Only for choch.secondary.pullback: after the change of character the new trend "
            + "direction first has to be confirmed by a Break of Structure before the signal fires. "
            + "Flow: CHoCH, pullback pivot, BOS confirms the new trend, candle breaks the pivot, signal.")]
    public bool RequireBosConfirmation { get; set; } = false;

    // A swing that only just gets past the old high or low often is a test of a resistance or support
    // zone, not a break of it. Applies to all four variants. The trend itself does not look at it: the
    // CHoCH is still there, it only gives no signal.
    [SettingCaption("Minimum break of the level %", Minimum = 0,
        Tooltip = "How far the swing has to go beyond the level it breaks, in percent of that level, "
            + "before the change of character gives a signal. A swing that only just gets past an old "
            + "high or low is often a test of a resistance or support. 0 = every break counts.")]
    public decimal MinimumBreakPercentage { get; set; } = 0m;

    // choch.primary.pullback, since 30-12-2026: counted from the candle that closed beyond the level
    [SettingCaption("Pullback within candles", Minimum = 1,
        Tooltip = "Only for choch.primary.pullback. After the change of character the price has to come "
            + "back to the broken level and close beyond it again within this number of candles, "
            + "otherwise there is no signal.")]
    public int PullbackMaxCandles { get; set; } = 20;


    public ChochSettings() : base()
    {
        SoundFileLong = "sound-choch-oversold.wav";
        SoundFileShort = "sound-choch-overbought.wav";
    }

}
