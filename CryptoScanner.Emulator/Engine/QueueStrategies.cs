using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// The strategies of a queue entry or of a stored run. A run trades as many strategies at the same time
/// as its settings name, per side, just like the scanner; an entry names them in
/// <see cref="EmulatorQueueEntry.Algorithm"/> ("stobb, storsi.multi") or per side in
/// <see cref="EmulatorSideConfig.Strategy"/>.
/// </summary>
public static class QueueStrategies
{
    /// <summary>The names in an Algorithm key, as this build knows them.</summary>
    public static List<string> Names(string? algorithm)
        => Current((algorithm ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));


    /// <summary>The names as this build knows them (a renamed strategy, another casing), each one once.</summary>
    public static List<string> Current(IEnumerable<string>? names)
        => [.. (names ?? []).Select(CurrentName).Distinct(StringComparer.OrdinalIgnoreCase)];


    /// <summary>Every strategy the entry names, for both sides together.</summary>
    public static List<string> All(EmulatorQueueEntry entry)
        => Current([.. Names(entry.Algorithm), .. entry.Long?.Strategy ?? [], .. entry.Short?.Strategy ?? []]);


    /// <summary>The names that are not registered in this build.</summary>
    public static List<string> Unregistered(IEnumerable<string> names)
        => [.. names.Where(name => Find(name) == null)];


    /// <summary>
    /// Why the strategies of a side cannot run, or null. A name that is not registered gives no signal and
    /// no error, so the run would look like a strategy that found nothing.
    /// </summary>
    public static string? ValidateSides(EmulatorQueueEntry entry)
    {
        List<string> unknown = Unregistered(Current([.. entry.Long?.Strategy ?? [], .. entry.Short?.Strategy ?? []]));
        return unknown.Count == 0 ? null : $"not registered in this build: {string.Join(", ", unknown)}";
    }


    /// <summary>
    /// Puts the strategies of the entry in the settings in memory, before the entry itself is applied. An
    /// extension keeps the lists of its run, which may differ per side; the others get every name of
    /// Algorithm on both sides.
    /// </summary>
    public static void Install(EmulatorQueueEntry entry)
    {
        SettingsTextual[] sides =
        [
            GlobalData.Settings.Signal.Long, GlobalData.Settings.Signal.Short,
            GlobalData.Settings.Trading.Long, GlobalData.Settings.Trading.Short,
        ];
        foreach (SettingsTextual side in sides)
            side.Strategy = entry.Extend != null ? Current(side.Strategy) : Names(entry.Algorithm);
    }


    private static string CurrentName(string name)
    {
        string current = PluginManager.CurrentName(name.Trim());
        return Find(current)?.Name ?? current;
    }


    private static AlgorithmDefinition? Find(string name)
        => RegisterAlgorithms.AlgorithmDefinitionList.Values
            .FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
