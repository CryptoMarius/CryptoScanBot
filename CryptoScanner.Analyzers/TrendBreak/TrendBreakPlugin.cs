using CryptoScanner.Analyzers.TrendBreak.Chart;
using CryptoScanner.Analyzers.TrendBreak.Config;
using CryptoScanner.Analyzers.TrendBreak.Indicators;
using CryptoScanner.Analyzers.TrendBreak.Signal;
using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Analyzers.TrendBreak;

/// <summary>
/// Trend breakout: a close beyond the highest high or lowest low of the previous candles on the side
/// of a long EMA, a stop a multiple of the ATR away, one take profit at a multiple of that risk, and
/// a step filter that wants every new entry beyond the previous one on that side.
/// </summary>
public class TrendBreakPlugin : IStrategyPlugin
{
    public const string StrategyInternal = "TrendBreak";
    public string StrategyName => StrategyInternal.ToLower();
    public string StrategyNameCamelCase => StrategyInternal;

    public IReadOnlyList<StrategyRegistration> Strategies { get; } =
    [
        new(
            StrategyInternal.ToLower(),
            typeof(TrendBreakLong),
            typeof(TrendBreakShort)
        ),
    ];

    public static TrendBreakSettings Settings { get; internal set; } = new();

    public static SettingsSignalStrategyBase CreateSettings()
    {
        Settings = new TrendBreakSettings();
        return Settings;
    }

    public SettingsSignalStrategyBase SettingsBase
    {
        get => Settings;
        set
        {
            if (value is not TrendBreakSettings s)
                throw new NotImplementedException();
            Settings = s;
        }
    }

    public IIndicatorExtension? CreateIndicatorExtension() => new TrendBreakIndicatorExtension();

    public IChartOverlay? ChartOverlay { get; } = new TrendBreakChartOverlay();
    public IConfigView? ConfigView { get; } = new TrendBreakConfigView();
}
