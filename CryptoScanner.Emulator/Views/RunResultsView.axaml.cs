using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using CryptoScanner.Config.Views;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Services;
using CryptoScanner.Core.Settings;
using CryptoScanner.Emulator;
using CryptoScanner.Emulator.Engine;
using CryptoScanner.Emulator.Services;
using CryptoScanner.Emulator.ViewModels;

using System.ComponentModel;
using System.Diagnostics;

namespace CryptoScanner.Emulator.Views;

public partial class RunResultsView : UserControl
{
    public RunResultsView()
    {
        // TEMP diagnostic: time the actual render of the Results tab.
        // IMPORTANT: this view is constructed once at startup (the TabControl builds it eagerly), NOT
        // when the tab is selected. So a stopwatch started in the constructor would measure the time
        // until the user happens to click the tab — pure idle time, which is exactly what made an
        // earlier log read "17.81s" while the data itself loads in ~8 ms. Instead we start a fresh
        // stopwatch on AttachedToVisualTree (fires when the tab is actually shown) and post at
        // ContextIdle (runs only after the UI thread finishes all layout + render and goes idle); the
        // delta is the true render cost of showing the tab. Remove once confirmed fast.
        AttachedToVisualTree += (_, _) =>
        {
            var renderWatch = Stopwatch.StartNew();
            int rowCount = (DataContext as RunResultsViewModel)?.Runs.Count ?? 0;
            Dispatcher.UIThread.Post(() =>
            {
                GlobalData.AddTextToLogTab(
                    $"Results tab: render settled {renderWatch.Elapsed.TotalSeconds:N2}s after shown " +
                    $"({rowCount} run row(s))");
            }, DispatcherPriority.ContextIdle);
        };

        InitializeComponent();

        // A hover hint per column header, so a percentage says what it divides by.
        Helpers.ColumnHints.Apply(RunsGrid, Helpers.ColumnHints.Results);

        // Which columns are shown, how wide and in what order, as the user left them last time. Read
        // from CryptoScanBot-user.json in the data folder, the same way the scanner does for its
        // grids. Saved again when the column dialog closes and when the window closes.
        // Note 31-10-2026: the file is not in the data folder of the emulator but in the folder of
        // IPlatformService.GetDataDirectory() (the -f folder, or the scanner's standard folder); see
        // the note on GridStateExtensions.
        RestoreGridLayout();

        // Wire the double-click drill-down. Done in code-behind because the handler needs the
        // owner Window (to root the modal positions dialog) and the selected row — both easier
        // here than via an MVVM binding. The owner is resolved at click-time from the visual
        // tree because this control lives inside MainWindow's TabControl, not its own Window.
        RunsGrid.DoubleTapped += OnRunDoubleTapped;

        // Capture the user's sort choice and persist it in the emulator config file.
        RunsGrid.Sorting += OnGridSorting;

        // Restore the column sort indicator from the saved preference once the grid is shown.
        AttachedToVisualTree += (_, _) => RestoreSortIndicator();

        // There is no event for a changed column width or a dragged column, so - like the scanner -
        // the layout is written once more when the window goes.
        AttachedToVisualTree += (_, _) =>
        {
            if (_closingHooked || TopLevel.GetTopLevel(this) is not Window owner)
                return;
            _closingHooked = true;
            owner.Closing += (_, _) => SaveGridLayout();
        };

        // Select the row under the cursor on right-click BEFORE the context menu opens. The
        // DataGrid only updates its selection on a LEFT click, so without this a right-click on a
        // different row would leave SelectedItem pointing at the previously selected run and the
        // Delete action would hit the wrong one. Tunnelling so we see the press before the
        // ContextMenu's own handling consumes it.
        RunsGrid.AddHandler(PointerPressedEvent, OnGridPointerPressed, RoutingStrategies.Tunnel);

        // The Capital tab shows the curve of the selected run
        RunsGrid.SelectionChanged += OnRunsGridSelectionChanged;

        // The * key asks for a run Id and selects that run (09-12-2026)
        HookGoToRunKey(this, () => DataContext is RunResultsViewModel viewModel ? viewModel.SelectRunById : null);

        // The Previous / Next buttons of the Capital tab move the selection of this grid
        DataContextChanged += (_, _) =>
        {
            if (_selectRowViewModel != null)
                _selectRowViewModel.SelectRowRequested -= OnSelectRowRequested;
            _selectRowViewModel = DataContext as RunResultsViewModel;
            if (_selectRowViewModel != null)
                _selectRowViewModel.SelectRowRequested += OnSelectRowRequested;
        };
    }

    // The view model whose SelectRowRequested this view listens to (kept to unsubscribe it again).
    private RunResultsViewModel? _selectRowViewModel;


    private void OnSelectRowRequested(RunRow row)
    {
        RunsGrid.SelectedItem = row;
        if (this.IsAttachedToVisualTree())
            RunsGrid.ScrollIntoView(row, null);
    }


