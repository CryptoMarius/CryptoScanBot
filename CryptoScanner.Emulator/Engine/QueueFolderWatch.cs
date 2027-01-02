namespace CryptoScanner.Emulator.Engine;


/// <summary>
/// Remembers at which look into the Queue folder each file was there for the first time, so the log can
/// say how long a file waited before it was picked up. The dates of the file itself cannot tell: a
/// parked file that is released by renaming it keeps both its creation and its last write time.
/// </summary>
public sealed class QueueFolderWatch
{
    /// <summary>How much later than planned a look may come before the log says so.</summary>
    public static readonly TimeSpan LateTolerance = TimeSpan.FromSeconds(10);

    // The look at which the file was first there, and the look before that one (null = there was none)
    private sealed record FirstSeen(DateTime At, DateTime? LookBefore);

    private Dictionary<string, FirstSeen> files = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? lastLook;


    /// <summary>
    /// Takes note of the files that are in the folder now. Also one that is not taken yet, because it is
    /// still being saved or another file goes first. A file that left the folder is forgotten.
    /// </summary>
    public void Look(string folder, DateTime utcNow)
    {
        Directory.CreateDirectory(folder);
        Dictionary<string, FirstSeen> present = new(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.GetFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            present[name] = files.TryGetValue(name, out FirstSeen? seen) ? seen : new FirstSeen(utcNow, lastLook);
        }
        files = present;
        lastLook = utcNow;
    }


    /// <summary>
    /// How long the file waited up to the last look, for the log line that says it starts. It arrived
    /// somewhere between two looks, so it is a shortest and a longest time.
    /// </summary>
    public string WaitedText(string file)
    {
        if (lastLook is not DateTime now || !files.TryGetValue(Path.GetFileName(file), out FirstSeen? seen))
            return "waiting time unknown";
        if (seen.LookBefore is not DateTime before)
            return $"it waited at least {Text(now - seen.At)} (already there at the first look, {seen.At:HH:mm:ss} UTC)";
        return $"it waited between {Text(now - seen.At)} and {Text(now - before)} (not there yet at the look of {before:HH:mm:ss} UTC)";
    }


    /// <summary>
    /// The log text for a look that came more than <see cref="LateTolerance"/> late, or null when it was
    /// in time. <paramref name="timer"/> is when the timer fired, <paramref name="total"/> when the
    /// window went on after it, both since the start of the wait.
    /// </summary>
    public static string? LateLookText(TimeSpan planned, TimeSpan timer, TimeSpan total)
    {
        if (total <= planned + LateTolerance)
            return null;
        return $"this look comes {Text(total)} after the previous one instead of {Text(planned)}: "
            + $"the timer fired after {Text(timer)}, the window went on {Text(total - timer)} later";
    }


    /// <summary>The log text for a look that itself took more than <see cref="LateTolerance"/>, or null.</summary>
    public static string? SlowLookText(TimeSpan duration)
        => duration <= LateTolerance ? null : $"this look took {Text(duration)} (the prepared runs in the database and the files in the folder)";


    private static string Text(TimeSpan time) => $"{(int)time.TotalHours}:{time:mm\\:ss}";
}
