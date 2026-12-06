using Avalonia.Collections;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using CryptoScanner.Core.Core;

using System.Collections.Concurrent;

namespace CryptoScanner.Emulator.ViewModels;

/// <summary>
/// Lightweight log viewer for the emulator. Hooks <see cref="GlobalData.LogToLogTabEvent"/>
/// — the same event the live scanner's LogGridViewModel listens to — so any <c>AddTextToLogTab</c>
/// call anywhere in Core surfaces here.
///
/// This ViewModel ONLY renders lines for the user. Routing those same lines to the NLog files is
/// done by <see cref="GlobalData.AddTextToLogTab"/> itself, before the event is raised. Keeping the
/// on-disk forwarding out of here is what prevents every line from being written to the files twice,
/// and it means file logging keeps working even when this tab's subscription is disabled.
///
/// Timestamp (in-app only): during a run (<see cref="GlobalData.CurrentEmulatorRunId"/> set) lines
/// are stamped with the virtual EmulatorClock — i.e. the replay date the emulator is currently AT —
/// so you can see how far the run has progressed straight from the log. Outside a run the
/// EmulatorClock is uninitialised (reads as a year-0001 time), so we fall back to the real
/// wall-clock there. The NLog files use their own wall-clock layout, same as the scanner.
/// Note 31-10-2026: no longer true, the stamping is commented out in <see cref="OnLog"/>; the tab
/// shows the lines as they come, without a time.
///
/// Older entries are pruned at <see cref="MaxLines"/> to stop the list from growing without bound
/// during long runs. The deliberate simplification vs the scanner version: no DataGrid sort, no
/// timer flush — for the emulator's volume an immediate dispatcher-post is fast enough.
/// Note 05-12-2026: no longer true, a run can write 600k lines; the lines are now buffered and
/// flushed on a timer (see <see cref="Flush"/>).
/// </summary>
public partial class LogTabViewModel : ObservableObject
{
    private const int MaxLines = 5000;

    // How often the buffered lines are moved onto the list (05-12-2026)
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(300);

    [ObservableProperty]
    private AvaloniaList<string> _lines = [];

    // Lines arrive from every worker thread; they are collected here and moved onto the list in one go
    // per FlushInterval. A run like stobb.band 2m writes 600k lines, and posting each one separately to
    // the UI thread (plus a RemoveAt(0) per line once the list is full) cost CPU the run needs (05-12-2026).
    private readonly ConcurrentQueue<string> pending = new();
    private IDisposable? flushTimer;


    public LogTabViewModel()
    {
        GlobalData.LogToLogTabEvent += OnLog;
        Dispatcher.UIThread.Post(() => flushTimer = DispatcherTimer.Run(Flush, FlushInterval, DispatcherPriority.Background));
    }


    /// <summary>
    /// Unsubscribes from the log event for good. Called when the main window that owns this tab
    /// closes, in particular after "Change database": the static event kept the old tab alive and fed
    /// it every line of the new session (31-10-2026).
    /// </summary>
    public void Detach()
    {
        GlobalData.LogToLogTabEvent -= OnLog;
        Dispatcher.UIThread.Post(() =>
        {
            flushTimer?.Dispose();
            flushTimer = null;
        });
    }


    /// <summary>
    /// Moves the buffered lines onto the list on the UI thread and trims it once. Returns true so the
    /// timer keeps running.
    /// </summary>
    private bool Flush()
    {
        if (pending.IsEmpty)
            return true;

        List<string> batch = [];
        while (pending.TryDequeue(out string? line))
            batch.Add(line);

        // Only the newest MaxLines can stay visible anyway
        if (batch.Count > MaxLines)
            batch.RemoveRange(0, batch.Count - MaxLines);

        int overflow = Lines.Count + batch.Count - MaxLines;
        if (overflow > 0)
            Lines.RemoveRange(0, overflow);
        Lines.AddRange(batch);
        return true;
    }


    private void OnLog(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        // NLog file forwarding intentionally lives in EmulatorLogBridge, not here — see the class
        // summary. This handler only feeds the in-app tab.
        // Note 31-10-2026: EmulatorLogBridge no longer exists; GlobalData.AddTextToLogTab writes to
        // NLog itself (see the class summary and App.OnSetupClosed).

        //DateTime stamp = GlobalData.CurrentEmulatorRunId != null
        //    ? GlobalData.Clock.UtcNow   // virtual replay date — shows how far the run has progressed
        //    : DateTime.Now;             // wall-clock when no run is active (EmulatorClock is unset)
        //string stamped = $"{stamp:yyyy-MM-dd HH:mm:ss}  {text.Trim()}";
        string stamped = text.Trim();

        // Marshal to the UI thread because LogToLogTabEvent fires from any worker (REST
        // fetch, TickRunner, etc.). Without the post Avalonia logs binding errors.
        //Dispatcher.UIThread.Post(() =>
        //{
        //    Lines.Add(stamped);
        //    while (Lines.Count > MaxLines)
        //        Lines.RemoveAt(0);
        //});
        // Buffered since 05-12-2026: Flush moves the lines onto the list on the UI thread in batches
        pending.Enqueue(stamped);
    }


    [RelayCommand]
    private void Clear()
    {
        pending.Clear();
        Lines.Clear();
    }
}
