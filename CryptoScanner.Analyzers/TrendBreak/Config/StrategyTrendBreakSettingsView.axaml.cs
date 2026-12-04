using Avalonia.Controls;

namespace CryptoScanner.Analyzers.TrendBreak.Config;

public partial class StrategyTrendBreakSettingsView : UserControl
{
    public StrategyTrendBreakSettingsView()
    {
        InitializeComponent();

        if (DataContext == null)
        {
            DataContext = new StrategyTrendBreakSettingsViewModel();
        }
    }
}
