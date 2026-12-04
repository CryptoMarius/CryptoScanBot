using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.StobbBand;

/// <summary>
/// The stobb signal with an entry, DCAs, stop-loss and take profit of its own, all derived from the
/// Bollinger band and the ATR of the signal candle: a limit entry an ATR fraction behind the close,
/// two DCAs one band width apart, a stop-loss a few band widths beyond the average after the last
/// DCA and a take profit at three quarters of the band. See StobbBand.md.
/// </summary>
public class StobbBandPlugin : IStrategyPlugin
{
    public const string StrategyInternal = "StobbBand";

    /// <summary>The strategy key, also the key of the settings and of the emulator overrides.</summary>
    public const string Name = "stobb.band";

    public string StrategyName => Name;
    public string StrategyNameCamelCase => StrategyInternal;

    public IReadOnlyList<StrategyRegistration> Strategies { get; } =
    [
        new(Name,
            typeof(Signal.StobbBandLong),
            typeof(Signal.StobbBandShort)
        ),
    ];

    public static StobbBandSettings Settings { get; internal set; } = new();

    public static SettingsSignalStrategyBase CreateSettings()
    {
        Settings = new StobbBandSettings();
        return Settings;
    }

    public SettingsSignalStrategyBase SettingsBase
    {
        get => Settings;
        set
        {
            if (value is not StobbBandSettings s)
                throw new NotImplementedException();
            Settings = s;
        }
    }

    /// <summary>No overlay of its own: the Bollinger bands are already in the chart.</summary>
    public IChartOverlay? ChartOverlay { get; } = null;
    public IConfigView? ConfigView { get; } = new Config.StobbBandConfigView();
}
