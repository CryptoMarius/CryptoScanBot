using System.Diagnostics;

using CryptoScanner.Core.Core;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// One log line with the wall-clock time of a step around the start and the end of a run
/// ("Timing — finish run: 1.234 ms"). Added 12-12-2026 because the emulator could stand still for
/// about 30 seconds between two runs, and the log did not say on what.
/// </summary>
internal static class StepTiming
{
    internal static void Measure(string what, Action action)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            action();
        }
        finally
        {
            Log(what, start);
        }
    }


    internal static T Measure<T>(string what, Func<T> action)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            return action();
        }
        finally
        {
            Log(what, start);
        }
    }


    internal static async Task<T> MeasureAsync<T>(string what, Func<Task<T>> action)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            return await action();
        }
        finally
        {
            Log(what, start);
        }
    }


    private static void Log(string what, long start) =>
        GlobalData.AddTextToLogTab($"Timing — {what}: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:N0} ms");
}
