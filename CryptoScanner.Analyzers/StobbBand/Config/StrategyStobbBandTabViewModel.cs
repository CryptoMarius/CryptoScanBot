using CommunityToolkit.Mvvm.ComponentModel;

using CryptoScanner.Analyzers.Stobb.Config;
using CryptoScanner.Config.ViewModels;

namespace CryptoScanner.Analyzers.StobbBand.Config;

public partial class StrategyStobbBandTabViewModel : ObservableObject
{
    [ObservableProperty]
    SoundAndColorsViewModel _soundAndColorsViewModel;

    // The signal rules: the same settings box as the plain stobb tab
    [ObservableProperty]
    StrategyStobbSettingsViewModel _strategyStobbSettingsViewModel;

    // Entry, DCAs, stop-loss and take profit of stobb.band
    [ObservableProperty]
    StrategyStobbBandSettingsViewModel _strategyStobbBandSettingsViewModel;

    // Which intervals this strategy runs on. Empty means "the same as the side".
    [ObservableProperty]
    IntervalViewModel _intervalViewModel;

    [ObservableProperty]
    StrategyEntryConditionsViewModel _strategyEntryConditionsViewModel;

    public StrategyStobbBandTabViewModel()
    {
        _soundAndColorsViewModel = new();
        _strategyStobbSettingsViewModel = new();
        _strategyStobbBandSettingsViewModel = new();
        _intervalViewModel = new();
        _strategyEntryConditionsViewModel = new();
    }


    internal void LoadConfig(StobbBandSettings settings)
    {
        SoundAndColorsViewModel.LoadConfig(settings);
        StrategyStobbSettingsViewModel.LoadConfig(settings);
        StrategyStobbBandSettingsViewModel.LoadConfig(settings);
        IntervalViewModel.LoadStrategyConfig(settings.IntervalList);
        StrategyEntryConditionsViewModel.LoadConfig(settings);
    }

    internal void SaveConfig(StobbBandSettings settings)
    {
        SoundAndColorsViewModel.SaveConfig(settings);
        StrategyStobbSettingsViewModel.SaveConfig(settings);
        StrategyStobbBandSettingsViewModel.SaveConfig(settings);
        IntervalViewModel.SaveStrategyConfig(settings.IntervalList);
        StrategyEntryConditionsViewModel.SaveConfig(settings);
    }
}
