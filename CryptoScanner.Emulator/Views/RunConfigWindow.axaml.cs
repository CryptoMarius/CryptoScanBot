using Avalonia.Controls;
using Avalonia.Interactivity;

using CryptoScanner.Core.Core;
using CryptoScanner.Emulator.Engine;
using CryptoScanner.Emulator.ViewModels;

namespace CryptoScanner.Emulator.Views;

/// <summary>
/// Dialog that replaces the old "Open run.json" button: edits the per-run parameters (label,
/// replay period, symbol selection) and writes them back to CryptoScanBot-Emulator.json on OK. Closes with
/// a bool result (true = saved) so the caller can use <c>ShowDialog&lt;bool&gt;</c>.
/// <para>
/// Since 14-12-2026 it also prepares an EmulatorRun row instead (Save as draft / Hold / Queue), and can
/// be opened pre-filled from an existing run's own configuration ("Configure like this…") or from a
/// draft/hold row being edited further - see the constructor overload below. Those three buttons never
/// touch CryptoScanBot-Emulator.json; only OK does.
/// </para>
/// </summary>
public partial class RunConfigWindow : Window
{
    public RunConfigViewModel ViewModel { get; }

    // Null: a brand new prepared run. Set: this dialog edits that row further (opened on an existing
    // draft/hold row, or via "Configure like this…" starting a NEW row from another run's settings -
    // in that case the caller passes null here and the settings snapshot instead, see below).
    private readonly int? _existingRunId;

    // The settings snapshot to store on Save as draft/Hold/Queue: the run's own stored settings when
    // this dialog was opened from an existing row or "Configure like this…", so the prepared run keeps
    // exactly those settings instead of whatever happens to be live when it is finally saved/queued.
    // Null opens on the CURRENT live settings (QueueSourceCheck.CaptureSettingsJson), same as Start.
    private readonly string? _initialSettingsJson;

    public RunConfigWindow()
    {
        InitializeComponent();

        // A hover hint per column header, like the grids of the Results tab.
        Helpers.ColumnHints.Apply(SymbolsGrid, Helpers.ColumnHints.Symbols);

        ViewModel = new RunConfigViewModel();
        DataContext = ViewModel;
    }


    /// <summary>
    /// Opens pre-filled from <paramref name="initial"/> instead of CryptoScanBot-Emulator.json.
    /// <paramref name="existingRunId"/>: null for a brand new prepared run ("Configure like this…" on
    /// another run, or a draft/hold/queued row that the caller resolved into its initial settings via
    /// EmulatorRerunQueue.LoadRunAsConfig); an Id to keep editing that same row (opened from the Pending
    /// runs context menu). <paramref name="settingsJson"/> is kept and stored as-is on Save as
    /// draft/Hold/Queue - not reapplied to the live session.
    /// </summary>
    public RunConfigWindow(EmulatorRunConfig initial, string? settingsJson, int? existingRunId) : this()
    {
        _existingRunId = existingRunId;
        _initialSettingsJson = settingsJson;

        ViewModel.Label = initial.Label;
        ViewModel.FromDate = initial.FromDate == default ? ViewModel.FromDate : initial.FromDate;
        ViewModel.ToDate = initial.ToDate == default ? ViewModel.ToDate : initial.ToDate;
        if (ViewModel.BaseIntervals.Contains(initial.BaseInterval))
            ViewModel.SelectedBaseInterval = initial.BaseInterval;
        ViewModel.SelectSymbols(initial.Symbols);
    }


    private void OnOk(object? sender, RoutedEventArgs e)
    {
        // Validation lives in the VM; on failure it fills ValidationMessage and we keep the dialog
        // open so the user can fix the input.
        if (!ViewModel.TryBuild(out EmulatorRunConfig config))
            return;

        //RunConfigFile.Save(config);
        // Refused when the file on disk could not be read (31-10-2026): the dialog stays open and
        // says so, instead of saving the placeholder over the real coin list and period.
        if (!RunConfigFile.Save(config))
        {
            ViewModel.ValidationMessage = $"{RunConfigFile.FileName} could not be read, so it was not overwritten (see the log). Repair or remove the file first.";
            return;
        }

        // The asset choice is a scanner setting, not part of the run config
        if (ViewModel.ApplyAssetSettings())
        {
            GlobalData.SaveConfiguration();
            GlobalData.AddTextToLogTab($"Start assets {ViewModel.PaperAssetSummary}, asset management {(ViewModel.UseAssetManagement ? "on" : "off")} - settings saved");
        }
        Close(true);
    }


    private void OnSaveAsDraft(object? sender, RoutedEventArgs e) => SavePrepared(EmulatorDb.DraftResult, null);

    private void OnSaveAsHold(object? sender, RoutedEventArgs e) => SavePrepared(EmulatorDb.HoldResult, null);

    private void OnSaveAsQueued(object? sender, RoutedEventArgs e) =>
        SavePrepared(EmulatorDb.QueuedResult, EmulatorDb.NextQueuePriority());


    /// <summary>
    /// Validates the inputs the same way OK does and writes (or updates) the prepared EmulatorRun row -
    /// never CryptoScanBot-Emulator.json, and nothing is started. The dialog closes with true so the
    /// caller refreshes the Results grid.
    /// </summary>
    private void SavePrepared(string result, int? priority)
    {
        if (!ViewModel.TryBuild(out EmulatorRunConfig config))
            return;

        string settingsJson = _initialSettingsJson ?? QueueSourceCheck.CaptureSettingsJson();
        string configJson = System.Text.Json.JsonSerializer.Serialize(config);
        try
        {
            int id = EmulatorDb.SavePreparedRun(_existingRunId, config.Label, configJson, settingsJson, result, priority);
            GlobalData.AddTextToLogTab($"Run #{id} \"{config.Label}\" saved as {result}");
        }
        catch (Exception ex)
        {
            ViewModel.ValidationMessage = $"Could not save: {ex.Message}";
            return;
        }
        Close(true);
    }


    private async void OnAssets(object? sender, RoutedEventArgs e)
    {
        PaperAssetDefaultsWindow window = new(ViewModel.PaperAssetDefaults);
        if (await window.ShowDialog<bool>(this))
            ViewModel.SetPaperAssetDefaults(window.ViewModel.Result);
    }


    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
