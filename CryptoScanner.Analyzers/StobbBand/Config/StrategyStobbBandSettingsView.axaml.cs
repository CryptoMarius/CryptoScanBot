using Avalonia.Controls;

namespace CryptoScanner.Analyzers.StobbBand.Config;

public partial class StrategyStobbBandSettingsView : UserControl
{
    public StrategyStobbBandSettingsView()
    {
        InitializeComponent();

        if (DataContext == null)
        {
            DataContext = new StrategyStobbBandSettingsViewModel();
        }
    }
}
