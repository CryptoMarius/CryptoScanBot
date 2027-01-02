using CryptoScanner.Core.Core;

using System.Globalization;

namespace CryptoScanner.Emulator.Engine;


/// <summary>
/// The Queue folder next to the data: queue files waiting to run, with Done and Failed underneath
/// for the ones that have been dealt with. The rules that matter live here, away from the view
/// model, so they can be tested against a temporary folder.
/// </summary>
public static class EmulatorQueueFolder
{
    public const string FolderName = "Queue";
    public const string DoneFolderName = "Done";
    public const string FailedFolderName = "Failed";

    /// <summary>How old a file's last write has to be before it is picked up, so one that is still being saved is left alone.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    /// <summary>How long the folder queue waits between two looks into an empty folder.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    public static string Folder => Path.Combine(GlobalData.AppDataFolder, FolderName);
    public static string DoneFolder => Path.Combine(Folder, DoneFolderName);
    public static string FailedFolder => Path.Combine(Folder, FailedFolderName);

    /// <summary>
    /// A queue file whose name ends in this holds strategies that are only registered in a Debug
    /// build (the ones inside #if DEBUG in AnalyzerRegistration). A Release emulator, which is a lot
    /// faster, leaves those files alone instead of failing on them; a Debug emulator runs them.
    /// </summary>
    public const string DebugOnlySuffix = ".debug.json";

    /// <summary>
    /// A queue file whose name starts with this goes before every other file, and is also started
    /// between two entries of a file that is already running: that file waits and goes on with its
    /// next entry afterwards. The character sorts before digits and letters, so the ordinal order of
    /// <see cref="PickNext"/> puts these files first as well. The "Run again" choice of the Results
    /// tab wrote its files with it from 24-11-2026 until 01-01-2027; now a file is only given it by hand.
    /// </summary>
    public const string PriorityPrefix = "!";

    /// <summary>Whether this build runs the debug-only queue files.</summary>
#if DEBUG || EXPERIMENTAL_STRATEGIES
    public static bool RunsDebugOnlyFiles => true;
#else
    public static bool RunsDebugOnlyFiles => false;
#endif


    /// <summary>
    /// The next file to run, or null when there is none. Until 27-12-2026 this was the alphabetically
    /// first .json in the folder (ordinal order, so "01-..." ran before "02-..."); a second, separate
    /// batch of queue files dropped in while an earlier batch was still waiting could then cut into
    /// that earlier batch, purely because its own numbering happened to sort earlier - not because
    /// that was ever intended. Now it is the file that has been waiting in the folder the longest
    /// (<see cref="File.GetCreationTimeUtc(string)"/>, filename as tiebreaker for two written in the
    /// same instant), so the run order always matches the order things were queued in, batch or no
    /// batch, whatever a batch happens to name its files. A priority file (<see cref="PriorityPrefix"/>)
    /// still goes first regardless of either, same as before.
    /// <para>
    /// Only a file whose last write is at least <paramref name="settleTime"/> before
    /// <paramref name="utcNow"/> is picked up, so one that is still being saved is left alone. Files in
    /// <paramref name="skip"/> (full paths) are left out: the loop puts a file there that it is done
    /// with but could not move away.
    /// </para>
    /// </summary>
    public static string? PickNext(string folder, DateTime utcNow, TimeSpan settleTime, IReadOnlySet<string>? skip = null,
        bool? includeDebugOnly = null)
    {
        Directory.CreateDirectory(folder);
        bool debugOnly = includeDebugOnly ?? RunsDebugOnlyFiles;
        return Directory.GetFiles(folder, "*.json", SearchOption.TopDirectoryOnly)
            .Where(f => Path.GetExtension(f).Equals(".json", StringComparison.OrdinalIgnoreCase))
            .Where(f => debugOnly || !f.EndsWith(DebugOnlySuffix, StringComparison.OrdinalIgnoreCase))
            .Where(f => skip == null || !skip.Contains(f))
            .Where(f => File.GetLastWriteTimeUtc(f) <= utcNow - settleTime)
            .OrderByDescending(IsPriority)
            .ThenBy(File.GetCreationTimeUtc)
            .ThenBy(Path.GetFileName, StringComparer.Ordinal)
            .FirstOrDefault();
    }


    /// <summary>
    /// The next priority file (<see cref="PriorityPrefix"/>) under the same rules as
    /// <see cref="PickNext"/>, or null when none is waiting.
    /// </summary>
    public static string? PickNextPriority(string folder, DateTime utcNow, TimeSpan settleTime,
        IReadOnlySet<string>? skip = null, bool? includeDebugOnly = null)
    {
        string? file = PickNext(folder, utcNow, settleTime, skip, includeDebugOnly);
        return file != null && IsPriority(file) ? file : null;
    }


    /// <summary>Whether the file is a priority file (<see cref="PriorityPrefix"/>).</summary>
    public static bool IsPriority(string file)
        => Path.GetFileName(file).StartsWith(PriorityPrefix, StringComparison.Ordinal);


    /// <summary>
    /// Moves a dealt-with file into <paramref name="targetFolder"/> with the time in front of its
    /// name ("20260907-0815 01-current.json"), so the Done folder reads as a log of what ran when
    /// and a file that is dropped in twice does not overwrite its earlier self. Returns the new path.
    /// </summary>
    public static string MoveTo(string file, string targetFolder, DateTime localNow)
    {
        Directory.CreateDirectory(targetFolder);
        string stamp = localNow.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        string name = Path.GetFileName(file);
        string target = Path.Combine(targetFolder, $"{stamp} {name}");
        for (int i = 1; File.Exists(target); i++)
            target = Path.Combine(targetFolder, $"{stamp}-{i} {name}");
        File.Move(file, target);
        return target;
    }
}
