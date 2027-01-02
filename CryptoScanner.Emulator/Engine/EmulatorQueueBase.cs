using CryptoScanner.Core.Core;

using System.Text.Json;
using System.Text.Json.Serialization;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// The base configurations of the queue: files in the Base folder of the Queue folder with the values
/// a whole series shares (start capital, entry amount, slots, trend and barometer conditions, period).
/// A queue entry names one (<see cref="EmulatorQueueEntry.Base"/>) and then only spells out what is
/// different: defaults of the code, then the base, then the entry.
/// <para>
/// Why it exists: an entry that left something out ran on the default of the code without a word. The
/// mac runs 3413-3571 ran with one position per side because no entry said how many slots there were.
/// </para>
/// <para>
/// A base has nothing to do with the settings of the session. Those are for the runs that are started
/// by hand; the queue does not read them for this and never writes them (<see cref="QueueBaseline"/>).
/// </para>
/// <para>
/// A base that is in use is not changed: entries that are still waiting would change with it. A change
/// gets a new file with a new name.
/// </para>
/// </summary>
public static class EmulatorQueueBase
{
    public const string FolderName = "Base";

    /// <summary>Below the Queue folder; the folder queue only looks at files directly in that folder.</summary>
    public static string Folder => Path.Combine(EmulatorQueueFolder.Folder, FolderName);

    // Unlike a queue file an unknown key is an error: a base with a typing error would put every entry
    // that names it on a default nobody asked for
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };


    /// <summary>
    /// Reads the base <paramref name="entry"/> names into <see cref="EmulatorQueueEntry.BaseEntry"/> and
    /// fills the period, base interval, barometer and funding of the entry from it where the entry has
    /// none. Returns why the entry cannot run, or null; an entry without a base is left alone.
    /// </summary>
    public static string? Resolve(EmulatorQueueEntry entry)
    {
        entry.BaseEntry = null;
        if (string.IsNullOrWhiteSpace(entry.Base))
            return null;

        string prefix = $"base configuration \"{entry.Base}\": ";
        if (!string.IsNullOrWhiteSpace(entry.SettingsFromRun) || entry.Extend != null)
            return prefix + "cannot be combined with SettingsFromRun or Extend, which start from the settings of a run";

        EmulatorQueueEntry queueBase;
        try
        {
            queueBase = Load(entry.Base);
        }
        catch (Exception ex)
        {
            return prefix + ex.Message;
        }

        string? reason = Validate(queueBase);
        if (reason != null)
            return prefix + reason;

        // These are read by the queue loop and not from the settings, so they are filled in here. Without
        // a value the run configuration of the session decides, which also serves the runs started by hand.
        if (string.IsNullOrWhiteSpace(entry.BaseInterval))
            entry.BaseInterval = queueBase.BaseInterval;
        entry.FromDate ??= queueBase.FromDate;
        entry.ToDate ??= queueBase.ToDate;
        entry.CalculateBarometer ??= queueBase.CalculateBarometer;
        entry.Funding ??= queueBase.Funding;

        entry.BaseEntry = queueBase;
        return null;
    }


    /// <summary>
    /// The base of this emulator as it is now: the file in the Base folder with the highest number at the
    /// end of its name (a change gets a new file with the next number). Used by "Run again", which has no
    /// entry that names one. Null without a reason when there is no base; null with the reason when it
    /// cannot be used.
    /// </summary>
    public static EmulatorQueueEntry? LoadCurrent(out string? name, out string? reason)
    {
        name = null;
        reason = null;
        if (!Directory.Exists(Folder))
            return null;
        name = Directory.GetFiles(Folder, "*.json")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderByDescending(NumberOf)
            .ThenBy(n => n, StringComparer.Ordinal)
            .FirstOrDefault();
        if (name == null)
            return null;

        try
        {
            EmulatorQueueEntry queueBase = Load(name);
            reason = Validate(queueBase);
            if (reason == null)
                return queueBase;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }
        reason = $"base configuration \"{name}\": {reason}";
        return null;
    }


    /// <summary>The number at the end of a base name ("hlp-12" = 12), 0 when there is none.</summary>
    private static int NumberOf(string name)
    {
        string digits = name[name.TrimEnd("0123456789".ToCharArray()).Length..];
        return int.TryParse(digits, out int number) ? number : 0;
    }


    private static EmulatorQueueEntry Load(string name)
    {
        // A name, not a path: a base always comes from the folder of this emulator
        if (name != Path.GetFileName(name) || name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new InvalidOperationException("this is a path, give only the name of the file without .json");

        string file = Path.Combine(Folder, name + ".json");
        if (!File.Exists(file))
            throw new FileNotFoundException($"{file} does not exist");

        using FileStream stream = File.OpenRead(file);
        return JsonSerializer.Deserialize<EmulatorQueueEntry>(stream, ReadOptions)
            ?? throw new InvalidOperationException("the file is empty");
    }


    /// <summary>
    /// Why this is not a usable base, or null. Everything that is about one single run belongs in the
    /// entry; in a base it would be ignored, so it is refused.
    /// </summary>
    private static string? Validate(EmulatorQueueEntry queueBase)
    {
        List<string> misplaced = [];
        if (!string.IsNullOrWhiteSpace(queueBase.Algorithm))
            misplaced.Add(nameof(queueBase.Algorithm));
        if (!string.IsNullOrWhiteSpace(queueBase.Base))
            misplaced.Add(nameof(queueBase.Base));
        if (!string.IsNullOrWhiteSpace(queueBase.SourceRun))
            misplaced.Add(nameof(queueBase.SourceRun));
        if (queueBase.AcceptedSourceDifferences != null)
            misplaced.Add(nameof(queueBase.AcceptedSourceDifferences));
        if (!string.IsNullOrWhiteSpace(queueBase.SettingsFromRun))
            misplaced.Add(nameof(queueBase.SettingsFromRun));
        if (queueBase.ReplacesRun != null)
            misplaced.Add(nameof(queueBase.ReplacesRun));
        if (queueBase.Extend != null)
            misplaced.Add(nameof(queueBase.Extend));
        if (queueBase.Force)
            misplaced.Add(nameof(queueBase.Force));
        if (misplaced.Count > 0)
            return $"{string.Join(", ", misplaced)} belongs in the queue entry, not in a base";

        return SignalGridExpander.Validate(queueBase);
    }
}
