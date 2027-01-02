using Avalonia.Controls;

using CryptoScanner.Core.Model;
using CryptoScanner.ViewModels;

namespace CryptoScanner.Views;

/// <summary>
/// Single entry point for opening the shared <see cref="ChartWindow"/>. Holds the one reusable
/// window instance and the "already open" handling (update the symbol, restore if minimized, bring
/// to front) so both the scanner's CommandShowChart and the emulator's position grid behave
/// identically — and so that logic lives in exactly one place instead of being re-implemented
/// (and drifting) per caller.
/// </summary>
public static class ChartWindowLauncher
{
    private const string DefaultInterval = "15m";

    // The single reused window. Static so a second "open chart" reuses the same window instead of
    // stacking new ones (matches the original CommandShowChart behaviour).
    private static ChartWindow? _chartWindow;

    /// <param name="windowStart">Optional window start. Pass a position's CreateTime when opening from
    /// the emulator so the chart shows that position's lifetime ± a candle margin (a multi-month run has
    /// tens of thousands of candles); null (the scanner) follows the clock / "now".</param>
    /// <param name="windowEnd">Optional window end (the position's CloseTime). Null for a still-open
    /// position → falls back to windowStart.</param>
    /// <param name="emulatorRunId">Optional emulator run. Set (opening from a run's position grid) →
    /// the chart shows only that run's signals/positions; null (the scanner) → only live ones.</param>
    /// <param name="positionNavigator">Optional step to the previous (-1) or next (+1) position of the
    /// list the chart was opened from (the emulator's position grid). Set → the window banner shows
    /// previous/next buttons; null (every other caller) → no buttons.</param>
    /// <param name="signalMarker">Optional signal the chart was opened from: its moment gets a vertical
    /// line. Null (every other caller) → no line.</param>
    public static void Show(string symbolBase, string symbolQuote, string? intervalName,
        DateTime? windowStart = null, DateTime? windowEnd = null, int? emulatorRunId = null,
        Action<int>? positionNavigator = null, ChartSignalMarker? signalMarker = null)
    {
        Navigator = positionNavigator;
        if (_chartWindow == null || !_chartWindow.IsVisible)
        {
            _chartWindow = new ChartWindow
            {
                CanResize = true,
                Title = "Chart form",
                // Not set here any more: an initializer runs after the constructor, so this put the
                // window back in the centre after RestoreWindowState had placed it. The constructor
                // now centres it only when there is no saved position.
                //WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            ApplySymbol(_chartWindow, symbolBase, symbolQuote, intervalName, windowStart, windowEnd, emulatorRunId, signalMarker);
            _chartWindow.Show();
        }
        else
        {
            ApplySymbol(_chartWindow, symbolBase, symbolQuote, intervalName, windowStart, windowEnd, emulatorRunId, signalMarker);

            // Force a refresh even when SelectedBase/Quote/Interval above didn't actually change
            // value (e.g. picking a different position on the same symbol+interval, common when
            // browsing a run's position grid). Those properties only raise PropertyChanged on a
            // real change, so OnSymbolChanged would otherwise never fire and the WindowStart/
            // WindowEnd/WindowEmulatorRunId just set in ApplySymbol would silently never be picked
            // up — leaving the previous position's candles on screen.
            if (_chartWindow.DataContext is ChartWindowViewModel vm)
                vm.RequestRefresh();

            // Restore if minimized, then bring to the front.
            if (_chartWindow.WindowState == WindowState.Minimized)
                _chartWindow.WindowState = WindowState.Normal;
            _chartWindow.Activate();
        }
    }

    // The previous/next step of the list the chart was last opened from; pushed into the view model
    // by ApplySymbol, so a window created after the list was opened gets it too.
    private static Action<int>? Navigator;

    /// <summary>
    /// The list the chart was opened from is closing: take its previous/next buttons away, but only
    /// when the chart still navigates that list (another list may have opened the chart since).
    /// </summary>
    public static void DetachNavigator(Action<int> positionNavigator)
    {
        if (Navigator == null || !Navigator.Equals(positionNavigator))
            return;
        Navigator = null;
        if (_chartWindow?.DataContext is ChartWindowViewModel vm)
            vm.PositionNavigator = null;
    }

    /// <summary>
    /// Follow a row selected in the symbol or signal grid, the way the Photino chart follows
    /// SymbolService.SelectedSymbol: only when the chart is already open, without bringing it to the
    /// front, and on the live chart (no position window). A null interval keeps the interval the
    /// chart is on. Picking the symbol and interval the chart already shows does nothing, so the
    /// grid restoring its selection after a refresh leaves a position window alone. Another signal on
    /// that same symbol and interval only moves the signal line (not while a position window is open).
    /// </summary>
    public static void FollowSelection(string symbolBase, string symbolQuote, string? intervalName,
        ChartSignalMarker? signalMarker = null)
    {
        if (_chartWindow == null || !_chartWindow.IsVisible)
            return;
        if (_chartWindow.DataContext is not ChartWindowViewModel vm)
            return;

        var selector = vm.SymbolSelector;
        string interval = string.IsNullOrEmpty(intervalName)
            ? (string.IsNullOrEmpty(selector.SelectedInterval) ? DefaultInterval : selector.SelectedInterval)
            : intervalName;
        if (selector.SelectedBase == symbolBase && selector.SelectedQuote == symbolQuote
            && selector.SelectedInterval == interval)
        {
            if (signalMarker != null && signalMarker != vm.SignalMarker && vm.WindowStart == null)
            {
                vm.SignalMarker = signalMarker;
                vm.RequestRefresh();
            }
            return;
        }

        Navigator = null;
        ApplySymbol(_chartWindow, symbolBase, symbolQuote, interval, null, null, null, signalMarker);
    }

    private static void ApplySymbol(ChartWindow chartWindow, string symbolBase, string symbolQuote,
        string? intervalName, DateTime? windowStart, DateTime? windowEnd, int? emulatorRunId,
        ChartSignalMarker? signalMarker)
    {
        if (chartWindow.DataContext is ChartWindowViewModel vm)
        {
            // Set the window BEFORE the symbol so the (re)load picks it up straight away.
            vm.WindowStart = windowStart;
            vm.WindowEnd = windowEnd;
            vm.WindowEmulatorRunId = emulatorRunId;
            vm.PositionNavigator = Navigator;
            vm.SignalMarker = signalMarker;
            vm.HideAnnototionCursor();
            vm.SymbolSelector.SelectedBase = symbolBase;
            vm.SymbolSelector.SelectedQuote = symbolQuote;
            vm.SymbolSelector.SelectedInterval = string.IsNullOrEmpty(intervalName) ? DefaultInterval : intervalName;
        }
    }
}
