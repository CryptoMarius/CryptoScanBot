using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.StobbBand.Config;

public class StobbBandConfigView : IConfigView
{
    private readonly StrategyStobbBandTabViewModel _viewModel = new();

    public string TabHeader => StobbBandPlugin.StrategyInternal;
    public string StrategyName => StobbBandPlugin.Name;

    // The same two strings the header of StrategyStobbBandTabView.axaml shows.
    public string StrategyTitle => "STOBB.BAND – Stobb with band based entry, DCAs and exit";
    public string StrategyDescription => "The stobb signal with a limit entry behind the close, DCAs and stop-loss in band widths and a take profit inside the band";

    // No wiki page yet; set once the page exists.
    public string? WikiUrl => null;

    public object CreateSettingsView()
    {
        return new StrategyStobbBandTabView { DataContext = _viewModel };
    }

    public void LoadConfig(SettingsSignalStrategyBase settings)
    {
        _viewModel.LoadConfig(ToConcrete(settings));
    }

    public void SaveConfig(SettingsSignalStrategyBase settings)
    {
        _viewModel.SaveConfig(ToConcrete(settings));
    }

    private static StobbBandSettings ToConcrete(SettingsSignalStrategyBase settings)
        => settings as StobbBandSettings ?? StobbBandPlugin.Settings;
}
