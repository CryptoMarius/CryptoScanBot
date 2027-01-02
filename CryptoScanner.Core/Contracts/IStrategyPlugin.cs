using CryptoScanner.Core.Settings.Strategy;

namespace CryptoScanner.Core.Contracts;

/// <summary>
/// Contract that every strategy plugin must implement. A single plugin can
/// register one or more sub-strategies (e.g. StoRsi + StoRsi.Multi) that
/// all share the same settings, config view and indicator extension.
/// </summary>
public interface IStrategyPlugin
{
    /// <summary>Plugin name used as the settings key in JSON persistence.</summary>
    string StrategyName { get; }
    string StrategyNameCamelCase { get; }

    /// <summary>
    /// Names this plugin answered to before it was renamed, lower case. Settings files, queue files
    /// and emulator runs written under the old name keep working: everything that looks a strategy
    /// up by name falls back to this list. A plugin that was never renamed leaves it empty.
    /// </summary>
    IReadOnlyList<string> FormerStrategyNames => [];

    /// <summary>One or more sub-strategies this plugin provides.</summary>
    IReadOnlyList<StrategyRegistration> Strategies { get; }

    /// <summary>Base-typed accessor for the plugin's settings (sound, color, entry conditions).
    /// The concrete type is internal to the plugin.</summary>
    SettingsSignalStrategyBase SettingsBase { get; set; }

    /// <summary>Factory for per-hub indicator state. Called once per symbol+interval hub.
    /// Return null when the strategy uses only standard indicators.</summary>
    IIndicatorExtension? CreateIndicatorExtension() => null;

    /// <summary>
    /// Standard indicators this plugin's strategies read from <c>CandleData</c> on top of the base
    /// set every strategy gets (Bollinger/Sma20, Sma50/100/200, Rsi, Macd, Stoch, PSar, Lux).
    /// <para>
    /// Declare Ema, Wma, Atr or SuperTrend here instead of relying on someone remembering to add
    /// them to IntervalIndicatorHub. A registered plugin always gets what it declares, so its
    /// strategies cannot silently read a null because the indicator was never built — which is
    /// exactly what the old <c>#if DEBUG</c> coupling between the hub and the plugin registration
    /// allowed to happen.
    /// </para>
    /// </summary>
    IReadOnlyList<Signal.Indicators.IndicatorKey> RequiredIndicators => [];

    /// <summary>
    /// How many candles the longest window of this plugin's own indicators needs, for a plugin
    /// whose windows follow its settings (the MA Cloud builds an SMA of any configured length). The
    /// indicator hub sizes its cache to at least this, and the warm-up feeds this many candles when
    /// they are in memory. Zero means the standard window of 200 is enough.
    /// </summary>
    int RequiredHistory => 0;

    /// <summary>When true, the engine ensures DLZ zone calculation is active even when
    /// the DLZ strategy itself is not in the signal list. Strategies that check DLZ
    /// zone proximity (e.g. SuperTrendBreakout) should return true.</summary>
    bool RequiresDlzZones => false;

    /// <summary>
    /// True when a strategy of this plugin reads the trend, the change of character or the support and
    /// resistance levels, which all come from the ZigZag. The emulator then replays a run from its start
    /// instead of extending it, when the rules of the ZigZag changed since its state was stored
    /// (Trend.ZigZagIndicator.RuleVersion). The zones are covered by <see cref="RequiresDlzZones"/> and
    /// RequiredZoneKinds, the trend filters in the settings are looked at separately.
    /// </summary>
    bool ReadsZigZag => false;

    /// <summary>Optional chart overlay (band drawing, labels, etc.).</summary>
    IChartOverlay? ChartOverlay => null;

    /// <summary>Optional settings UI tab for the config window.</summary>
    IConfigView? ConfigView => null;

    /// <summary>
    /// Forget whatever the plugin carries in memory from one candle to the next (a running average,
    /// a cache per symbol). The emulator calls it at the start of every run, so a run never depends
    /// on the one before it. A plugin without such state leaves it empty.
    /// </summary>
    void ResetRunState() { }

    /// <summary>
    /// What <see cref="ResetRunState"/> would clear, as text (JSON), for the stored state of an emulator
    /// run: a run that is extended gets it back through <see cref="RestoreRunState"/> instead of starting
    /// empty (12-12-2026). Null when there is nothing.
    /// </summary>
    string? CaptureRunState() => null;

    /// <summary>Put the state of <see cref="CaptureRunState"/> back, after <see cref="ResetRunState"/>.</summary>
    void RestoreRunState(string state) { }
}
