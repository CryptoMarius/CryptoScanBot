using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Whether the trades of a run depend on the ZigZag (31-12-2026): the trend, the change of character, the
/// dominant levels and the support and resistance levels all come from it. When the rules of the ZigZag
/// change (<see cref="ZigZagIndicator.RuleVersion"/>), a run that uses it cannot go on from a state of the
/// old rules, because the first part of the run would follow other rules than the rest: it is replayed
/// from its start. Every other run just goes on. The trend figures it notes with a position can differ,
/// its trades do not (run 312 of HyperLiquid: 8,699 positions, the same with the old and the new rules).
/// </summary>
internal static class ZigZagUse
{
    /// <summary>
    /// What in the settings in place now (GlobalData.Settings and the plugins) reads the ZigZag, or null
    /// when nothing does. Call it after the settings of the run are installed.
    /// </summary>
    public static string? Reason()
    {
        SettingsBasic settings = GlobalData.Settings;
        (string Name, SettingsTextual Side)[] sides =
        [
            ("Signal.Long", settings.Signal.Long), ("Signal.Short", settings.Signal.Short),
            ("Trading.Long", settings.Trading.Long), ("Trading.Short", settings.Trading.Short),
        ];

        HashSet<string> enabled = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, side) in sides)
        {
            // A side without a strategy does nothing, whatever its filters say
            if (side.Strategy.Count == 0)
                continue;
            enabled.UnionWith(side.Strategy);
            if (side.IntervalTrend.List.Count > 0)
                return $"{name}.IntervalTrend";
            if (side.SymbolTrend.List.Count > 0)
                return $"{name}.SymbolTrend";
            if (side.SymbolTrendSecondary.List.Count > 0)
                return $"{name}.SymbolTrendSecondary";
        }

        if (Conditions(settings.Trading.EntryConditions) is string condition)
            return $"Trading.EntryConditions.{condition}";

        foreach (IStrategyPlugin plugin in PluginManager.LoadedPlugins.Values.Distinct())
        {
            if (!plugin.Strategies.Any(strategy => enabled.Contains(strategy.Name)))
                continue;
            if (plugin.ReadsZigZag)
                return $"strategy {plugin.StrategyName}";
            if (Conditions(plugin.SettingsBase.EntryConditions) is string own)
                return $"{plugin.StrategyName}.EntryConditions.{own}";
        }

        return SignalPrepare.EnabledStrategyReadsDlzZones() ? "the dominant level zones" : null;
    }


    private static string? Conditions(SettingsEntryConditions? conditions)
    {
        if (conditions == null)
            return null;
        if (conditions.CheckTrendPrimaryDirection)
            return nameof(conditions.CheckTrendPrimaryDirection);
        if (conditions.CheckTrendSecondaryDirection)
            return nameof(conditions.CheckTrendSecondaryDirection);
        if (conditions.SkipShortAboveSupport)
            return nameof(conditions.SkipShortAboveSupport);
        return null;
    }
}
