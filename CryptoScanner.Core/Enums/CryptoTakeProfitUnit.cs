namespace CryptoScanner.Core.Enums;

/// <summary>
/// How the take profit is placed (SettingsTrading.TakeProfitUnit).
/// </summary>
public enum CryptoTakeProfitUnit
{
    /// <summary>The take profit list (SettingsTrading.TpList), percentages from the break-even price.</summary>
    Percentage = 0,

    /// <summary>
    /// One take profit for the whole position on a level inside the Bollinger band
    /// (SettingsTrading.TakeProfitBandPercentage: 50 = the SMA20), never closer to the break-even
    /// price than TakeProfitMinimumPercentage, and optionally moving with the band.
    /// </summary>
    BandLevel = 1,
}
