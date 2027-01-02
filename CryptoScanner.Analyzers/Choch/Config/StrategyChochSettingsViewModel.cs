using CommunityToolkit.Mvvm.ComponentModel;

using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.Choch.Config;

public partial class StrategyChochSettingsViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _requireBosConfirmation = false;

    [ObservableProperty]
    private decimal _minimumBreakPercentage = 0m;

    [ObservableProperty]
    private int _pullbackMaxCandles = 20;

    public void LoadConfig(ChochSettings settings)
    {
        RequireBosConfirmation = settings.RequireBosConfirmation;
        MinimumBreakPercentage = settings.MinimumBreakPercentage;
        PullbackMaxCandles = settings.PullbackMaxCandles;
    }

    public void SaveConfig(ChochSettings settings)
    {
        settings.RequireBosConfirmation = RequireBosConfirmation;
        settings.MinimumBreakPercentage = Math.Max(0m, MinimumBreakPercentage);
        settings.PullbackMaxCandles = Math.Max(1, PullbackMaxCandles);
    }
}
