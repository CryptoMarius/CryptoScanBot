using CommunityToolkit.Mvvm.ComponentModel;

namespace CryptoScanner.Analyzers.TrendBreak.Config;

public partial class StrategyTrendBreakSettingsViewModel : ObservableObject
{
    [ObservableProperty]
    private int _breakoutCandles = 20;

    [ObservableProperty]
    private int _trendEmaLength = 200;

    [ObservableProperty]
    private bool _stepFilter = true;

    [ObservableProperty]
    private decimal _minimumAdx = 0m;

    [ObservableProperty]
    private decimal _minimumEmaDistanceAtr = 0m;

    [ObservableProperty]
    private decimal _volumeMultiple = 0m;

    [ObservableProperty]
    private decimal _stopLossAtr = 2.0m;

    [ObservableProperty]
    private decimal _takeProfitR = 2.0m;


    public void LoadConfig(TrendBreakSettings settings)
    {
        BreakoutCandles = settings.BreakoutCandles;
        TrendEmaLength = settings.TrendEmaLength;
        StepFilter = settings.StepFilter;
        MinimumAdx = settings.MinimumAdx;
        MinimumEmaDistanceAtr = settings.MinimumEmaDistanceAtr;
        VolumeMultiple = settings.VolumeMultiple;
        StopLossAtr = settings.StopLossAtr;
        TakeProfitR = settings.TakeProfitR;
    }

    public void SaveConfig(TrendBreakSettings settings)
    {
        settings.BreakoutCandles = BreakoutCandles;
        settings.TrendEmaLength = TrendEmaLength;
        settings.StepFilter = StepFilter;
        settings.MinimumAdx = MinimumAdx;
        settings.MinimumEmaDistanceAtr = MinimumEmaDistanceAtr;
        settings.VolumeMultiple = VolumeMultiple;
        settings.StopLossAtr = StopLossAtr;
        settings.TakeProfitR = TakeProfitR;
    }
}
