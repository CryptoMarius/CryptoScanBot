using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.StobbBand;

/// <summary>
/// The stobb signal with its own way in and out: a limit entry an ATR fraction behind the close,
/// two DCAs one band width apart, a stop-loss a few band widths under the average after the last
/// DCA, and a take profit on a level inside the Bollinger band. Everything the plain stobb can do is
/// inherited (it derives from <see cref="StobbSettings"/>), so the two can be tuned apart.
/// <para>
/// Every price is fixed on the signal candle and handed to the trader as a percentage from the
/// entry, the way the trader takes a strategy's own levels (OverrideSignalPrice, OverrideDcaList,
/// OverrideSlPercentage, OverrideProfitPercentage). Because the DCAs are limit orders, the average
/// after each DCA is known in advance, so the stop under that average can be expressed as a
/// distance from the entry as well.
/// </para>
/// </summary>
[Serializable]
public class StobbBandSettings : StobbSettings
{
    /// <summary>
    /// The limit entry lies this many ATR(14) behind the close of the signal candle: under it for a
    /// long, above it for a short. 0 enters at the close. Only used with the entry order type Limit.
    /// </summary>
    [SettingCaption("Entry: ATR(14) behind the close", SeparatorBefore = true, SubHeader = "Entry",
        Tooltip = "The limit entry lies this many ATR(14) behind the close of the signal candle "
            + "(under it for a long, above it for a short). 0 enters at the close. "
            + "Only used when the entry order type is Limit.")]
    public decimal EntryAtrFactor { get; set; } = 0.5m;

    /// <summary>At least this many of the last candles (the signal candle included) must have volume.</summary>
    [SettingCaption("Candles with volume, at least",
        Tooltip = "At least this many of the last candles (see the next setting, the signal candle "
            + "included) must have volume, and the signal candle itself always must. 0 switches the check off.")]
    public int VolumeCandlesMinimum { get; set; } = 10;

    /// <summary>The number of candles the volume check looks at.</summary>
    [SettingCaption("Candles with volume, out of", Indented = true)]
    public int VolumeCandlesLookback { get; set; } = 14;

    /// <summary>
    /// The distance of each DCA in band widths: the first one from the entry, the second one from
    /// the average after the first. 0 places no DCAs (the trader then uses no ladder at all).
    /// </summary>
    [SettingCaption("DCA distance in band widths", SeparatorBefore = true, SubHeader = "DCA and stop-loss",
        Tooltip = "The first DCA lies this many band widths from the entry, the second one this many "
            + "band widths from the average after the first DCA. 0 places no DCAs.")]
    public decimal DcaBandWidths { get; set; } = 1.0m;

    /// <summary>The size of the first DCA, 100 = the entry amount again.</summary>
    [SettingCaption("First DCA factor", Indented = true, Tooltip = "100 = the entry amount again.")]
    public decimal Dca1Factor { get; set; } = 100m;

    /// <summary>The size of the second DCA, 200 = twice the entry amount.</summary>
    [SettingCaption("Second DCA factor", Indented = true, Tooltip = "200 = twice the entry amount.")]
    public decimal Dca2Factor { get; set; } = 200m;

    /// <summary>
    /// The stop-loss lies this many band widths beyond the average after the last DCA. Handed to the
    /// trader as a distance from the entry.
    /// </summary>
    [SettingCaption("Stop-loss in band widths beyond the average",
        Tooltip = "The stop-loss lies this many band widths beyond the average after the last DCA "
            + "(under it for a long, above it for a short). 0 leaves the stop-loss to the trader.")]
    public decimal StopLossBandWidths { get; set; } = 4.0m;

    /// <summary>
    /// The take profit level inside the band of the signal candle, as a percentage of the band
    /// measured from the side of the trade: 75 for a long is lower + 0.75 x (upper - lower), for a
    /// short upper - 0.75 x (upper - lower). 0 leaves the take profit to the trader.
    /// </summary>
    [SettingCaption("Take profit: level in the band (%)", SeparatorBefore = true, SubHeader = "Take profit",
        Tooltip = "The take profit lies at this percentage of the Bollinger band of the signal candle, "
            + "measured from the band on the side of the trade: 75 is three quarters of the way to the "
            + "opposite band. 0 leaves the take profit to the trader.")]
    public decimal TakeProfitBandPercentage { get; set; } = 75m;

    /// <summary>The take profit is never closer than this to the entry.</summary>
    [SettingCaption("Take profit at least (%)", Indented = true,
        Tooltip = "The take profit is never closer than this percentage to the entry.")]
    public decimal TakeProfitMinimumPercentage { get; set; } = 0.5m;

    /// <summary>
    /// Moves the take profit along with the band: on every close of a candle of the position's
    /// interval the take profit goes to the same level in the band of that candle, never closer than
    /// the minimum above to the break-even price. Off keeps the level of the signal candle.
    /// </summary>
    [SettingCaption("Take profit moves with the band", Indented = true,
        Tooltip = "On every close of a candle of the position's interval the take profit moves to the "
            + "same level in the band of that candle, never closer than the minimum to the break-even "
            + "price. Off keeps the level of the signal candle.")]
    public bool TakeProfitMoving { get; set; } = false;

    public StobbBandSettings() : base()
    {
        // No upper limit on the band width: wide bands are the ones that pay the most here.
        BBMaxPercentage = 0;
    }
}
