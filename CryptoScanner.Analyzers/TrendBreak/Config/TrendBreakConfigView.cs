using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.TrendBreak.Config;

public class TrendBreakConfigView : IConfigView
{
    private readonly StrategyTrendBreakTabViewModel _viewModel = new();

    public string TabHeader => TrendBreakPlugin.StrategyInternal;
    public string StrategyName => TrendBreakPlugin.StrategyInternal.ToLower();

    // The same two strings the header of StrategyTrendBreakTabView.axaml shows.
    public string StrategyTitle => "TRENDBREAK – Trend breakout";
    public string StrategyDescription => "A close beyond the highest high or lowest low of the previous candles on the side of the trend EMA, stop in ATR, one take profit in R";
    public string WikiUrl => "https://github.com/CryptoMarius/CryptoScanBot/wiki/Trend-Breakout-(TrendBreak)";

    public object CreateSettingsView()
    {
        return new StrategyTrendBreakTabView { DataContext = _viewModel };
    }

    public void LoadConfig(SettingsSignalStrategyBase settings)
    {
        _viewModel.LoadConfig(ToConcrete(settings));
    }

    public void SaveConfig(SettingsSignalStrategyBase settings)
    {
        _viewModel.SaveConfig(ToConcrete(settings));
    }

    private static TrendBreakSettings ToConcrete(SettingsSignalStrategyBase settings)
        => settings as TrendBreakSettings ?? TrendBreakPlugin.Settings;
}
