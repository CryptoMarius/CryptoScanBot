using CryptoScanner.Core.Core;

using System.Text.Json.Nodes;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Checks that a queue entry's signal side and trading side agree on at least one interval, before the
/// batch spends hours on it.
/// <para>
/// Why it exists: on 28-12-2026 eight entries in 205-atrrb-controle-op-doorlichting-b42-correctie.json set
/// "Long": {"Intervals": [...]} / "Short": {"Intervals": [...]} to steer the signal side, but never set a
/// matching "TradingOverrides": {"Long.Interval": [...], "Short.Interval": [...]} for the trading side. The
/// trading side then ran on its code default (1m/2m/3m), which atrrb never signals on, so every one of the
/// 100.000+ signals was filtered out at "not trading on this interval" and the run produced zero positions -
/// silently, with no refusal and almost a day of CPU time lost before anyone noticed.
/// </para>
/// </summary>
public static class QueueIntervalCheck
{
    /// <summary>
    /// Applies <paramref name="entry"/> on the defaults exactly as the batch does, and checks that
    /// Signal.Long/Short.Interval and Trading.Long/Short.Interval share at least one interval. Returns why
    /// the entry cannot run, or null when both sides agree (or a side has no interval set on either side,
    /// so there is nothing to compare).
    /// </summary>
    public static string? CheckEntry(EmulatorQueueEntry entry)
    {
        List<SignalGridExpander.Override> overrides = [];
        QueueBaseline.Install();
        string json;
        try
        {
            overrides = QueueEntryApplier.Apply(entry);
            json = QueueSourceCheck.CaptureSettingsJson();
        }
        finally
        {
            SignalGridExpander.Revert(overrides);
            QueueBaseline.Restore();
        }

        List<string> problems = CheckIntervalOverlap(json);
        if (problems.Count == 0)
            return null;
        return string.Join("; ", problems) + ". Set TradingOverrides with \"<Side>.Interval\" to match the signal side, "
            + "or the side never trades";
    }


    /// <summary>
    /// Pure: given a captured settings snapshot, lists the sides whose Signal.Interval and Trading.Interval
    /// share no interval at all. Empty when there is nothing to report (a side with no interval list on
    /// either side is not compared: nothing to overlap).
    /// </summary>
    public static List<string> CheckIntervalOverlap(string settingsJson)
    {
        List<string> problems = [];
        JsonObject root = JsonNode.Parse(settingsJson)!.AsObject();
        JsonObject? signal = root["Signal"] as JsonObject;
        JsonObject? trading = root["Trading"] as JsonObject;

        foreach (string side in new[] { "Long", "Short" })
        {
            List<string>? signalInterval = ReadIntervalList(signal, side);
            List<string>? tradingInterval = ReadIntervalList(trading, side);
            if (signalInterval == null || signalInterval.Count == 0)
                continue;
            if (tradingInterval == null || tradingInterval.Count == 0)
                continue;

            bool overlaps = signalInterval.Any(i => tradingInterval.Contains(i, StringComparer.OrdinalIgnoreCase));
            if (!overlaps)
                problems.Add($"{side}: Signal.{side}.Interval [{string.Join(", ", signalInterval)}] has no overlap "
                    + $"with Trading.{side}.Interval [{string.Join(", ", tradingInterval)}]");
        }
        return problems;
    }


    private static List<string>? ReadIntervalList(JsonObject? parent, string side)
    {
        if (parent?[side] is not JsonObject sideObject)
            return null;
        if (sideObject["Interval"] is not JsonArray array)
            return null;
        return [.. array.Select(n => n?.GetValue<string>()).Where(s => s != null).Select(s => s!)];
    }
}
