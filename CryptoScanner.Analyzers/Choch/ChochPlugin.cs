using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.Choch;

//***************************************************
// CHoCH — fires on a Change of Character of the ZigZag-derived structure.
// Primary / Secondary chooses which trend slot is read. The .pullback variants
// additionally require an opposite zigzag pivot + breakthrough before stepping in.
//***************************************************
public class ChochPlugin : IStrategyPlugin
{
    public const string StrategyInternal = "Choch";
    public string StrategyName => StrategyInternal.ToLower();
    public string StrategyNameCamelCase => StrategyInternal;

    /// <summary>
    /// How many candles old the swing point behind a signal may be: the broken swing of the change of
    /// character for the direct variants, the pullback pivot for the pullback variants. The ZigZag needs a
    /// few candles to confirm a pivot, so zero would leave nothing. Same number as the trend strategy.
    /// </summary>
    internal const int MaxPivotAgeCandles = 5;

    public IReadOnlyList<StrategyRegistration> Strategies { get; } =
    [
        new("choch.primary",
            typeof(Signal.SignalChochPrimaryLong),
            typeof(Signal.SignalChochPrimaryShort)
        ),

        new("choch.primary.pullback",
            typeof(Signal.SignalChochPrimaryPullbackLong),
            typeof(Signal.SignalChochPrimaryPullbackShort)
        ),

        new("choch.secondary",
            typeof(Signal.SignalChochSecondaryLong),
            typeof(Signal.SignalChochSecondaryShort)
        ),

        new("choch.secondary.pullback",
            typeof(Signal.SignalChochSecondaryPullbackLong),
            typeof(Signal.SignalChochSecondaryPullbackShort)
        ),
    ];


    public static ChochSettings Settings { get; internal set; } = new();
    public SettingsSignalStrategyBase SettingsBase
    {
        get => Settings;
        set
        {
            if (value is not ChochSettings s)
                throw new NotImplementedException();
            Settings = s;
        }
    }

    public static SettingsSignalStrategyBase CreateSettings()
    {
        Settings = new ChochSettings();
        return Settings;
    }

    public bool ReadsZigZag => true;
    public IChartOverlay? ChartOverlay { get; } = null;
    public IConfigView? ConfigView { get; } = new Config.ChochConfigView();
}
