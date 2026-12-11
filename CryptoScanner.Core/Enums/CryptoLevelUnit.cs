namespace CryptoScanner.Core.Enums;

/// <summary>
/// The unit the distance of a DCA level or of the stop-loss is entered in (SettingsTrading.DcaUnit
/// and StopLossUnit).
/// </summary>
public enum CryptoLevelUnit
{
    /// <summary>Percent of the price, as it always was.</summary>
    Percentage = 0,

    /// <summary>
    /// Bollinger band widths of the signal candle: 1 = one band width (100 x (upper / lower - 1))
    /// away. A coin in a wide band gets its levels further away than a coin in a narrow band.
    /// </summary>
    BandWidths = 1,
}
