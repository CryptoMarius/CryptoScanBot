using CryptoScanner.Analyzers.Stobb.Signal;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Settings.Strategy;
using CryptoScanner.Core.Signal;

namespace CryptoScanner.Analyzers.StobbBand.Signal;

/// <summary>
/// The stobb signal (Short) with the entry, DCAs, stop-loss and take profit of stobb.band. The signal
/// rules themselves are those of <see cref="SignalStobbShort"/>, read from the stobb.band settings.
/// </summary>
public class StobbBandShort : SignalStobbShort
{
    private readonly StobbBandLevelsOfSignal levels = new();

    protected override StobbSettings Settings => StobbBandPlugin.Settings;

    public override decimal? OverrideSignalPrice => levels.EntryPrice;
    public override decimal? OverrideSlPercentage => levels.StopLossPercentage;
    public override decimal? OverrideProfitPercentage => levels.ProfitPercentage;
    public override List<CryptoDcaEntry>? OverrideDcaList => levels.DcaList;

    public override decimal? OverrideSafetyNetProfitPercentage => levels.SafetyNetProfitPercentage;
    public override bool HasMovingTakeProfit => StobbBandPlugin.Settings.TakeProfitMoving;
    public override decimal? MovingTakeProfitPercentage(decimal breakEvenPrice)
        => StobbBandLevelsOfSignal.MovingTakeProfitPercentage(this, StobbBandPlugin.Settings, breakEvenPrice);


    public override bool IsSignal()
    {
        levels.Clear();
        if (!base.IsSignal())
            return false;

        if (!levels.Calculate(this, StobbBandPlugin.Settings, out string text))
        {
            ExtraText = text;
            return false;
        }
        ExtraText += text;
        return true;
    }


    public override bool AdditionalChecks(MyData data, out string response)
    {
        if (!StobbBandLevelsOfSignal.VolumeOkay(this, StobbBandPlugin.Settings, out response))
            return false;
        return base.AdditionalChecks(data, out response);
    }
}