    /// <summary>
    /// Greys out the context-menu items that are refused while the emulator is busy (tagged
    /// DisabledWhileBusy in the XAML), so they do not tempt during a run. Evaluated each time the
    /// menu opens; the refusal inside each handler stays for a run that starts while a dialog is open.
    /// </summary>
    private void OnRunsContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu)
            return;

        bool busy = IsEmulatorBusy();
        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
        {
            if (item.Tag is "DisabledWhileBusy")
                item.IsEnabled = !busy;
        }
    }


    private void OnRunsGridSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (RunsGrid.SelectedItem is RunRow row && DataContext is RunResultsViewModel viewModel)
            viewModel.OnRunSelected(row.Id);
        ShowSelectedRunLabel();
    }


    /// <summary>The label of the selected run in full above the grid, wrapped (12-12-2026).</summary>
    /// <remarks>
    /// Since 13-12-2026 the label sits next to the filter in a box of a fixed height that is always
    /// there, so the grid no longer moves down by a different amount for every label. A label longer
    /// than the box ends in an ellipsis; the tooltip shows it whole.
    /// </remarks>
    private void ShowSelectedRunLabel()
    {
        if (RunsGrid.SelectedItem is RunRow row)
        {
            SelectedRunLabel.Text = string.IsNullOrWhiteSpace(row.Description) ? $"#{row.Id}" : $"#{row.Id}  {row.Description}";
            //SelectedRunLabel.IsVisible = true;
        }
        else
            SelectedRunLabel.Text = "";
            //SelectedRunLabel.IsVisible = false;
        ToolTip.SetTip(SelectedRunLabel, string.IsNullOrEmpty(SelectedRunLabel.Text) ? null : SelectedRunLabel.Text);
    }


    /// <summary>
    /// Captures the column + direction the user just sorted by and persists it in the emulator
    /// config file so the next Refresh (and next app launch) restores the same order.
    /// Uses <see cref="DataGridColumn.SortMemberPath"/> as the stable key (Header text is
    /// localisation-fragile; SortMemberPath maps 1:1 to the RunRow property).
    /// </summary>
    private void OnGridSorting(object? sender, DataGridColumnEventArgs e)
    {
        // A sort that RestoreSortIndicator asked for is not a click of the user. Taking it for one
        // flipped the saved direction every time the grid came back into view (switching to the
        // Capital tab and back detaches and re-attaches it), so the order changed on every return.
        // DataGridColumn.Sort does not sort right away: it posts the sort to the dispatcher, so this
        // event arrives after Sort has returned. A flag set around the call is therefore already
        // cleared here; the column path of the pending restore is kept until the sort has run.
        string? sortPath = e.Column.SortMemberPath;
        if (_restoringSortPath != null && sortPath == _restoringSortPath)
        {
            _restoringSortPath = null;
            return;
        }

        if (string.IsNullOrEmpty(sortPath))
            return;

        var direction = (_currentSortColumn == sortPath && _currentSortDirection == ListSortDirection.Ascending)
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;

        _currentSortColumn = sortPath;
        _currentSortDirection = direction;

        try
        {
            EmulatorRunConfig config = RunConfigFile.Load();
            config.SortColumn = sortPath;
            config.SortDescending = direction == ListSortDirection.Descending;
            RunConfigFile.Save(config);
        }
        catch
        {
            // Non-fatal: losing the sort preference is cosmetic.
        }
    }

    private string? _currentSortColumn;
    private ListSortDirection _currentSortDirection = ListSortDirection.Ascending;
    private string? _restoringSortPath;

    /// <summary>The key the runs grid is stored under in CryptoScanBot-user.json.</summary>
    private const string GridName = "EmulatorRuns";
    private bool _closingHooked;


    private static ApplicationStateService? StateService => GlobalData.GetService<ApplicationStateService>();


    /// <summary>
    /// The duration columns sorted on their text until 31-10-2026; their sort member paths now name
    /// the raw values. A layout or sort saved under the old name is translated through this list.
    /// </summary>
    private static readonly Dictionary<string, string> RenamedSortPaths = new()
    {
        ["Duration"] = "DurationSpan",
        ["AvgDurationText"] = "AvgDurationSec",
        ["MinDurationText"] = "MinDurationSec",
        ["MaxDurationText"] = "MaxDurationSec",
    };


    private void RestoreGridLayout()
    {
        try
        {
            StateService?.RestoreGridLayout(GridName, RunsGrid, RenamedSortPaths);
        }
        catch (Exception ex)
        {
            // Non-fatal: the grid then shows its default layout.
            GlobalData.AddTextToLogTab($"Results grid: restoring the column layout failed — {ex.Message}");
        }
    }


    private void SaveGridLayout()
    {
        try
        {
            StateService?.SaveGridLayout(GridName, RunsGrid);
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"Results grid: saving the column layout failed — {ex.Message}");
        }
    }


    /// <summary>
    /// The column dialog the scanner has as well: a check box per column. The extra columns on the
    /// right (peak capital, return on the start capital, best and worst case) can be brought in
    /// and the ones not needed put away, which is also the way to make the grid fit the window.
    /// </summary>
    private async void OnAdjustColumnsClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var window = new ColumnWindow
        {
            DataContext = new ColumnWindowViewModel(RunsGrid.Columns),
        };
        await window.ShowDialog(owner);

        SaveGridLayout();
    }


    /// <summary>
    /// Programmatically sorts the grid by the persisted column + direction. Uses
    /// <see cref="DataGridColumn.Sort"/> — the same mechanism the scanner's grids use.
    /// Called once when the grid is first shown; subsequent user clicks are handled by the
    /// DataGrid itself (and captured by <see cref="OnGridSorting"/>).
    /// </summary>
    private void RestoreSortIndicator()
    {
        try
        {
            EmulatorRunConfig config = RunConfigFile.Load();
            if (string.IsNullOrEmpty(config.SortColumn))
                return;

            // A sort saved on the old text path of a duration column
            if (RenamedSortPaths.TryGetValue(config.SortColumn, out string? renamed))
                config.SortColumn = renamed;

            _currentSortColumn = config.SortColumn;
            _currentSortDirection = config.SortDescending
                ? ListSortDirection.Descending
                : ListSortDirection.Ascending;

            var column = RunsGrid.Columns.FirstOrDefault(c => c.SortMemberPath == config.SortColumn);
            if (column == null)
                return;

            // The sort itself runs later on the dispatcher (see OnGridSorting), so the marker stays
            // set until then. Cleared again at a lower priority in case the grid did not sort at all,
            // so a later click of the user on that column is never swallowed.
            _restoringSortPath = config.SortColumn;
            column.Sort(_currentSortDirection);
            Dispatcher.UIThread.Post(() => _restoringSortPath = null, DispatcherPriority.Background);
        }
        catch
        {
            // Non-fatal.
        }
    }


    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is RunResultsViewModel viewModel)
            viewModel.Refresh();
    }


    private void OnRunDoubleTapped(object? sender, TappedEventArgs e) => ShowPositionsForSelectedRun();


    private void OnShowPositionsClick(object? sender, RoutedEventArgs e) => ShowPositionsForSelectedRun();


    /// <summary>
    /// Opens the positions window for the currently selected run. Shared by the double-click and by
    /// the "Show positions…" context-menu entry so both do exactly the same thing.
    /// </summary>
    private void ShowPositionsForSelectedRun()
    {
        if (RunsGrid.SelectedItem is not RunRow row)
            return;
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        // Non-modal (Show, not ShowDialog): the chart opened from here renders correctly only when it
        // is NOT spawned from within a modal dialog's nested loop. Non-modal also lets results +
        // positions + chart stay open together.
        new RunPositionsWindow(row).Show(owner);
    }


    private void OnShowSignalsClick(object? sender, RoutedEventArgs e)
    {
        if (RunsGrid.SelectedItem is not RunRow row)
            return;
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        // Reuse the single signals window instead of opening a new one each time.
        RunSignalsWindow.ShowSingle(row, owner);
    }


    private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(RunsGrid).Properties.IsRightButtonPressed)
            return;

        // Walk up from the clicked element to its DataGridRow so we can select the run the user
        // actually right-clicked. A click on empty space below the rows finds no row and leaves
        // the current selection untouched.
        if (e.Source is Visual source && source.FindAncestorOfType<DataGridRow>() is DataGridRow gridRow
            && gridRow.DataContext is RunRow runRow)
        {
            // Keep an existing MULTI-selection if the right-clicked row is part of it, so the context
            // menu acts on all selected runs. Only collapse to this single row when the user
            // right-clicks a row that isn't currently selected (standard list behaviour).
            if (!RunsGrid.SelectedItems.Contains(runRow))
                RunsGrid.SelectedItem = runRow;
        }
    }


    private async void OnShowJsonClick(object? sender, RoutedEventArgs e)
    {
        // Single-row action: only meaningful for one run's JSON at a time.
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;

        if (rows.Count != 1)
        {
            viewModel.Status = "Select a single run to view its JSON.";
            return;
        }

        RunRow row = rows[0];
        string? json = viewModel.GetSettingsJsonForDisplay(row.Id);
        if (string.IsNullOrWhiteSpace(json))
        {
            viewModel.Status = $"Run #{row.Id} has no stored settings JSON.";
            return;
        }

        string label = string.IsNullOrWhiteSpace(row.Description) ? "" : $" — {row.Description}";
        var window = new RunJsonWindow($"Run #{row.Id} settings JSON{label}", json);
        await window.ShowDialog(owner);
    }


    private async void OnEditDescriptionClick(object? sender, RoutedEventArgs e)
    {
        // Single-row action: a label belongs to one run.
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;

        if (rows.Count != 1)
        {
            viewModel.Status = "Select a single run to edit its label.";
            return;
        }

        RunRow row = rows[0];
        // A dedicated, wide, multi-line editor (14-12-2026): PromptTextAsync's single narrow line was
        // awkward for a label that has grown into a small paragraph, as many of them have.
        string? newLabel = await PromptDescriptionAsync(owner, $"Edit description — run #{row.Id}", row.Description);
        if (newLabel is null)   // cancelled / closed
            return;

        viewModel.UpdateDescription(row.Id, newLabel.Trim());
        ShowSelectedRunLabel();
    }


    /// <summary>
    /// A wide, resizable, multi-line text editor - unlike <see cref="PromptTextAsync"/> (one narrow
    /// line), built for editing a label that has grown long. Ctrl+Enter confirms; plain Enter starts a
    /// new line, as it should in a text box that wraps.
    /// </summary>
    private static async Task<string?> PromptDescriptionAsync(Window owner, string title, string initialText)
    {
        string? result = null;

        var textBox = new TextBox
        {
            Text = initialText,
            MinWidth = 640,
            MinHeight = 120,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        var okButton = new Button { Content = "OK", MinWidth = 80, IsDefault = false };
        var cancelButton = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true,
            ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Description (remark) — Ctrl+Enter to confirm:" },
                    textBox,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { okButton, cancelButton },
                    },
                },
            },
        };

        okButton.Click += (_, _) =>
        {
            result = textBox.Text ?? "";
            dialog.Close();
        };
        cancelButton.Click += (_, _) =>
        {
            result = null;
            dialog.Close();
        };
        textBox.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.Control)
            {
                result = textBox.Text ?? "";
                dialog.Close();
            }
        };
        dialog.Opened += (_, _) =>
        {
            textBox.Focus();
            textBox.CaretIndex = textBox.Text?.Length ?? 0;
        };

        await dialog.ShowDialog(owner);
        return result;
    }


    private async void OnShowSettingsGuiClick(object? sender, RoutedEventArgs e)
    {
        // Single-run action: show one run's settings.
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;

        if (rows.Count != 1)
        {
            viewModel.Status = "Select a single run to view its settings.";
            return;
        }

        RunRow row = rows[0];
        SettingsBasic? runSettings = RunResultsViewModel.GetRunSettings(row.Id);
        if (runSettings == null)
        {
            viewModel.Status = $"Run #{row.Id} has no stored settings.";
            return;
        }

        // The dialog reads the run's settings directly — including the plugin tabs, which take their
        // values from its AnalyzerSettings blocks. GlobalData.Settings and the live plugin settings
        // stay untouched, so this also works while a replay is running.
        var window = new ConfigurationWindow(runSettings, readOnly: true)
        {
            Title = $"Settings of run #{row.Id} (view only — changes are NOT saved)",
        };
        await window.ShowDialog<bool>(owner);
        viewModel.Status = $"Viewed settings of run #{row.Id} (no changes saved).";
    }


    private async void OnShowEmulatorConfigClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        string path = RunConfigFile.FilePath;
        if (!System.IO.File.Exists(path))
        {
            if (DataContext is RunResultsViewModel vm)
                vm.Status = $"{RunConfigFile.FileName} not found.";
            return;
        }

        string json = System.IO.File.ReadAllText(path);
        var window = new RunJsonWindow(RunConfigFile.FileName, json);
        await window.ShowDialog(owner);
    }


    private void OnExportSettingsClick(object? sender, RoutedEventArgs e)
    {
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (rows.Count == 0)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;

        // Non-destructive (just writes files), so no confirmation dialog — the ViewModel reports
        // the result via Status.
        viewModel.ExportSettings(rows);
    }


    // "Recalculate stats" was removed on 03-10-2026: the run summary is computed when a run finishes,
    // and of the 1367 runs in Session1 none still had positions without a summary - the button could
    // no longer change anything. The live refresh of the running row calls EmulatorDb.RecalculateRuns
    // itself and is not affected.


    /// <summary>
    /// Runs the selected runs again on their own row (EmulatorRerunQueue.QueueRepeat): the results are
    /// cleared when the run starts, the settings are those of the run with the minimum volume and the
    /// quote coins of the base configuration. First in line, no queue file, and no run is deleted. When
    /// the emulator is idle the runs start right away.
    /// </summary>
    private async void OnRunAgainClick(object? sender, RoutedEventArgs e)
    {
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;
        if (rows.Count == 0)
        {
            viewModel.Status = "Select one or more runs to run again.";
            return;
        }

        bool one = rows.Count == 1;
        string which = one ? $"run #{rows[0].Id}" : $"these {rows.Count} runs";
        string message = $"Run {which} again?\n\n"
            + (one
                ? "The run keeps its number. Its results are cleared when it starts, and it is replayed with its own settings and period. "
                : "The runs keep their numbers. The results of a run are cleared when it starts, and it is replayed with its own settings and period. ")
            + "Only the minimum volume and the quote coins come from the base configuration, when that has them.\n\n"
            + (IsEmulatorBusy()
                ? "First in line, after the run in progress."
                : "Starts right away.");
        if (!await ConfirmAsync(owner, "Run again", message, "Run again"))
            return;

        if (_queueActionBusy)
        {
            viewModel.Status = QueueActionBusyText;
            return;
        }
        EmulatorRerunQueue.RepeatResult result;
        List<int> runIds = [.. rows.Select(r => r.Id)];
        _queueActionBusy = true;
        viewModel.Status = $"Run again: queueing {runIds.Count} run(s)…";
        try
        {
            result = await Task.Run(() => EmulatorRerunQueue.QueueRepeat(runIds));
            await viewModel.ReloadRowsAsync(result.Queued);
        }
        catch (Exception ex)
        {
            viewModel.Status = $"Run again failed: {ex.Message}";
            GlobalData.AddErrorToLogTab($"Run again: could not queue the run(s) — {ex.GetType().Name}: {ex.Message}");
            return;
        }
        finally
        {
            _queueActionBusy = false;
        }

        foreach (string skipped in result.Skipped)
            GlobalData.AddErrorToLogTab($"Run again: {skipped}");
        if (result.Queued.Count == 0)
        {
            viewModel.Status = "Run again: none of the selected runs can be repeated — see the log.";
            return;
        }

        GlobalData.AddTextToLogTab($"Run again: {result.Queued.Count} run(s) queued first ({string.Join(", ", result.Queued.Select(id => "#" + id))})"
            + (result.BaseVolume is double volume ? $", minimum volume {volume:N0} from base configuration {result.BaseName}" : ""));
        viewModel.Status = $"Run again: {result.Queued.Count} run(s) queued first"
            + (result.Skipped.Count > 0 ? $", {result.Skipped.Count} skipped (see the log)" : "");

        // Idle: start them. A queue that is going picks them up by itself.
        if (!IsEmulatorBusy() && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel main
            && main.RunQueuedRowsCommand.CanExecute(null))
            main.RunQueuedRowsCommand.Execute(null);
    }


    /// <summary>
    /// Extends the selected runs to a later end date: a dialog with the end date (by default the one
    /// last confirmed here, else the end of the candles that are in), which runs can be extended and
    /// which not with the reason, and whether it goes last (default) or first in line
    /// (<see cref="EmulatorRerunQueue.QueueExtend"/>). No queue file and no second row: the run's own
    /// row is put on "queued" directly, its own numbers overwritten once it runs again. A run WITH a
    /// stored end-of-run state goes on from there in place; a run WITHOUT one gets a full fresh replay
    /// of its own period to the new date, instead of being refused.
    /// </summary>
    private async void OnExtendClick(object? sender, RoutedEventArgs e)
    {
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;
        if (rows.Count == 0)
        {
            viewModel.Status = "Select one or more runs to extend.";
            return;
        }

        // The date last confirmed here, so repeated extends agree on the same date; only the first
        // time (or after that memory is gone) does it fall back to the end of the candles that are in.
        if (_queueActionBusy)
        {
            viewModel.Status = QueueActionBusyText;
            return;
        }
        DateTime defaultEnd = LastFolderMemory.LoadExtendDefaultDate() ?? await Task.Run(EmulatorRerunQueue.CandlesEnd) ?? DateTime.UtcNow.Date;
        (DateTime ToDate, bool First)? choice = await AskExtendAsync(owner, [.. rows.Select(r => r.Id)], defaultEnd);
        if (choice == null)
            return;
        LastFolderMemory.SaveExtendDefaultDate(choice.Value.ToDate);

        if (_queueActionBusy)
        {
            viewModel.Status = QueueActionBusyText;
            return;
        }
        EmulatorRerunQueue.ExtendResult result;
        List<int> runIds = [.. rows.Select(r => r.Id)];
        _queueActionBusy = true;
        viewModel.Status = $"Extend: queueing {runIds.Count} run(s)…";
        try
        {
            // Off the UI thread, and only the changed rows read again (30-12-2026)
            result = await Task.Run(() => EmulatorRerunQueue.QueueExtend(runIds, choice.Value.ToDate, choice.Value.First));
            await viewModel.ReloadRowsAsync(result.Queued);
        }
        catch (Exception ex)
        {
            viewModel.Status = $"Extend failed: {ex.Message}";
            GlobalData.AddErrorToLogTab($"Extend: could not prepare the run(s) — {ex.GetType().Name}: {ex.Message}");
            return;
        }
        finally
        {
            _queueActionBusy = false;
        }

        foreach (string skipped in result.Skipped)
            GlobalData.AddErrorToLogTab($"Extend: {skipped}");
        if (result.Queued.Count == 0)
        {
            viewModel.Status = "Extend: none of the selected runs can be extended — see the log.";
            return;
        }

        GlobalData.AddTextToLogTab($"Extend: {result.Queued.Count} run(s) to {choice.Value.ToDate:yyyy-MM-dd} queued "
            + $"{(choice.Value.First ? "first" : "last")} ({string.Join(", ", result.Queued.Select(id => "#" + id))})");
        viewModel.Status = $"Extend: {result.Queued.Count} run(s) queued {(choice.Value.First ? "first" : "last")}"
            + (result.Skipped.Count > 0 ? $", {result.Skipped.Count} skipped (see the log)" : "");

        // Idle: start the queue folder. It also drains queued rows first, before it looks at the folder.
        if (!IsEmulatorBusy() && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel main
            && main.RunQueueFolderCommand.CanExecute(null))
            main.RunQueueFolderCommand.Execute(null);
    }


    /// <summary>The end date and the place in the queue for an extension, or null when cancelled.</summary>
    private static async Task<(DateTime ToDate, bool First)?> AskExtendAsync(Window owner, List<int> runIds, DateTime defaultEnd)
    {
        (DateTime, bool)? result = null;

        var dateBox = new TextBox { Text = defaultEnd.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), Width = 120 };
        var lastButton = new RadioButton { Content = "Last in the queue", IsChecked = true, GroupName = "ExtendPlace" };
        var firstButton = new RadioButton { Content = "First in the queue", GroupName = "ExtendPlace" };
        var runsText = new TextBlock { MaxWidth = 520, TextWrapping = TextWrapping.Wrap };
        // One line per run in a list that only lays out the lines in view (30-12-2026), so a thousand runs
        // show as quickly as ten. As one text every line had to be laid out before the dialog appeared.
        var runsList = new ListBox
        {
            Width = 520,
            MaxHeight = 360,
            IsVisible = false,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((line, _) =>
                new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap }),
        };
        runsList.Styles.Add(new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<ListBoxItem>(x))
        {
            Setters =
            {
                new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(8, 1)),
                new Avalonia.Styling.Setter(ListBoxItem.MinHeightProperty, 0d),
            },
        });
        var extendButton = new Button { Content = "Extend", MinWidth = 80 };
        var cancelButton = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };

        DateTime? Parse() => DateTime.TryParseExact(dateBox.Text?.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateTime date) ? date : null;

        // Read once, in the background after the dialog is up (30-12-2026); null until then
        Dictionary<int, EmulatorRerunQueue.ExtendRow>? extendRows = null;

        void Check()
        {
            if (extendRows == null)
            {
                runsText.Text = $"Reading {runIds.Count} run(s)…";
                extendButton.IsEnabled = false;
                return;
            }
            DateTime? date = Parse();
            if (date == null)
            {
                runsText.Text = "Give the end date as yyyy-MM-dd.";
                runsList.IsVisible = false;
                extendButton.IsEnabled = false;
                return;
            }
            List<string> lines = [];
            int can = 0;
            // One connection and one query for the whole selection (28-12-2026): a connection AND a
            // query per run made this lock up the UI for a long time with many runs selected, next to a
            // run that is actively writing to the same database.
            // Since 30-12-2026 no query here at all: the rows were read when the dialog opened.
            Dictionary<int, (string? Reason, bool HasState)> reasons = EmulatorRerunQueue.ExtendReasons(runIds, date.Value, extendRows);
            foreach (int id in runIds)
            {
                (string? reason, bool hasState) = reasons[id];
                if (reason == null)
                    can++;
                lines.Add(reason == null
                    ? hasState ? $"#{id}: can be extended" : $"#{id}: can be extended (no stored state — replayed fresh)"
                    : $"#{id}: cannot — {reason}");
            }
            runsText.Text = $"{can} of {runIds.Count} run(s) can be extended";
            runsList.ItemsSource = lines;
            runsList.IsVisible = true;
            extendButton.IsEnabled = can > 0;
        }
        dateBox.TextChanged += (_, _) => Check();
        Check();

        var dialog = new Window
        {
            Title = "Extend to",
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "A run with a stored end-of-run state goes on from there, up to this date (the date itself is not "
                            + "replayed). A run without one is replayed fresh over its own period, to this date, as a new run next "
                            + "to it. Queued directly - no queue file.",
                        MaxWidth = 520,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children = { new TextBlock { Text = "End date", VerticalAlignment = VerticalAlignment.Center }, dateBox },
                    },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { lastButton, firstButton } },
                    runsText,
                    runsList,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { extendButton, cancelButton },
                    },
                },
            },
        };

        extendButton.Click += (_, _) =>
        {
            if (Parse() is DateTime date)
            {
                result = (date, firstButton.IsChecked == true);
                dialog.Close();
            }
        };
        cancelButton.Click += (_, _) => dialog.Close();

        dialog.Opened += async (_, _) =>
        {
            try
            {
                extendRows = await Task.Run(() =>
                {
                    using var database = new CryptoDatabase();
                    database.Open();
                    return EmulatorRerunQueue.LoadExtendRows(runIds, database);
                });
                Check();
            }
            catch (Exception ex)
            {
                runsText.Text = $"The runs cannot be read: {ex.Message}";
            }
        };

        await dialog.ShowDialog(owner);
        return result;
    }


    /// <summary>
    /// Opens the run-parameters dialog pre-filled with this run's own configuration and settings
    /// (14-12-2026) - tweak and save as a prepared run (draft/hold/queued) with the three new buttons;
    /// OK still starts it right away, overwriting CryptoScanBot-Emulator.json like any other run.
    /// </summary>
    private async void OnConfigureLikeThisClick(object? sender, RoutedEventArgs e)
    {
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;
        if (rows.Count != 1)
        {
            viewModel.Status = "Select a single run to configure like it.";
            return;
        }

        string? reason = EmulatorRerunQueue.LoadRunAsConfig(rows[0].Id, out EmulatorRunConfig? config, out string? settingsJson);
        if (reason != null || config == null)
        {
            viewModel.Status = $"Configure like this: {reason ?? "the stored configuration cannot be read"}";
            return;
        }

        var window = new RunConfigWindow(config, settingsJson, existingRunId: null);
        if (await window.ShowDialog<bool>(owner))
            viewModel.Refresh();
    }


    /// <summary>The selected rows that are still prepared (draft/hold/queued) - the rest is left out, with a status line if any were.</summary>
    private List<RunRow> SelectedPrepared(RunResultsViewModel viewModel)
    {
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        List<RunRow> prepared = [.. rows.Where(r => r.Result != null && EmulatorDb.PendingResults.Contains(r.Result))];
        if (prepared.Count == 0)
            viewModel.Status = "Select one or more prepared runs (draft/hold/queued).";
        else if (prepared.Count < rows.Count)
            viewModel.Status = $"{rows.Count - prepared.Count} of the selected run(s) are not prepared (draft/hold/queued) and were left out.";
        return prepared;
    }


    // True while a hold, release or extend is being written in the background (30-12-2026)
    private bool _queueActionBusy;
    private const string QueueActionBusyText = "The previous hold, release or extend is still being written - try again in a moment.";


    /// <summary>
    /// Gives the rows their new status off the UI thread and then reads only those rows again. Returns
    /// how many changed, or null when it did not happen (the status line says why).
    /// </summary>
    private async Task<int?> SetQueueStatusAsync(RunResultsViewModel viewModel, List<RunRow> rows, string result, bool lastInLine)
    {
        if (_queueActionBusy)
        {
            viewModel.Status = QueueActionBusyText;
            return null;
        }

        List<int> runIds = [.. rows.Select(r => r.Id)];
        _queueActionBusy = true;
        viewModel.Status = $"Putting {runIds.Count} run(s) on \"{result}\"…";
        try
        {
            int changed = await Task.Run(() =>
                EmulatorDb.SetQueueStatuses(runIds, result, lastInLine ? EmulatorDb.NextQueuePriority() : null));
            await viewModel.ReloadRowsAsync(runIds);
            return changed;
        }
        catch (Exception ex)
        {
            viewModel.Status = $"Putting the run(s) on \"{result}\" failed: {ex.Message}";
            GlobalData.AddErrorToLogTab($"Results: putting run(s) on \"{result}\" failed — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            _queueActionBusy = false;
        }
    }


    private async void OnHoldClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RunResultsViewModel viewModel)
            return;
        List<RunRow> rows = SelectedPrepared(viewModel);
        if (rows.Count == 0)
            return;

        if (await SetQueueStatusAsync(viewModel, rows, EmulatorDb.HoldResult, lastInLine: false) is int changed)
            viewModel.Status = $"{changed} run(s) put on hold";
    }


    private async void OnReleaseClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RunResultsViewModel viewModel)
            return;
        List<RunRow> rows = SelectedPrepared(viewModel);
        if (rows.Count == 0)
            return;

        if (await SetQueueStatusAsync(viewModel, rows, EmulatorDb.QueuedResult, lastInLine: true) is not int changed)
            return;
        viewModel.Status = $"{changed} run(s) released - queued, last in line";

        // Idle: start the queue folder, which also drains queued rows first.
        if (!IsEmulatorBusy() && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel main
            && main.RunQueueFolderCommand.CanExecute(null))
            main.RunQueueFolderCommand.Execute(null);
    }


    private void MoveQueued(EmulatorDb.QueueMove move, string verb)
    {
        if (DataContext is not RunResultsViewModel viewModel)
            return;
        List<RunRow> rows = SelectedPrepared(viewModel);
        List<RunRow> queued = [.. rows.Where(r => r.Result == EmulatorDb.QueuedResult)];
        if (queued.Count == 0)
        {
            viewModel.Status = "Select one or more QUEUED runs to reorder - a draft or hold has no place in that list.";
            return;
        }

        EmulatorDb.MoveQueued([.. queued.Select(r => r.Id)], move);
        viewModel.Status = $"{queued.Count} run(s) moved {verb}";
        viewModel.Refresh();
    }

    private void OnMoveTopClick(object? sender, RoutedEventArgs e) => MoveQueued(EmulatorDb.QueueMove.Top, "to the top");
    private void OnMoveUpClick(object? sender, RoutedEventArgs e) => MoveQueued(EmulatorDb.QueueMove.Up, "up");
    private void OnMoveDownClick(object? sender, RoutedEventArgs e) => MoveQueued(EmulatorDb.QueueMove.Down, "down");
    private void OnMoveBottomClick(object? sender, RoutedEventArgs e) => MoveQueued(EmulatorDb.QueueMove.Bottom, "to the bottom");


    private async void OnTakeOverSettingsClick(object? sender, RoutedEventArgs e)
    {
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;

        if (rows.Count != 1)
        {
            viewModel.Status = "Select a single run to take over its settings.";
            return;
        }

        // RunSettingsApplier only refuses while a run is active (CurrentEmulatorRunId). Between two runs
        // of a queue that is null while the queue still goes, and the end of the queue then put part of
        // the old settings back over the new ones (31-10-2026). The main window knows the whole span.
        if (IsEmulatorBusy())
        {
            viewModel.Status = "The emulator is busy (a run or the queue is going) - take over settings once it has stopped.";
            return;
        }

        RunRow row = rows[0];
        string label = string.IsNullOrWhiteSpace(row.Description) ? "" : $" \"{row.Description}\"";
        string message = $"Make the settings of run #{row.Id}{label} the current settings?\n\n"
            + "They are written over the settings file of this data folder and loaded right away. "
            + "Settings the run did not store keep their current value, and the exchange stays as it is. "
            + "The current file is kept as a dated backup next to it.";
        if (!await ConfirmAsync(owner, "Take over settings", message, "Take over"))
            return;

        // A queue may have been started while the confirmation was open
        if (IsEmulatorBusy())
        {
            viewModel.Status = "The emulator is busy (a run or the queue is going) - take over settings once it has stopped.";
            return;
        }

        RunSettingsApplier.Apply(row.Id, out string result);
        viewModel.Status = result;

        // The settings may carry another theme, same as after the settings dialog
        App.ApplyThemeFromSettings();
    }


    private void OnCopyRowsClick(object? sender, RoutedEventArgs e)
    {
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        CopyRowsToClipboard(rows);
    }


    private void OnCopyAllRowsClick(object? sender, RoutedEventArgs e)
    {
        List<RunRow> rows = RunsGrid.ItemsSource?.OfType<RunRow>().ToList() ?? [];
        CopyRowsToClipboard(rows);
    }


    private void OnExportSelectedToExcelClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is RunResultsViewModel viewModel)
            viewModel.ExportToExcel(RunsGrid.SelectedItems.OfType<RunRow>().ToList());
    }


    // All rows the grid shows, so after the label filter and in the order the grid is sorted on
    private void OnExportAllToExcelClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is RunResultsViewModel viewModel)
            viewModel.ExportToExcel(RunsGrid.ItemsSource?.OfType<RunRow>().ToList() ?? []);
    }


    private void CopyRowsToClipboard(List<RunRow> rows)
    {
        if (DataContext is not RunResultsViewModel viewModel)
            return;
        if (rows.Count == 0)
        {
            viewModel.Status = "Nothing selected to copy.";
            return;
        }

        var sb = new System.Text.StringBuilder();

        // Header row — same order and names as the grid columns.
        // Since 31-10-2026 also Cancelled (after Timeout) and Capital use estimated (after RAR %): the
        // "ca." mark of the grid no longer goes along inside the cells.
        sb.AppendLine("Id\tDescription\tPeriod\tStarted\tBuild\tFinished\tDuration\tResult\tSignals\tPositions\tOpen\tWon\tLost\tTimeout\tCancelled\tExpired\tWin%\tProfit\tUnrealized PnL\tTotal PnL\tTotal PnL Long\tTotal PnL Short\tProfit%\tInvested\t" +
            "Peak cap.\tPeak pos\tPeak %\tDrawdown %\tUlcer index\tStart cap.\tEnd cap.\tReturn %\tRecovery factor\tCounts\tMartin ratio\tSQN\tWithout best 10\tExposure %\tRAR %\tCapital use estimated\tLong\tProfit long\tShort\tProfit short\tBest case\tWorst case\tAvg dur.\tMin dur.\tMax dur.");

        // The cells the way the Excel export writes them (31-10-2026): figures as plain numbers on
        // 0..100 with two decimals, no "%" or "ca." in the cell, empty instead of a dash, durations in
        // hours the way Excel reads them ([h]:mm:ss). Before, raw decimals with up to 28 decimals stood
        // next to "5,23%" text, which Excel turned into 0,0523.
        foreach (RunRow r in rows)
        {
            sb.Append(r.Id).Append('\t');
            sb.Append(r.Description).Append('\t');
            sb.Append(r.Period).Append('\t');
            sb.Append(r.StartedLocal).Append('\t');
            sb.Append(r.BuildStampText).Append('\t');
            sb.Append(r.FinishedAt.HasValue ? r.FinishedLocal : "").Append('\t');
            sb.Append(CopyDuration(r.DurationSpan.TotalSeconds)).Append('\t');
            sb.Append(r.Result).Append('\t');
            sb.Append(r.SignalCount).Append('\t');
            sb.Append(r.PositionCount).Append('\t');
            sb.Append(r.PositionsOpen).Append('\t');
            sb.Append(r.PositionsWon).Append('\t');
            sb.Append(r.PositionsLost).Append('\t');
            sb.Append(r.PositionsTimeout).Append('\t');
            sb.Append(r.PositionsCancelled).Append('\t');
            sb.Append(r.PositionsExpired).Append('\t');
            sb.Append(CopyNumber(r.WinPercentage)).Append('\t');
            sb.Append(CopyNumber(r.Profit)).Append('\t');
            sb.Append(CopyNumber(r.UnrealizedPnl)).Append('\t');
            sb.Append(CopyNumber(r.TotalPnl)).Append('\t');
            sb.Append(CopyNumber(r.TotalPnlLong)).Append('\t');
            sb.Append(CopyNumber(r.TotalPnlShort)).Append('\t');
            sb.Append(CopyNumber(r.ProfitPercentage)).Append('\t');
            sb.Append(CopyNumber(r.Invested)).Append('\t');
            sb.Append(CopyNumber(r.PeakInvested)).Append('\t');
            sb.Append(r.PeakPositions).Append('\t');
            sb.Append(CopyNumber(r.PeakProfitPercentage)).Append('\t');
            sb.Append(CopyNumber(r.MaxDrawdownPercentage)).Append('\t');
            sb.Append(CopyNumber(r.UlcerIndex)).Append('\t');
            // Same rule as the grid and the Excel export: end capital and return only with asset management on
            sb.Append(CopyNumber(r.TotalStartCapital)).Append('\t');
            sb.Append(CopyNumber(r.HasCapitalReturn ? r.EndCapital : null)).Append('\t');
            sb.Append(CopyNumber(r.HasCapitalReturn ? r.CapitalReturnPercentage : null)).Append('\t');
            sb.Append(CopyNumber(r.RecoveryFactor)).Append('\t');
            // The greyed-out mark of the grid does not survive a paste, so it goes along as a column.
            sb.Append(r.RecoveryFactorCounts ? "yes" : "no").Append('\t');
            sb.Append(CopyNumber(r.MartinRatio)).Append('\t');
            sb.Append(CopyNumber(r.SystemQualityNumber)).Append('\t');
            sb.Append(CopyNumber(r.ProfitWithoutBestTen)).Append('\t');
            sb.Append(CopyNumber(r.ExposurePercentage)).Append('\t');
            sb.Append(CopyNumber(r.RiskAdjustedReturn)).Append('\t');
            sb.Append(r.CapitalUseEstimated == true ? "yes" : "").Append('\t');
            sb.Append(r.PositionsLong).Append('\t');
            sb.Append(CopyNumber(r.ProfitLong)).Append('\t');
            sb.Append(r.PositionsShort).Append('\t');
            sb.Append(CopyNumber(r.ProfitShort)).Append('\t');
            sb.Append(CopyNumber(r.BestCase)).Append('\t');
            sb.Append(CopyNumber(r.WorstCase)).Append('\t');
            sb.Append(CopyDuration(r.AvgDurationSec)).Append('\t');
            sb.Append(CopyDuration(r.MinDurationSec)).Append('\t');
            sb.AppendLine(CopyDuration(r.MaxDurationSec));
        }

        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            // Fire-and-forget: clipboard SetTextAsync is async but we don't need to await it
            // in a UI event handler — the data is already built, the call just hands it to the OS.
            _ = clipboard.SetTextAsync(sb.ToString());
            viewModel.Status = $"{rows.Count} row(s) copied to clipboard — paste directly into Excel.";
        }
        else
        {
            viewModel.Status = "Clipboard not available.";
        }
    }


    /// <summary>
    /// A figure for the clipboard: two decimals in the culture Excel pastes with, no thousands
    /// separator, and empty when there is no value.
    /// </summary>
    private static string CopyNumber(decimal? value)
        => value.HasValue ? value.Value.ToString("F2", System.Globalization.CultureInfo.CurrentCulture) : "";


    /// <summary>
    /// A duration for the clipboard as hours:minutes:seconds ("26:00:00" for a day and two hours),
    /// which Excel reads as a time like the [h]:mm:ss cells of the export; empty when there is none.
    /// </summary>
    private static string CopyDuration(double? seconds)
    {
        if (seconds == null)
            return "";
        TimeSpan span = TimeSpan.FromSeconds(Math.Round(seconds.Value));
        return $"{(long)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}";
    }


    private async void OnDeleteRunClick(object? sender, RoutedEventArgs e)
    {
        List<RunRow> rows = RunsGrid.SelectedItems.OfType<RunRow>().ToList();
        if (rows.Count == 0)
            return;
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;

        // Refused only when the selection includes the run going right now (31-10-2026, narrowed
        // 14-12-2026): that one's inserts would fail on the foreign key once its row is gone. Every
        // other run, finished or still queued, may be deleted while the emulator is otherwise busy.
        if (GlobalData.CurrentEmulatorRunId is int busyId1 && rows.Any(r => r.Id == busyId1))
        {
            viewModel.Status = RunResultsViewModel.ActiveRunRefusal(busyId1);
            return;
        }

        string message;
        if (rows.Count == 1)
        {
            string label = string.IsNullOrWhiteSpace(rows[0].Description) ? "" : $" \"{rows[0].Description}\"";
            message = $"Delete run #{rows[0].Id}{label} and all of its signals and positions?\n\nThis cannot be undone.";
        }
        else
        {
            message = $"Delete {rows.Count} runs and all of their signals and positions?\n\nThis cannot be undone.";
        }

        bool confirmed = await ConfirmAsync(owner, "Delete runs", message, "Delete");
        if (!confirmed)
            return;

        // A run may have been started while the confirmation was open
        if (GlobalData.CurrentEmulatorRunId is int busyId2 && rows.Any(r => r.Id == busyId2))
        {
            viewModel.Status = RunResultsViewModel.ActiveRunRefusal(busyId2);
            return;
        }

        viewModel.DeleteRuns(rows);
    }


    private async void OnDeleteAllRunsClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (DataContext is not RunResultsViewModel viewModel)
            return;

        int count = viewModel.Runs.Count;
        if (count == 0)
            return;

        // Refused while the emulator is busy, like "Delete run(s)" (31-10-2026)
        if (IsEmulatorBusy())
        {
            viewModel.Status = RunResultsViewModel.RunningRefusal;
            return;
        }

        bool confirmed = await ConfirmAsync(owner, "Delete all runs",
            $"Delete ALL {count} run(s) and all of their signals and positions?\n\n" +
            "This deletes every run in the database, also the ones the label filter hides.\n\nThis cannot be undone.", "Delete");
        if (!confirmed)
            return;

        // A second, deliberate step (04-10-2026): the menu item sits right under "Delete run(s)…", and
        // one wrong click plus one confirmation nearly cost the whole session. Typing the number of
        // runs cannot be done on autopilot the way a second Yes can.
        string? typed = await PromptTextAsync(owner, "Delete all runs - second confirmation",
            $"To really delete all {count} runs, type the number {count} and press OK.", "");
        if (typed?.Trim() != count.ToString(System.Globalization.CultureInfo.InvariantCulture))
            return;

        // A run may have been started while the two confirmations were open
        if (IsEmulatorBusy())
        {
            viewModel.Status = RunResultsViewModel.RunningRefusal;
            return;
        }

        viewModel.DeleteAllRuns();
    }


    /// <summary>
    /// True while the emulator is busy: a run is active, or the main window has work going (a queue
    /// between two runs, the duplicate check, the purge, waiting for the next queue file, fetching
    /// candles). <see cref="GlobalData.CurrentEmulatorRunId"/> alone is null between two runs of a
    /// queue; <see cref="MainWindowViewModel.IsRunning"/> covers the whole span, and this view lives
    /// inside that main window.
    /// </summary>
    private bool IsEmulatorBusy()
    {
        if (GlobalData.CurrentEmulatorRunId != null)
            return true;
        return TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel { IsRunning: true };
    }


    /// <summary>
    /// Hooks the * key on <paramref name="view"/> (09-12-2026): a dialog asks for the Id of a run and
    /// <paramref name="goTo"/> goes there. A * typed into a text box (the filter) stays a *.
    /// </summary>
    internal static void HookGoToRunKey(Control view, Func<Func<int, string?>?> goTo)
    {
        view.AddHandler(TextInputEvent, async (_, e) =>
        {
            if (e.Text != "*" || e.Source is TextBox || goTo() is not { } go || TopLevel.GetTopLevel(view) is not Window owner)
                return;
            e.Handled = true;
            await AskAndGoToRunAsync(owner, go);
        }, RoutingStrategies.Tunnel);
    }


    /// <summary>Asks for a run Id until it is found or the dialog is cancelled.</summary>
    private static async Task AskAndGoToRunAsync(Window owner, Func<int, string?> goTo)
    {
        string prompt = "Id of the run:";
        while (true)
        {
            string? text = await PromptTextAsync(owner, "Go to run", prompt, "");
            if (text == null)
                return;
            text = text.Trim().TrimStart('#');
            if (!int.TryParse(text, out int runId) || runId <= 0)
            {
                prompt = $"'{text}' is not a run Id. Id of the run:";
                continue;
            }
            string? problem = goTo(runId);
            // Hidden by the filter still went to the Capital tab: nothing more to ask
            if (problem == null || problem.Contains("filter"))
                return;
            prompt = $"{problem} Id of the run:";
        }
    }


    /// <summary>
    /// Minimal modal single-line text-input dialog, built in code like <see cref="ConfirmAsync"/> so the
    /// emulator needs no extra dialog dependency. Returns the entered text on OK (Enter), or null when
    /// cancelled / closed / Escape. The box is pre-filled with <paramref name="initialText"/> and selected
    /// so the user can immediately replace or extend it.
    /// </summary>
    private static async Task<string?> PromptTextAsync(Window owner, string title, string prompt, string initialText)
    {
        string? result = null;

        var textBox = new TextBox { Text = initialText, MinWidth = 360, AcceptsReturn = false };
        var okButton = new Button { Content = "OK", MinWidth = 80, IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = prompt },
                    textBox,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { okButton, cancelButton },
                    },
                },
            },
        };

        okButton.Click += (_, _) =>
        {
            result = textBox.Text ?? "";
            dialog.Close();
        };
        cancelButton.Click += (_, _) =>
        {
            result = null;
            dialog.Close();
        };

        // Pressing Enter in the text box confirms (IsDefault button isn't triggered from inside a TextBox).
        textBox.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                result = textBox.Text ?? "";
                dialog.Close();
            }
        };

        // Focus + select-all once shown so typing immediately replaces the current label.
        dialog.Opened += (_, _) =>
        {
            textBox.Focus();
            textBox.SelectAll();
        };

        await dialog.ShowDialog(owner);
        return result;
    }


    /// <summary>
    /// Minimal modal yes/no confirmation built in code so the emulator needs no extra message-box
    /// dependency. Returns true only when the user explicitly confirms; closing the window or
    /// pressing Escape (the Cancel button) returns false.
    /// <para>
    /// <paramref name="confirmText"/> is the text of the confirming button (since 31-10-2026): it was
    /// always "Delete", also when the question was to take over the settings of a run.
    /// </para>
    /// </summary>
    private static async Task<bool> ConfirmAsync(Window owner, string title, string message, string confirmText)
    {
        bool result = false;

        var deleteButton = new Button { Content = confirmText, MinWidth = 80 };
        var cancelButton = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        MaxWidth = 380,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { deleteButton, cancelButton },
                    },
                },
            },
        };

        deleteButton.Click += (_, _) =>
        {
            result = true;
            dialog.Close();
        };
        cancelButton.Click += (_, _) =>
        {
            result = false;
            dialog.Close();
        };

        await dialog.ShowDialog(owner);
        return result;
    }
}
