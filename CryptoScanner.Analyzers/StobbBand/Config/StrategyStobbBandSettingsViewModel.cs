using CommunityToolkit.Mvvm.ComponentModel;

namespace CryptoScanner.Analyzers.StobbBand.Config;

public partial class StrategyStobbBandSettingsViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _takeProfitMoving = false;

    [ObservableProperty]
    private decimal _entryAtrFactor = 0.5m;

    [ObservableProperty]
    private int _volumeCandlesMinimum = 10;

    [ObservableProperty]
    private int _volumeCandlesLookback = 14;

    [ObservableProperty]
    private decimal _dcaBandWidths = 1.0m;

    [ObservableProperty]
    private decimal _dca1Factor = 100m;

    [ObservableProperty]
    private decimal _dca2Factor = 200m;

    [ObservableProperty]
    private decimal _stopLossBandWidths = 4.0m;

    [ObservableProperty]
    private decimal _takeProfitBandPercentage = 75m;

    [ObservableProperty]
    private decimal _takeProfitMinimumPercentage = 0.5m;

    public void LoadConfig(StobbBandSettings settings)
    {
        EntryAtrFactor = settings.EntryAtrFactor;
        VolumeCandlesMinimum = settings.VolumeCandlesMinimum;
        VolumeCandlesLookback = settings.VolumeCandlesLookback;
        DcaBandWidths = settings.DcaBandWidths;
        Dca1Factor = settings.Dca1Factor;
        Dca2Factor = settings.Dca2Factor;
        StopLossBandWidths = settings.StopLossBandWidths;
        TakeProfitBandPercentage = settings.TakeProfitBandPercentage;
        TakeProfitMinimumPercentage = settings.TakeProfitMinimumPercentage;
        TakeProfitMoving = settings.TakeProfitMoving;
    }

    public void SaveConfig(StobbBandSettings settings)
    {
        settings.EntryAtrFactor = EntryAtrFactor;
        settings.VolumeCandlesMinimum = VolumeCandlesMinimum;
        settings.VolumeCandlesLookback = VolumeCandlesLookback;
        settings.DcaBandWidths = DcaBandWidths;
        settings.Dca1Factor = Dca1Factor;
        settings.Dca2Factor = Dca2Factor;
        settings.StopLossBandWidths = StopLossBandWidths;
        settings.TakeProfitBandPercentage = TakeProfitBandPercentage;
        settings.TakeProfitMinimumPercentage = TakeProfitMinimumPercentage;
        settings.TakeProfitMoving = TakeProfitMoving;
    }
}
