using Avalonia.Controls;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using CryptoScanner.Config.Views;
using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Const;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Messages;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Sounds;
using CryptoScanner.Core.Trader;
using CryptoScanner.Core.Zones;
using CryptoScanner.Emulator.Engine;
using CryptoScanner.Emulator.Views;

using System.Diagnostics;
using System.Globalization;

namespace CryptoScanner.Emulator.ViewModels;

/// <summary>
/// Glue between the placeholder MainWindow and the emulator engine. Holds run state, exposes
/// commands for the three buttons (Configure scanner, Open run.json, Start/Stop), and surfaces
/// progress for the status bar. Deliberately minimal — once the engine is proven we can swap
/// the JSON file for a proper symbols/dates form.
/// </summary>
public partial class MainWindowViewModel : ObservableObject
{
    /// <summary>
    /// Window title, same shape as the live scanner's (AppName + version + exchange). Bound to the
    /// custom title bar's title text and the Window.Title. Built once at construction; the active
    /// exchange is already known by the time the MainWindow is created (bootstrap runs first).
    /// <para>
    /// Since 30-10-2026 it follows the Window title of the settings (see <see cref="BuildTitle"/>)
    /// and is built again when the settings dialog closes with OK.
    /// </para>
    /// </summary>
    [ObservableProperty]
    private string _title = BuildTitle(GlobalData.ActiveExchange?.Name);

    /// <summary>
    /// The exchange chosen in the setup dialog. A run switches the active exchange and the one in
    /// the settings for its own duration, so the title cannot read them later on.
    /// </summary>
    private readonly string? _setupExchangeName = GlobalData.ActiveExchange?.Name;

    /// <summary>
    /// The Window title of the settings, which every emulator keeps in its own data folder, so two
    /// emulators side by side can be told apart in the task bar - {folder} does that without any
    /// typing. Exactly as the scanner does it: nothing is added, the purple icon already tells the
    /// emulator from a live scanner.
    /// </summary>
    internal static string BuildTitle(string? setupExchangeName)
        => GlobalData.FormatTitle(GlobalData.Settings.General.WindowTitle, setupExchangeName);

    [ObservableProperty]
    private string _dataFolder = GlobalData.AppDataFolder;

    [ObservableProperty]
    private string _status = "Idle";

    [ObservableProperty]
    private int _progressValue;

    private string _queueProgress = "";

    public string ProgressLabel
    {
        get
        {
            if (_queueProgress.Length > 0)
                return ProgressValue > 0
                    ? $"[{_queueProgress}] {ProgressValue}%"
                    : $"[{_queueProgress}]";
            return ProgressValue > 0 ? $"{ProgressValue}%" : "";
        }
    }

    partial void OnProgressValueChanged(int value) => OnPropertyChanged(nameof(ProgressLabel));

    [ObservableProperty]
    private bool _isRunning;

    // What Stop or "Stop after this run" asked for, shown next to the buttons until the emulator has
    // really stopped (12-12-2026): Status is overwritten by the progress of the run, so the request
    // was gone from the screen within a second.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStopNotice))]
    private string _stopNotice = "";

    public bool HasStopNotice => StopNotice.Length > 0;

    partial void OnIsRunningChanged(bool value)
    {
        if (!value)
            StopNotice = "";
    }

    /// <summary>
    /// Single LogTab VM lives for the whole MainWindow lifetime so it can keep accumulating
    /// log lines across runs. The Log tab's DataContext is bound to this property.
    /// </summary>
    public LogTabViewModel LogTab { get; } = new();

    /// <summary>
    /// Backs the Results tab next to the Log tab. Lives for the whole MainWindow lifetime and is
    /// re-queried (<see cref="RunResultsViewModel.Refresh"/>) whenever a run finishes, so the grid
    /// reflects the latest EmulatorRun rows without the user reopening anything.
    /// </summary>
    public RunResultsViewModel RunResults { get; } = new();

    /// <summary>
    /// Backs the Capital tab: the capital per day of the last finished run (open point 53). Loaded
    /// once at start and again whenever a run finishes, next to the Results refresh, and for the
    /// run the user selects in the Results grid.
    /// </summary>
    public CapitalCurveViewModel CapitalCurve { get; } = CreateCapitalCurve();

    public MainWindowViewModel()
    {
        RunResults.RunSelected += CapitalCurve.ShowRun;
        // Previous / Next on the Capital tab step through the rows of the Results grid
        CapitalCurve.StepRequested += (runId, step) => RunResults.SelectAdjacentRun(runId, step);
        // The * key on the Capital tab goes to a run by its Id through the Results grid (09-12-2026)
        CapitalCurve.GoToRun = RunResults.SelectRunById;
    }

    private static CapitalCurveViewModel CreateCapitalCurve()
    {
        CapitalCurveViewModel capitalCurve = new();
        capitalCurve.ShowLatest();
        return capitalCurve;
    }


    private CancellationTokenSource? _cts;

    // The pause of the folder queue between two looks into the Queue folder; cancelled by Stop.
    private CancellationTokenSource? _waitCts;

    // When each file was first seen in the Queue folder, for the waiting time in the log. New per start of the queue.
    private QueueFolderWatch _queueWatch = new();

    // Set by Stop, cleared when a batch starts. The token itself cannot answer "did the user stop
    // this?" once a run is over - RunOnceAsync disposes and nulls _cts in its finally - and the
    // queue has to tell a cancelled batch (stop, so drop the rest) from a failed run (log it and
    // carry on with the next entry).
    private bool _stopRequested;

    // Set by "Stop after this run": the run in progress finishes, nothing new starts. Unlike Stop it
    // cancels nothing, so no run ends up cancelled and half measured.
    private bool _stopAfterRun;


    /// <summary>
    /// Re-opens the SetupWindow so the user can pick a different data folder or exchange.
    /// Delegates the heavy lifting (re-bootstrap, window swap) to <see cref="App.SwitchDatabaseAsync"/>.
    /// </summary>
    [RelayCommand]
    private async Task ChangeDatabaseAsync(Window? owner)
    {
        if (owner == null)
            return;
        await App.SwitchDatabaseAsync(owner);
    }


    /// <summary>
    /// Opens the scanner ConfigurationWindow as a modal dialog rooted at this window. The
    /// dialog reads from and writes back to GlobalData.Settings; the settings.json the
    /// emulator just loaded is the one being edited. The dialog itself only updates the
    /// in-memory Settings object — without persisting here every restart would reload the
    /// old file and the user would lose their edits.
    /// </summary>
    [RelayCommand]
    private async Task ConfigureScannerAsync(Window? owner)
    {
        // During a queue entry the settings in memory are the defaults of that entry (QueueBaseline).
        // Editing and saving them would write those defaults over the settings file of the session.
        if (QueueBaseline.IsActive)
        {
            GlobalData.AddTextToLogTab("Settings cannot be edited while a queue entry runs: the settings in memory "
                + "are the defaults of that entry. Open them again after the run.");
            return;
        }

        ConfigurationWindow window = new();

        // ConfigurationViewModel signals OK/Cancel through Window.Close(true|false); capture
        // the bool result so a Cancel doesn't persist whatever the user was poking at when
        // they realised they wanted to abandon. ShowDialog<T> returns T?; null is treated as
        // a cancel (e.g. window closed via the X button).
        bool confirmed = false;
        if (owner != null)
            confirmed = await window.ShowDialog<bool>(owner);
        else
            window.Show();

        if (!confirmed)
        {
            GlobalData.AddTextToLogTab("Settings dialog cancelled — nothing saved.");
            return;
        }

        // Persist what the dialog wrote into GlobalData.* back to settings.json + the other
        // sidecar files (telegram, altrady, weblinks). Same call live App.axaml.cs makes on
        // shutdown — we do it eagerly so the change survives a crash too.
        GlobalData.SaveConfiguration();
        GlobalData.AddTextToLogTab("Settings saved.");

        // The user may have changed the dark/light theme in the dialog; apply it right away so the
        // emulator reflects the new choice without needing a restart.
        App.ApplyThemeFromSettings();

        // And the Window title, which lives on the Exchange tab of the same dialog
        Title = BuildTitle(_setupExchangeName);
    }


    /// <summary>
    /// Fetches the symbol list for the active exchange (REST call, no websocket subscriptions).
    /// Mirrors what ThreadLoadData does at scanner startup; needed before Configure can show
    /// quotes and before TickRunner has any symbols to drive.
    /// </summary>
    /// <summary>
    /// Rewrites the session database without its free pages (VACUUM), from the menu (12-12-2026).
    /// Worth it after deleting many runs; it used to run after every queue file.
    /// </summary>
    [RelayCommand]
    private async Task CompactDatabaseAsync()
    {
        _stopAfterRun = false;
        IsRunning = true;
        try
        {
            Status = "Compacting the database…";
            GlobalData.AddTextToLogTab("Compact database: started");
            var result = await Task.Run(() => StepTiming.Measure("compact database", EmulatorDb.Compact));
            string line = $"Compact database: {result.Before / 1048576.0:N0} MB → {result.After / 1048576.0:N0} MB";
            GlobalData.AddTextToLogTab(line);
            Status = line;
        }
        catch (Exception ex)
        {
            Status = $"Compact database failed: {ex.Message}";
            GlobalData.AddErrorToLogTab($"Compact database: FAILED — {ex.Message}");
        }
        finally
        {
            IsRunning = false;
        }
    }


    [RelayCommand]
    private async Task FetchSymbolsAsync()
    {
        if (GlobalData.ActiveExchange == null)
        {
            Status = "No active exchange — restart and pick one in the Setup dialog.";
            return;
        }

        // "Stop after this run" has no run to wait for here; a press during the fetch must not end
        // the next batch after its first run (31-10-2026).
        _stopAfterRun = false;
        IsRunning = true;
        try
        {
            // The work itself is shared with the console program CryptoScanBot.CandleSync
            await EmulatorCandleSync.FetchSymbolsAsync(text => Status = text);
        }
        catch (Exception ex)
        {
            Status = $"Fetch symbols failed: {ex.Message}";
            GlobalData.AddTextToLogTab($"Fetch symbols: FAILED — {ex.Message}");
        }
        finally
        {
            IsRunning = false;
        }
    }


    /// <summary>
    /// For every coin a run replays (the whole exchange, RunSymbols), fetch the 1m candles needed for
    /// the backtest window from the exchange, then derive all higher intervals locally via
    /// <see cref="CandleTools.BulkCalculateCandles"/>. Only one REST stream per symbol instead of
    /// one per interval, which is the main driver of fetch time on long windows.
    ///
    /// The 1m warmup window is the largest of what the indicators need
    /// (<see cref="IndicatorWarmup.ComputeWarmupMinutes"/>) and what the chart needs
    /// (WindowMarginCandles + WindowCalcWarmupCandles expressed in minutes). Higher intervals are
    /// derived in ascending-duration order — IntervalList is already sorted that way — so a 4h
    /// candle built from 1h finds the 1h list already populated when its turn comes.
    /// </summary>
    [RelayCommand]
    private Task FetchCandlesAsync() => FetchCandlesUntilAsync(null);


    /// <summary>
    /// The same fetch as <see cref="FetchCandlesAsync"/>, but up to the current minute instead of
    /// the run config's ToDate: it adds every candle that appeared since the last fetch. What is
    /// in the candle database already is read from disk and not asked again, so only the new tail
    /// goes to the exchange.
    /// <para>
    /// Run it regularly on an exchange that only serves its newest candles. HyperLiquid hands out
    /// the newest 5000 per interval, 3.5 days of 1m; an update within that span leaves no hole.
    /// </para>
    /// </summary>
    [RelayCommand]
    private Task UpdateCandlesAsync() => FetchCandlesUntilAsync(DateTime.UtcNow);


    /// <summary>
    /// Fetch candles for every symbol of the run config, from its FromDate (plus warmup) up to
    /// <paramref name="until"/>, or up to the run config's ToDate when that is null.
    /// </summary>
    private async Task FetchCandlesUntilAsync(DateTime? until)
    {
        if (GlobalData.ActiveExchange == null)
        {
            Status = "No active exchange — restart and pick one in the Setup dialog.";
            return;
        }

        _stopAfterRun = false;
        IsRunning = true;
        ProgressValue = 0;

        // Same cancellation source the replay run uses, so the Stop button works during a fetch
        // too. Checked at the top of the per-symbol loop: a Stop finishes the symbol in progress
        // (partial candle data for a symbol is useless) and then abandons the rest.
        _cts = new CancellationTokenSource();
        try
        {
            // The work itself is shared with the console program CryptoScanBot.CandleSync
            // The progress bar is the one the replay run uses; the fetch reports from its worker thread
            CandleFetchResult result = await EmulatorCandleSync.FetchCandlesAsync(until, SetStatus, _cts.Token,
                percent => Dispatcher.UIThread.Post(() => ProgressValue = percent));
            if (result.Error != null)
                Status = result.Error;
            else if (!result.Cancelled)
            {
                // Once a month the candle file is rewritten in key order (see CandleDatabase.VacuumIfDue)
                var exchange = GlobalData.ActiveExchange;
                SetStatus($"Fetch candles: completed, vacuum of {exchange.Name}.db when due…");
                string? line = await Task.Run(() => CandleDatabase.VacuumIfDue(exchange, CandleDatabase.VacuumInterval));
                if (line != null)
                {
                    GlobalData.AddTextToLogTab(line);
                    SetStatus(line);
                }
                else
                    SetStatus($"Fetch candles: completed for {result.Total} symbol(s).");
            }
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }


    /// <summary>
    /// Sets the UI-bound <see cref="Status"/> from any thread. Fetch/run work happens on a
    /// background thread (Task.Run) but Status drives a binding, so the assignment is marshalled
    /// to the UI thread. Posting from the UI thread itself is fine — it just queues.
    /// </summary>
    private void SetStatus(string text) => Dispatcher.UIThread.Post(() => Status = text);


    /// <summary>
    /// Opens the run-parameters dialog (label, replay period, symbol selection) instead of making
    /// the user hand-edit CryptoScanBot-Emulator.json. The dialog saves to that same file on OK; we only
    /// surface the result in the log.
    /// </summary>
    [RelayCommand]
    private async Task EditRunConfigAsync(Window? owner)
    {
        var window = new RunConfigWindow();

        bool saved = false;
        if (owner != null)
            saved = await window.ShowDialog<bool>(owner);
        else
            window.Show();

        if (saved)
            GlobalData.AddTextToLogTab("Run parameters saved to CryptoScanBot-Emulator.json.");
    }


    [RelayCommand]
    private async Task StartAsync()
    {
        if (IsRunning)
            return;

        EmulatorRunConfig config;
        try
        {
            config = RunConfigFile.Load();
        }
        catch (Exception ex)
        {
            Status = $"Failed to read run config: {ex.Message}";
            return;
        }

        // ─── ScannerSession.ApplyConfigurationAsync subset ──────────────────────────
        // Bind the exchange the user/settings selected.
        if (!GlobalData.ExchangeListName.TryGetValue(GlobalData.Settings.General.ExchangeName, out var exchange))
        {
            Status = "Run needs an exchange";
            return;
        }

        GlobalData.ActiveExchange = exchange;
        //GlobalData.Settings.General.ExchangeName = config.ExchangeName;

        //GlobalData.ActiveExchange = exchange;
        //GlobalData.Settings.General.ActivateExchangeName = config.ExchangeName;
        // The exchange of the settings is the one the run plays on (that is the lookup above). Until
        // 31-10-2026 the name from the run configuration was written over it here, so a run played
        // on one exchange under the name of another, and a later Configure -> OK saved that name.
        BindRunExchange(exchange, config.ExchangeName);

        _stopAfterRun = false;
        IsRunning = true;
        try
        {
            // force: a run started by hand is an explicit instruction — the duplicate check belongs
            // to the queue, where entries pile up unattended.
            await RunOnceAsync(config, force: true);
            // On the menu since 12-12-2026 (Compact database), see the queue
            //try { EmulatorDb.Vacuum(); }
            //catch { /* best-effort */ }
        }
        finally
        {
            PlayStoppedAfterRunSound();
            _stopAfterRun = false;
            IsRunning = false;
        }
    }


    /// <summary>
    /// Lets the user pick a subset of the registered algorithms (defaults to all selected), then
    /// runs each of them 1-by-1 with the same symbols/period from CryptoScanBot-Emulator.json, each time as a
    /// long+short analyzer/trader run (so a single algorithm's full signal set is exercised on its
    /// own, without competing with the others for slots/capital). Every algorithm gets its own
    /// EmulatorRun row; the row's label is "{algorithm name} {rest of the configured label}" so the
    /// algorithm name is always the run label's first word, per the user's request. Stops the whole
    /// batch (instead of moving to the next algorithm) if the user hits Stop mid-run.
    /// </summary>
    [RelayCommand]
    private async Task RunAllAlgorithmsAsync(Window? owner)
    {
        if (IsRunning)
            return;

        EmulatorRunConfig baseConfig;
        try
        {
            baseConfig = RunConfigFile.Load();
        }
        catch (Exception ex)
        {
            Status = $"Failed to read run config: {ex.Message}";
            return;
        }

        var selectionWindow = new AlgorithmSelectionWindow(baseConfig.SelectedAlgorithms);
        bool confirmed = owner != null
            ? await selectionWindow.ShowDialog<bool>(owner)
            : false;

        if (!confirmed || !selectionWindow.ViewModel.TryGetSelection(out List<string> selectedNames))
            return;

        // Persist the chosen subset so the next dialog restores it (only the selection is updated;
        // symbols/period/label on disk stay untouched).
        baseConfig.SelectedAlgorithms = selectedNames;
        try
        {
            RunConfigFile.Save(baseConfig);
        }
        catch (Exception ex)
        {
            Status = $"Failed to save run config: {ex.Message}";
        }

        var selectedAlgorithms = selectedNames
            .Select(name => RegisterAlgorithms.AlgorithmDefinitionList.Values.First(a => a.Name == name))
            .ToList();

        if (!GlobalData.ExchangeListName.TryGetValue(GlobalData.Settings.General.ExchangeName, out var exchange))
        {
            Status = "Run needs an exchange";
            return;
        }

        GlobalData.ActiveExchange = exchange;
        //GlobalData.Settings.General.ExchangeName = baseConfig.ExchangeName;
        //GlobalData.Settings.General.ActivateExchangeName = baseConfig.ExchangeName;
        BindRunExchange(exchange, baseConfig.ExchangeName);

        // The configured label's first word is replaced per-algorithm below; anything after the
        // first word (extra notes the user typed) is kept and appended to every algorithm's label.
        string[] labelParts = baseConfig.Description.Split(' ', 2, StringSplitOptions.None);
        string labelRest = labelParts.Length > 1 ? labelParts[1] : "";

        // Snapshot the strategy lists the user configured (Configure dialog / settings.json) so the
        // per-algorithm overrides below never leak past this batch. Without the restore the in-memory
        // Settings would keep the LAST algorithm's strategy, which a later plain Start — or a
        // Configure→Save — would then use/persist instead of the user's real selection.
        List<string> savedSignalLongStrategy = GlobalData.Settings.Signal.Long.Strategy;
        List<string> savedSignalShortStrategy = GlobalData.Settings.Signal.Short.Strategy;
        List<string> savedTradingLongStrategy = GlobalData.Settings.Trading.Long.Strategy;
        List<string> savedTradingShortStrategy = GlobalData.Settings.Trading.Short.Strategy;

        // A "Stop after this run" left behind by an earlier batch must not end this one after its
        // first algorithm (31-10-2026); the flag belongs to one batch.
        _stopAfterRun = false;
        IsRunning = true;
        try
        {
            foreach (AlgorithmDefinition algorithm in selectedAlgorithms)
            {
                // Isolate the analyzer and trader to this single algorithm, both sides — so the
                // batch run measures each algorithm on its own, the same way a manual single-algo
                // run would be set up by hand.
                GlobalData.Settings.Signal.Long.Strategy = [algorithm.Name];
                GlobalData.Settings.Signal.Short.Strategy = [algorithm.Name];
                GlobalData.Settings.Trading.Long.Strategy = [algorithm.Name];
                GlobalData.Settings.Trading.Short.Strategy = [algorithm.Name];

                EmulatorRunConfig algoConfig = new()
                {
                    ExchangeName = baseConfig.ExchangeName,
                    FromDate = baseConfig.FromDate,
                    ToDate = baseConfig.ToDate,
                    BaseInterval = baseConfig.BaseInterval,
                    // The run configuration decides these too, like Start and the queue do; until
                    // 31-10-2026 they fell back to the class defaults here, so "Run algorithms…"
                    // measured the barometer where Start did not, and the fingerprints differed.
                    CalculateBarometer = baseConfig.CalculateBarometer,
                    BookFunding = baseConfig.BookFunding,
                    DuplicateCheckDays = baseConfig.DuplicateCheckDays,
                    Description = labelRest.Length > 0 ? $"{algorithm.Name} {labelRest}" : algorithm.Name,
                };

                // force: same reason as the single run above — this batch is started by hand.
                bool completed = await RunOnceAsync(algoConfig, force: true);
                if (!completed)
                    break; // Stop was pressed (or the run failed) — abandon the rest of the batch.
                if (_stopAfterRun)
                    break; // "Stop after this run" — the run is complete, start no new one.
            }
        }
        finally
        {
            // On the menu since 12-12-2026 (Compact database), see the queue
            //try { EmulatorDb.Vacuum(); }
            //catch { /* best-effort */ }

            // Restore the user's configured strategy lists — the per-algorithm overrides were transient.
            GlobalData.Settings.Signal.Long.Strategy = savedSignalLongStrategy;
            GlobalData.Settings.Signal.Short.Strategy = savedSignalShortStrategy;
            GlobalData.Settings.Trading.Long.Strategy = savedTradingLongStrategy;
            GlobalData.Settings.Trading.Short.Strategy = savedTradingShortStrategy;
            PlayStoppedAfterRunSound();
            _stopAfterRun = false;
            IsRunning = false;
        }
    }


    /// <summary>
    /// The exchange a run plays on is the one of the settings (chosen in the Setup dialog), not the
    /// name in the run configuration: that name is only remembered there. When the two differ the
    /// run would otherwise be stored under one name and replayed on another, so it is said out loud.
    /// The trading exchange is forced to the same exchange: the emulator trades on paper, on the
    /// exchange it replays.
    /// </summary>
    private static void BindRunExchange(Core.Model.CryptoExchange exchange, string configExchangeName)
    {
        if (!string.IsNullOrWhiteSpace(configExchangeName)
            && !configExchangeName.Equals(exchange.Name, StringComparison.OrdinalIgnoreCase))
            GlobalData.AddErrorToLogTab(
                $"Run: the run configuration names exchange \"{configExchangeName}\", the settings \"{exchange.Name}\" "
                + "- the run plays on the exchange of the settings; fix the run configuration or pick the other exchange in Setup");
    }




    /// <summary>
    /// Runs queue files from the Queue folder one after the other, and keeps watching the folder
    /// for new ones until Stop is pressed. Each file holds one list of queue entries. The
    /// alphabetically first file goes first, and a finished file moves to Queue\Done with the time
    /// in front of its name; one that cannot be read moves to Queue\Failed.
    /// <para>
    /// This exists because the single-file batch reads its file ONCE, when it starts: whatever was
    /// added to the file during the batch never ran, and the only way to get it in was to stop the
    /// batch and start it again. On a ten-day queue with nobody at the machine that is not an
    /// option. A file dropped into the folder is read the moment it is its turn, so nothing has to
    /// be stopped for it.
    /// </para>
    /// <para>
    /// A file is left alone until its last write is a few seconds old, so one that is still being
    /// saved is not read half-way. A Stop during a file leaves that file in place: started again,
    /// the runs already measured are recognised as duplicates and only the rest is replayed.
    /// </para>
    /// <para>
    /// Since 06-09-2026 this is the only queue there is. The button "Run queue folder" starts it and
    /// the single file CryptoScanBot-Emulator-Queue.json is not read anywhere any more: a queue that
    /// used to live in that file is a file in this folder now. That also makes the Done folder the
    /// record of what ran - every file that was worked through, with the time in front of its name -
    /// so the separate queue archive it used to write is gone with it.
    /// </para>
    /// <para>
    /// A finished file that cannot be moved (something else holds it open) is reported and left out
    /// of this batch, instead of being picked up again and again: the next look into the folder
    /// would otherwise find the same file, replay it as a batch of duplicates and fail the same way.
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task RunQueueFolderAsync()
    {
        if (IsRunning)
            return;

        string folder = EmulatorQueueFolder.Folder;
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(EmulatorQueueFolder.DoneFolder);
        Directory.CreateDirectory(EmulatorQueueFolder.FailedFolder);
        GlobalData.AddTextToLogTab($"Queue folder: watching {folder}");

        _queueWatch = new QueueFolderWatch();

        // Files this batch is done with but could not move away.
        HashSet<string> stuck = new(StringComparer.OrdinalIgnoreCase);

        _stopRequested = false;
        _stopAfterRun = false;
        IsRunning = true;
        try
        {
            while (!_stopRequested && !_stopAfterRun)
            {
                long lookStarted = Stopwatch.GetTimestamp();

                // A row prepared via the GUI (Result "queued") goes before a folder file: releasing one
                // is a one-off the user chose to run now, not a batch left to work through unattended.
                // No file involved - it already carries its own full configuration and settings.
                if (await TryRunNextQueuedRowAsync())
                {
                    if (_stopRequested || _stopAfterRun)
                        return;
                    continue;
                }

                _queueWatch.Look(folder, DateTime.UtcNow);
                string? file = EmulatorQueueFolder.PickNext(folder, DateTime.UtcNow, EmulatorQueueFolder.SettleTime, stuck);
                if (QueueFolderWatch.SlowLookText(Stopwatch.GetElapsedTime(lookStarted)) is string slowLook)
                    GlobalData.AddTextToLogTab($"Queue folder: {slowLook}");
                if (file == null)
                {
                    Status = $"Waiting for a queue file in {folder} — last check {DateTime.Now:HH:mm:ss}";
                    if (!await WaitBeforeNextCheckAsync(EmulatorQueueFolder.PollInterval))
                        break;
                    continue;
                }

                string name = Path.GetFileName(file);

                // Read per file, not once per batch, so a run configuration changed between two
                // files (another period, other coins) applies to the next file.
                EmulatorRunConfig? baseConfig = LoadRunConfigForQueue();
                if (baseConfig == null)
                {
                    GlobalData.AddErrorToLogTab($"Queue folder: cannot start {name} — {Status}");
                    break;
                }

                List<EmulatorQueueEntry> queue;
                try
                {
                    queue = EmulatorQueueFile.LoadFrom(file);
                }
                catch (Exception ex)
                {
                    string? failed = TryMoveQueueFile(file, EmulatorQueueFolder.FailedFolder, stuck);
                    GlobalData.AddErrorToLogTab(
                        $"Queue folder: {name} cannot be read — {ex.GetType().Name}: {ex.Message}"
                        + (failed != null ? $"; moved to {failed}" : ""));
                    continue;
                }

                if (queue.Count == 0)
                {
                    string? done = TryMoveQueueFile(file, EmulatorQueueFolder.DoneFolder, stuck);
                    GlobalData.AddTextToLogTab(
                        $"Queue folder: {name} holds no entries" + (done != null ? $"; moved to {done}" : ""));
                    continue;
                }

                //GlobalData.AddTextToLogTab($"Queue folder: starting {name} with {queue.Count} entries");
                GlobalData.AddTextToLogTab($"Queue folder: starting {name} with {queue.Count} entries; {_queueWatch.WaitedText(file)}");
                // A priority file is started between two entries of an ordinary file, never of another
                // priority file (they simply follow each other in name order).
                bool yieldToPriority = !EmulatorQueueFolder.IsPriority(file);
                bool finished = await RunQueueEntriesAsync(queue, baseConfig, name, file, yieldToPriority, stuck);

                // A file can GROW while its entries are running. The queue is read once when the
                // file is picked up, so entries added after that never ran and travelled to Done
                // along with the file - silently, because nothing compared the number of entries in
                // the file with the number of runs. Measured on 18-09-2026: a file of 22 entries got
                // four more two minutes after the batch had started, the 26 entries reached Done and
                // only 22 of them had a run. So: read it again and run the tail, until it no longer
                // grows. The file only moves away when there is nothing left in it to do.
                int processed = queue.Count;
                while (finished && !_stopRequested)
                {
                    List<EmulatorQueueEntry> reread;
                    try
                    {
                        reread = EmulatorQueueFile.LoadFrom(file);
                    }
                    catch (Exception ex)
                    {
                        GlobalData.AddErrorToLogTab(
                            $"Queue folder: {name} could not be read again to check for added entries — "
                            + $"{ex.GetType().Name}: {ex.Message}; the {processed} entries that ran are in the log");
                        break;
                    }

                    if (reread.Count <= processed)
                        break;

                    List<EmulatorQueueEntry> added = reread.Skip(processed).ToList();
                    GlobalData.AddTextToLogTab(
                        $"Queue folder: {name} grew from {processed} to {reread.Count} entries while it was "
                        + $"running; starting the {added.Count} that were added");
                    finished = await RunQueueEntriesAsync(added, baseConfig, name, file, yieldToPriority, stuck);
                    processed = reread.Count;
                }

                if (_stopRequested)
                {
                    GlobalData.AddTextToLogTab(
                        $"Queue folder: stopped during {name} — the file stays in the folder; started again, "
                        + "the runs already measured are skipped as duplicates");
                    break;
                }

                string? target = TryMoveQueueFile(file,
                    finished ? EmulatorQueueFolder.DoneFolder : EmulatorQueueFolder.FailedFolder, stuck);
                GlobalData.AddTextToLogTab(
                    $"Queue folder: {name} {(finished ? "finished" : "could not run, see the lines above")}"
                    + (target != null ? $"; moved to {target}" : ""));
            }
        }
        finally
        {
            IsRunning = false;
            Status = _stopAfterRun ? "Queue folder stopped after the run in progress." : "Queue folder stopped.";
            GlobalData.AddTextToLogTab(_stopAfterRun ? "Queue folder: stopped after the run in progress" : "Queue folder: stopped watching");
            PlayStoppedAfterRunSound();
            _stopAfterRun = false;
        }
    }


    /// <summary>
    /// Runs the priority files (<see cref="EmulatorQueueFolder.PriorityPrefix"/>) that are waiting in the
    /// Queue folder, between two entries of <paramref name="waitingFile"/>. That file stays where it
    /// is and goes on with its next entry afterwards. A priority file that is done moves to Done (or
    /// Failed) as in the main loop; one that was stopped stays, and is the first file of the next start.
    /// </summary>
    private async Task RunPriorityFilesAsync(EmulatorRunConfig baseConfig, HashSet<string> stuck, string waitingFile)
    {
        while (!_stopRequested && !_stopAfterRun)
        {
            _queueWatch.Look(EmulatorQueueFolder.Folder, DateTime.UtcNow);
            string? file = EmulatorQueueFolder.PickNextPriority(EmulatorQueueFolder.Folder, DateTime.UtcNow,
                EmulatorQueueFolder.SettleTime, stuck);
            if (file == null)
                return;

            string name = Path.GetFileName(file);
            GlobalData.AddTextToLogTab(
                //$"Queue folder: priority file {name} goes first; {waitingFile} waits and continues with its next entry afterwards");
                $"Queue folder: priority file {name} goes first; {waitingFile} waits and continues with its next entry afterwards; "
                + _queueWatch.WaitedText(file));

            List<EmulatorQueueEntry> queue;
            try
            {
                queue = EmulatorQueueFile.LoadFrom(file);
            }
            catch (Exception ex)
            {
                string? failed = TryMoveQueueFile(file, EmulatorQueueFolder.FailedFolder, stuck);
                GlobalData.AddErrorToLogTab(
                    $"Queue folder: {name} cannot be read — {ex.GetType().Name}: {ex.Message}"
                    + (failed != null ? $"; moved to {failed}" : ""));
                continue;
            }

            bool finished = queue.Count == 0 || await RunQueueEntriesAsync(queue, baseConfig, name, file);
            if (_stopRequested)
            {
                GlobalData.AddTextToLogTab($"Queue folder: stopped during priority file {name} — the file stays in the folder");
                return;
            }

            string? target = TryMoveQueueFile(file,
                finished ? EmulatorQueueFolder.DoneFolder : EmulatorQueueFolder.FailedFolder, stuck);
            GlobalData.AddTextToLogTab(
                $"Queue folder: priority file {name} {(finished ? "finished" : "could not run, see the lines above")}"
                + (target != null ? $"; moved to {target}" : "") + $"; going on with {waitingFile}");
        }
    }


    /// <summary>
    /// Moves a dealt-with queue file into <paramref name="targetFolder"/> and returns the new path -
    /// or null when the move failed, in which case the file is added to <paramref name="stuck"/> so
    /// the loop leaves it alone from here on, and the failure is in the error log with its cause.
    /// </summary>
    private static string? TryMoveQueueFile(string file, string targetFolder, HashSet<string> stuck)
    {
        try
        {
            return EmulatorQueueFolder.MoveTo(file, targetFolder, DateTime.Now);
        }
        catch (Exception ex)
        {
            stuck.Add(file);
            GlobalData.AddErrorToLogTab(
                $"Queue folder: {Path.GetFileName(file)} could not be moved to {targetFolder} — "
                + $"{ex.GetType().Name}: {ex.Message}; the file is left where it is and skipped for the rest of this batch");
            return null;
        }
    }


    /// <summary>
    /// The pause between two looks into the Queue folder. Returns false when Stop cut it short.
    /// </summary>
    private async Task<bool> WaitBeforeNextCheckAsync(TimeSpan delay)
    {
        _waitCts = new CancellationTokenSource();
        try
        {
            //await Task.Delay(delay, _waitCts.Token);
            // Measured in two parts: a look that comes late is either a timer that fired late or a
            // window that was too busy to go on after it
            long started = Stopwatch.GetTimestamp();
            TimeSpan timer = await DelayMeasuredAsync(started, delay, _waitCts.Token);
            if (QueueFolderWatch.LateLookText(delay, timer, Stopwatch.GetElapsedTime(started)) is string late)
                GlobalData.AddTextToLogTab($"Queue folder: {late}");
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _waitCts.Dispose();
            _waitCts = null;
        }
    }


    /// <summary>
    /// Waits and returns how long that took since <paramref name="started"/>, read on a thread of the
    /// pool: before the window thread has to be free to go on.
    /// </summary>
    private static async Task<TimeSpan> DelayMeasuredAsync(long started, TimeSpan delay, CancellationToken ct)
    {
        await Task.Delay(delay, ct).ConfigureAwait(false);
        return Stopwatch.GetElapsedTime(started);
    }


    /// <summary>
    /// The run configuration a queue batch starts from, or null with the reason in
    /// <see cref="Status"/> when there is none to start from.
    /// </summary>
    private EmulatorRunConfig? LoadRunConfigForQueue()
    {
        EmulatorRunConfig baseConfig;
        try
        {
            baseConfig = RunConfigFile.Load();
        }
        catch (Exception ex)
        {
            Status = $"Failed to read run config: {ex.Message}";
            return null;
        }

        return baseConfig;
    }


    /// <summary>
    /// Runs one list of queue entries as a batch: validates them, settles which algorithms they are
    /// for, and replays each entry per algorithm. One file of the folder queue at a time. Does not
    /// touch <see cref="IsRunning"/>; the caller keeps it true across files.
    /// </summary>
    /// <param name="source">What the entries came from, for the log and the status line.</param>
    /// <param name="queueFilePath">The file the entries were read from, so an entry that ran with
    /// Force can have that flag turned off in it afterwards; null when there is no file to edit.</param>
    /// <returns>True when the batch ran to its end (failed runs included); false when it could not
    /// start or was stopped.</returns>
    /// <param name="yieldToPriority">True to start the waiting priority files of the Queue folder
    /// between two entries (<see cref="RunPriorityFilesAsync"/>).</param>
    /// <param name="stuck">The files the folder loop could not move away, for the priority files.</param>
    private async Task<bool> RunQueueEntriesAsync(List<EmulatorQueueEntry> queue, EmulatorRunConfig baseConfig,
        string source, string? queueFilePath = null, bool yieldToPriority = false, HashSet<string>? stuck = null)
    {
        // Check EVERY entry before the first run instead of discovering a bad one hours later. An
        // entry that asks for a setting the code no longer has cannot run, and until 03-09-2026 that
        // took the whole process down: entry 26 of 54 asked for the retired EntryWaitForPatterns,
        // the exception left SignalGridExpander.Apply unhandled at 03:45 and the 28 entries behind it
        // never ran. Now the batch says so at the start - when someone is still watching - and runs
        // everything that CAN run.
        HashSet<int> blockedEntries = [];
        // The stored settings of the run an entry starts from (SettingsFromRun), by entry index
        Dictionary<int, string> runSnapshots = [];
        for (int i = 0; i < queue.Count; i++)
        {
            // An extension names only its run and end date; the rest comes from that run (12-12-2026)
            string? extendReason = null;
            if (queue[i].Extend != null)
            {
                try
                {
                    if (EmulatorRerunQueue.ExpandExtend(queue[i], out extendReason) is EmulatorQueueEntry full)
                        queue[i] = full;
                }
                catch (Exception ex)
                {
                    extendReason = $"{ex.GetType().Name}: {ex.Message}";
                }
            }

            //string? reason = SignalGridExpander.Validate(queue[i]);
            string? reason = extendReason != null ? $"extend run {queue[i].Extend}: {extendReason}" : SignalGridExpander.Validate(queue[i]);

            // The base configuration the entry names (30-12-2026), read once here: a base that is changed
            // while the batch runs does not reach the entries that are still waiting
            reason ??= EmulatorQueueBase.Resolve(queue[i]);
            reason ??= QueueQuotes.Validate(queue[i]);
            reason ??= QueueStrategies.ValidateSides(queue[i]);

            if (reason == null && !string.IsNullOrWhiteSpace(queue[i].SettingsFromRun))
            {
                try
                {
                    var (snapshotJson, loadError) = QueueSourceCheck.LoadSourceSettings(queue[i].SettingsFromRun!);
                    if (snapshotJson != null)
                        runSnapshots[i] = snapshotJson;
                    else
                        reason = $"settings from run {queue[i].SettingsFromRun}: {loadError}";
                }
                catch (Exception lx)
                {
                    reason = $"settings from run {queue[i].SettingsFromRun}: {lx.GetType().Name}: {lx.Message}";
                }
            }

            // An entry that repeats an earlier run must produce that run's settings (13-11-2026)
            if (reason == null)
            {
                try
                {
                    reason = QueueSourceCheck.CheckEntry(queue[i]);
                }
                catch (Exception sx)
                {
                    reason = $"source check failed: {sx.GetType().Name}: {sx.Message}";
                }
            }
            if (reason == null)
                continue;

            blockedEntries.Add(i);
            string label = !string.IsNullOrWhiteSpace(queue[i].Description) ? queue[i].Description! : $"queue-{i + 1}";
            GlobalData.AddErrorToLogTab($"Queue: entry {i + 1} \"{label}\" cannot run — {reason}");
        }

        if (blockedEntries.Count == queue.Count)
        {
            Status = $"None of the {queue.Count} queue entries can run — see the log.";
            GlobalData.AddErrorToLogTab($"Queue: all {queue.Count} entries are unusable, nothing started");
            return false;
        }

        if (blockedEntries.Count > 0)
            GlobalData.AddTextToLogTab(
                $"Queue: skipping {blockedEntries.Count} unusable entry(s), running the other "
                + $"{queue.Count - blockedEntries.Count}");

        List<string> bases = [.. queue.Where(e => e.BaseEntry != null).Select(e => e.Base!).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (bases.Count > 0)
            GlobalData.AddTextToLogTab($"Queue: {source} starts from base configuration {string.Join(", ", bases)}");

        // Collect the distinct algorithm names present in the queue so we can skip the
        // selection dialog when every entry already specifies its algorithm.
        var queueAlgorithmNames = queue
            .Where(e => !string.IsNullOrEmpty(e.Algorithm))
            .Select(e => e.Algorithm!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> selectedNames;
        //if (queueAlgorithmNames.Count > 0 && queue.All(e => !string.IsNullOrEmpty(e.Algorithm)))
        // An unusable entry does not count: an extension whose run could not be read has no algorithm
        if (queueAlgorithmNames.Count > 0 && queue.Where((e, i) => !blockedEntries.Contains(i)).All(e => !string.IsNullOrEmpty(e.Algorithm)))
        {
            // Every entry has an Algorithm — no need for the selection dialog, just use the
            // algorithms present in the queue.
            selectedNames = queueAlgorithmNames;
            GlobalData.AddTextToLogTab($"Queue: all entries have Algorithm set, skipping selection dialog ({string.Join(", ", selectedNames)})");
        }
        else
        {
            // The folder queue runs with nobody at the machine, so it cannot ask. An entry there
            // has to say which algorithm it is for. There was a selection dialog here for the batch
            // that read the single queue file; that batch is gone (06-09-2026) and it was the only
            // caller that had a window to show a dialog in.
            Status = $"{source}: every entry needs an \"Algorithm\"";
            GlobalData.AddErrorToLogTab(
                $"Queue: {source} has entries without \"Algorithm\" — give every entry an Algorithm");
            return false;
        }

        // Not written to the run configuration file any more (31-10-2026): SelectedAlgorithms is the
        // tick list of the "Run algorithms…" dialog, and the queue has its own algorithms per entry.
        // Writing them here also put back a copy of the file read when this queue file began, over
        // whatever was saved since (the grid's sort column, for one).
        //baseConfig.SelectedAlgorithms = selectedNames;
        //try
        //{
        //    RunConfigFile.Save(baseConfig);
        //}
        //catch (Exception ex)
        //{
        //    Status = $"Failed to save run config: {ex.Message}";
        //}

        // A name can be several strategies that trade together in one run ("stobb, storsi.multi")
        List<string> selectedAlgorithms = [.. selectedNames
            .Where(name => QueueStrategies.Unregistered(QueueStrategies.Names(name)).Count == 0)];

        // Say which names fell away. An algorithm the build does not register is dropped here, and
        // until 04-09-2026 without a word: the batch of 03-09 asked for twelve, started nine, and the
        // three bbsqueeze/kumosqueeze/supertrendbreakout entries simply never ran. Nothing in the
        // log said so, and the results grid cannot show a run that was never started.
        List<string> unregistered = selectedNames
            .Where(name => !selectedAlgorithms.Contains(name))
            .ToList();
        if (unregistered.Count > 0)
            GlobalData.AddErrorToLogTab(
                $"Queue: {unregistered.Count} algorithm(s) are not registered in this build and their "
                + $"entries will NOT run — {string.Join(", ", unregistered)}");

        if (selectedAlgorithms.Count == 0)
        {
            Status = $"No matching registered algorithms found for: {string.Join(", ", selectedNames)}";
            GlobalData.AddTextToLogTab($"Queue: none of the selected algorithms ({string.Join(", ", selectedNames)}) are registered");
            return false;
        }

        if (!GlobalData.ExchangeListName.TryGetValue(GlobalData.Settings.General.ExchangeName, out var exchange))
        {
            Status = "Run needs an exchange";
            return false;
        }

        GlobalData.ActiveExchange = exchange;
        //GlobalData.Settings.General.ExchangeName = baseConfig.ExchangeName;
        //GlobalData.Settings.General.ActivateExchangeName = baseConfig.ExchangeName;
        BindRunExchange(exchange, baseConfig.ExchangeName);

        List<string> savedSignalLongStrategy = GlobalData.Settings.Signal.Long.Strategy;
        List<string> savedSignalShortStrategy = GlobalData.Settings.Signal.Short.Strategy;
        List<string> savedTradingLongStrategy = GlobalData.Settings.Trading.Long.Strategy;
        List<string> savedTradingShortStrategy = GlobalData.Settings.Trading.Short.Strategy;
        decimal savedStopLossPercentage = GlobalData.Settings.Trading.StopLossPercentage;
        //decimal savedStopLossLimitPercentage = GlobalData.Settings.Trading.StopLossLimitPercentage;
        List<CryptoTpEntry> savedTpList = GlobalData.Settings.Trading.TpList;
        List<CryptoDcaEntry> savedDcaList = GlobalData.Settings.Trading.DcaList;
        List<string> savedSignalLongInterval = GlobalData.Settings.Signal.Long.Interval;
        List<string> savedSignalShortInterval = GlobalData.Settings.Signal.Short.Interval;
        List<string> savedSignalLongIntervalTrend = GlobalData.Settings.Signal.Long.IntervalTrend.List;
        List<string> savedSignalShortIntervalTrend = GlobalData.Settings.Signal.Short.IntervalTrend.List;
        // Restored with the list: a queue entry with TrendIntervalsInverted left it on for every
        // later entry of the batch (Session2 runs 67-98, 12/13-10-2026, harmless there only
        // because their interval list was empty).
        bool savedSignalLongIntervalTrendInverted = GlobalData.Settings.Signal.Long.IntervalTrend.Inverted;
        bool savedSignalShortIntervalTrendInverted = GlobalData.Settings.Signal.Short.IntervalTrend.Inverted;
        Dictionary<string, (decimal, decimal)> savedSignalLongBarometer = GlobalData.Settings.Signal.Long.Barometer.List;
        bool savedSignalLongBarometerConsensus = GlobalData.Settings.Signal.Long.Barometer.ConsensusActive;
        int savedSignalLongBarometerMinConsensus = GlobalData.Settings.Signal.Long.Barometer.MinConsensus;
        Dictionary<string, (decimal, decimal)> savedSignalShortBarometer = GlobalData.Settings.Signal.Short.Barometer.List;
        bool savedSignalShortBarometerConsensus = GlobalData.Settings.Signal.Short.Barometer.ConsensusActive;
        int savedSignalShortBarometerMinConsensus = GlobalData.Settings.Signal.Short.Barometer.MinConsensus;
        bool savedSignalLongBreadthActive = GlobalData.Settings.Signal.Long.Barometer.BreadthActive;
        decimal savedSignalLongBreadthMinimum = GlobalData.Settings.Signal.Long.Barometer.BreadthMinimum;
        decimal savedSignalLongBreadthMaximum = GlobalData.Settings.Signal.Long.Barometer.BreadthMaximum;
        bool savedSignalShortBreadthActive = GlobalData.Settings.Signal.Short.Barometer.BreadthActive;
        decimal savedSignalShortBreadthMinimum = GlobalData.Settings.Signal.Short.Barometer.BreadthMinimum;
        decimal savedSignalShortBreadthMaximum = GlobalData.Settings.Signal.Short.Barometer.BreadthMaximum;
        List<(decimal, decimal)> savedSignalLongSymbolTrend = GlobalData.Settings.Signal.Long.SymbolTrend.List;
        List<(decimal, decimal)> savedSignalShortSymbolTrend = GlobalData.Settings.Signal.Short.SymbolTrend.List;
        List<(decimal, decimal)> savedSignalLongSymbolTrendSecondary = GlobalData.Settings.Signal.Long.SymbolTrendSecondary.List;
        List<(decimal, decimal)> savedSignalShortSymbolTrendSecondary = GlobalData.Settings.Signal.Short.SymbolTrendSecondary.List;
        SettingsTextualMarketRsi savedSignalLongMarketRsi = GlobalData.Settings.Signal.Long.MarketRsi;
        SettingsTextualMarketRsi savedSignalShortMarketRsi = GlobalData.Settings.Signal.Short.MarketRsi;
        SettingsTextualMarketState savedSignalLongMarketState = GlobalData.Settings.Signal.Long.MarketState;
        SettingsTextualMarketState savedSignalShortMarketState = GlobalData.Settings.Signal.Short.MarketState;
        SettingsTextualMarketExit savedTradingLongMarketExit = GlobalData.Settings.Trading.Long.MarketExit;
        SettingsTextualMarketExit savedTradingShortMarketExit = GlobalData.Settings.Trading.Short.MarketExit;
        SettingsTextualEntryLimit savedTradingLongEntryLimit = GlobalData.Settings.Trading.Long.EntryLimit;
        SettingsTextualEntryLimit savedTradingShortEntryLimit = GlobalData.Settings.Trading.Short.EntryLimit;
        SettingsTextualBtcMove savedSignalLongBtcMove = GlobalData.Settings.Signal.Long.BtcMove;
        SettingsTextualBtcMove savedSignalShortBtcMove = GlobalData.Settings.Signal.Short.BtcMove;
        SettingsTextualWeekdays savedSignalLongWeekdays = GlobalData.Settings.Signal.Long.Weekdays;
        SettingsTextualWeekdays savedSignalShortWeekdays = GlobalData.Settings.Signal.Short.Weekdays;
        SettingsTextualMarketRsiCross savedSignalLongMarketRsiCross = GlobalData.Settings.Signal.Long.MarketRsiCross;
        SettingsTextualMarketRsiCross savedSignalShortMarketRsiCross = GlobalData.Settings.Signal.Short.MarketRsiCross;
        SettingsTextualHigherInterval savedSignalLongHigherInterval = GlobalData.Settings.Signal.Long.HigherInterval;
        SettingsTextualHigherInterval savedSignalShortHigherInterval = GlobalData.Settings.Signal.Short.HigherInterval;

        int totalRuns = selectedAlgorithms.Sum(a =>
            queue.Where((e, i) => !blockedEntries.Contains(i))
                 .Count(e => string.IsNullOrEmpty(e.Algorithm) || e.Algorithm.Equals(a, StringComparison.OrdinalIgnoreCase)));
        int runIndex = 0;
        int failedRuns = 0;

        GlobalData.AddTextToLogTab($"Queue: starting {totalRuns} runs across {selectedAlgorithms.Count} algorithm(s)");

        try
        {
            foreach (string algorithm in selectedAlgorithms)
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    EmulatorQueueEntry entry = queue[i];

                    // "Stop after this run": the previous run is complete, so this is where the batch
                    // ends, the same way a Stop between two runs would.
                    if (_stopAfterRun)
                        _stopRequested = true;

                    // A Stop during the last run no longer reaches the return below, now that a run
                    // which did not complete only ends the batch when it was actually stopped.
                    if (_stopRequested)
                        return false;

                    // Reported by name before the batch started; nothing to add here.
                    if (blockedEntries.Contains(i))
                        continue;

                    if (!string.IsNullOrEmpty(entry.Algorithm)
                        && !entry.Algorithm.Equals(algorithm, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // A priority file that was put in the folder meanwhile goes first; this file
                    // waits and goes on with this entry afterwards.
                    if (yieldToPriority && queueFilePath != null)
                    {
                        // The runs queued in the Results tab go before a file, here as in the main loop
                        // (01-01-2027); without this "Run again" waited for the whole file
                        while (!_stopRequested && !_stopAfterRun && await TryRunNextQueuedRowAsync())
                        {
                        }
                        GlobalData.ActiveExchange = exchange;
                        if (_stopRequested || _stopAfterRun)
                            return false;

                        await RunPriorityFilesAsync(baseConfig, stuck ?? [], Path.GetFileName(queueFilePath));
                        if (_stopRequested || _stopAfterRun)
                            return false;
                    }

                    runIndex++;

                    // Reset all side filters to saved values (clean slate per entry)
                    // Since 09-11-2026 the clean slate is the defaults from the code, not the settings of the
                    // session: whatever the entry does not spell out is the same for every run, whatever the
                    // settings file holds at the moment (see QueueBaseline). Put back in the finally below.
                    // An entry with SettingsFromRun starts from the settings stored on that run instead
                    try
                    {
                        QueueBaseline.Install(runSnapshots.GetValueOrDefault(i));
                    }
                    catch (Exception bx)
                    {
                        QueueBaseline.Restore();
                        failedRuns++;
                        GlobalData.AddErrorToLogTab(
                            $"Queue: entry {i + 1} \"{entry.Description}\" skipped — settings from run {entry.SettingsFromRun}: "
                            + $"{bx.GetType().Name}: {bx.Message}");
                        continue;
                    }
                    QueueStrategies.Install(entry);

                    // Applying the overrides must never end the batch. Validate() above catches the
                    // retired settings, but reflection over a hand-edited queue can fail in ways
                    // nobody listed yet - a type that will not convert, a path into a null section.
                    // One unusable entry costs one run, not the twenty behind it.
                    // The per-side configuration is in here too since 09-11-2026 - an invalid MarketRsi or
                    // BtcMove used to throw outside this try and end the batch.
                    List<SignalGridExpander.Override> overrides;
                    try
                    {
                        overrides = QueueEntryApplier.Apply(entry);
                        if (QueueQuotes.For(entry) is List<string> quotes)
                        {
                            // A quote that is off in the session has no barometer symbols yet
                            BarometerTools.InitBarometerSymbols();
                            GlobalData.AddTextToLogTab($"Queue: quote coins of this run: {string.Join(", ", quotes)}");
                        }
                    }
                    catch (Exception ax)
                    {
                        QueueBaseline.Restore();
                        failedRuns++;
                        GlobalData.AddErrorToLogTab(
                            $"Queue: entry {i + 1} \"{entry.Description}\" skipped — {ax.GetType().Name}: {ax.Message}");
                        continue;
                    }

                    try
                    {
                        string entryLabel = !string.IsNullOrWhiteSpace(entry.Description) ? entry.Description : $"queue-{i + 1}";
                        string algoName = !string.IsNullOrEmpty(entry.Algorithm) ? entry.Algorithm : algorithm;

                        // The entry may pick its own base interval; without one the run config decides.
                        string baseInterval = !string.IsNullOrWhiteSpace(entry.BaseInterval)
                            ? entry.BaseInterval! : baseConfig.BaseInterval;

                        // The start capital and the asset-management switch are scanner settings since
                        // 26-10-2026, given per entry in TradingOverrides; an entry with the old keys
                        // is refused by SignalGridExpander.Validate.

                        // And for the replay window; without one the run config decides. A window
                        // that is empty or backwards costs this entry only, like an override that
                        // will not apply. One that reaches outside the run configuration's window
                        // is allowed but flagged: the candle fetch only filled the database for
                        // that window, and beyond it the replay runs on whatever is there.
                        var (fromDate, toDate, periodOverridden) =
                            ResolvePeriod(entry.FromDate, entry.ToDate, baseConfig.FromDate, baseConfig.ToDate);
                        if (fromDate >= toDate)
                        {
                            failedRuns++;
                            GlobalData.AddErrorToLogTab(
                                $"Queue: entry {i + 1} \"{entry.Description}\" skipped — period "
                                + $"{fromDate:yyyy-MM-dd}..{toDate:yyyy-MM-dd} is empty or backwards");
                            continue;
                        }
                        if (fromDate < baseConfig.FromDate || toDate > baseConfig.ToDate)
                        {
                            GlobalData.AddTextToLogTab(
                                $"Queue: entry {i + 1} \"{entry.Description}\" replays {fromDate:yyyy-MM-dd}..{toDate:yyyy-MM-dd}, "
                                + $"outside the run configuration's {baseConfig.FromDate:yyyy-MM-dd}..{baseConfig.ToDate:yyyy-MM-dd} "
                                + "— candles beyond that window were never fetched and may be missing");
                        }

                        string runLabel = BuildRunDescription(algoName, entryLabel,
                            !string.IsNullOrWhiteSpace(entry.BaseInterval) ? baseInterval : null,
                            null,
                            periodOverridden ? FormatPeriod(fromDate, toDate) : null);

                        EmulatorRunConfig runConfig = new()
                        {
                            ExchangeName = baseConfig.ExchangeName,
                            FromDate = fromDate,
                            ToDate = toDate,
                            BaseInterval = baseInterval,
                            // Same rule as the three above: the entry decides, and without an
                            // opinion the run configuration does - not the class default. On the
                            // barometer that difference is a measurement, and the duplicate window
                            // decides whether this entry is replayed at all.
                            CalculateBarometer = entry.CalculateBarometer ?? baseConfig.CalculateBarometer,
                            BookFunding = entry.Funding ?? baseConfig.BookFunding,
                            //SerialTradeHalf = entry.SerialTradeHalf ?? baseConfig.SerialTradeHalf,
                            DuplicateCheckDays = baseConfig.DuplicateCheckDays,
                            Description = runLabel,
                        };

                        Status = $"Queue {runIndex}/{totalRuns}: {algoName} — {entryLabel}";
                        // The queue file in front, so the window says which file is running
                        _queueProgress = $"{source} {runIndex}/{totalRuns}";
                        OnPropertyChanged(nameof(ProgressLabel));

                        // Clear the bulk data BEFORE the next run starts, so the database holds one
                        // run instead of growing 3,5 MB per entry over a ten-day queue. What the
                        // report and the analyses need is on the EmulatorRun row by then: the
                        // counters, the summary and the position digest.
                        try
                        {
                            //var purge = EmulatorDb.PurgeBeforeRun();
                            var purge = StepTiming.Measure("purge before the run", EmulatorDb.PurgeBeforeRun);
                            if (!purge.Purged)
                                GlobalData.AddTextToLogTab(
                                    $"Queue: NOTHING cleared — {purge.Unprotected} run(s) still hold positions "
                                    + "without a position digest, and deleting those would lose them for good");
                        }
                        catch (Exception px)
                        {
                            GlobalData.AddTextToLogTab($"Queue: purge before run failed — {px.Message}");
                        }

                        //bool completed = await RunOnceAsync(runConfig, entry.Force);
                        bool completed = await RunOnceAsync(runConfig, entry.Force, entry.Extend);

                        // Force has done its work once the replay is in the database. Left in the
                        // file it would replay the entry on every restart of the batch, so the flag
                        // is turned off in the file - the entry itself stays. Only the file changes:
                        // the entry in memory keeps Force for the other algorithms of this batch.
                        if (completed && entry.Force && queueFilePath != null
                            && EmulatorQueueFile.ResetForce(queueFilePath, entry.Description, i))
                            GlobalData.AddTextToLogTab(
                                $"Queue: entry {i + 1} \"{entry.Description}\" ran with Force - the flag is turned off in "
                                + $"{Path.GetFileName(queueFilePath)}, so a restart skips it as a duplicate");

                        if (!completed)
                        {
                            // Stop means stop - the rest of the queue is not wanted either. A run
                            // that FAILED is a different matter, and until 03-09-2026 both ended the
                            // batch here, so one bad run threw away every entry behind it.
                            // RunOnceAsync has already written the failure onto the run row.
                            if (_stopRequested)
                                return false;

                            failedRuns++;
                            GlobalData.AddErrorToLogTab(
                                $"Queue: run \"{runConfig.Description}\" did not complete — continuing with the next entry");
                        }
                    }
                    catch (Exception rx)
                    {
                        failedRuns++;
                        GlobalData.AddErrorToLogTab(
                            $"Queue: entry {i + 1} \"{entry.Description}\" failed — {rx.GetType().Name}: {rx.Message}");
                    }
                    finally
                    {
                        SignalGridExpander.Revert(overrides);
                        QueueBaseline.Restore();
                    }
                }
            }
        }
        finally
        {
            // A Stop or an exception between Install and the finally of the entry: the session
            // settings come back before anything below writes into them.
            QueueBaseline.Restore();
            GlobalData.Settings.Signal.Long.Strategy = savedSignalLongStrategy;
            GlobalData.Settings.Signal.Short.Strategy = savedSignalShortStrategy;
            GlobalData.Settings.Trading.Long.Strategy = savedTradingLongStrategy;
            GlobalData.Settings.Trading.Short.Strategy = savedTradingShortStrategy;
            GlobalData.Settings.Trading.StopLossPercentage = savedStopLossPercentage;
            //GlobalData.Settings.Trading.StopLossLimitPercentage = savedStopLossLimitPercentage;
            GlobalData.Settings.Trading.TpList = savedTpList;
            GlobalData.Settings.Trading.DcaList = savedDcaList;
            GlobalData.Settings.Signal.Long.Interval = savedSignalLongInterval;
            GlobalData.Settings.Signal.Short.Interval = savedSignalShortInterval;
            GlobalData.Settings.Signal.Long.IntervalTrend.List = savedSignalLongIntervalTrend;
            GlobalData.Settings.Signal.Short.IntervalTrend.List = savedSignalShortIntervalTrend;
            GlobalData.Settings.Signal.Long.IntervalTrend.Inverted = savedSignalLongIntervalTrendInverted;
            GlobalData.Settings.Signal.Short.IntervalTrend.Inverted = savedSignalShortIntervalTrendInverted;
            GlobalData.Settings.Signal.Long.Barometer.List = savedSignalLongBarometer;
            GlobalData.Settings.Signal.Long.Barometer.ConsensusActive = savedSignalLongBarometerConsensus;
            GlobalData.Settings.Signal.Long.Barometer.MinConsensus = savedSignalLongBarometerMinConsensus;
            GlobalData.Settings.Signal.Short.Barometer.List = savedSignalShortBarometer;
            GlobalData.Settings.Signal.Short.Barometer.ConsensusActive = savedSignalShortBarometerConsensus;
            GlobalData.Settings.Signal.Short.Barometer.MinConsensus = savedSignalShortBarometerMinConsensus;
            GlobalData.Settings.Signal.Long.Barometer.BreadthActive = savedSignalLongBreadthActive;
            GlobalData.Settings.Signal.Long.Barometer.BreadthMinimum = savedSignalLongBreadthMinimum;
            GlobalData.Settings.Signal.Long.Barometer.BreadthMaximum = savedSignalLongBreadthMaximum;
            GlobalData.Settings.Signal.Short.Barometer.BreadthActive = savedSignalShortBreadthActive;
            GlobalData.Settings.Signal.Short.Barometer.BreadthMinimum = savedSignalShortBreadthMinimum;
            GlobalData.Settings.Signal.Short.Barometer.BreadthMaximum = savedSignalShortBreadthMaximum;
            GlobalData.Settings.Signal.Long.SymbolTrend.List = savedSignalLongSymbolTrend;
            GlobalData.Settings.Signal.Short.SymbolTrend.List = savedSignalShortSymbolTrend;
            GlobalData.Settings.Signal.Long.SymbolTrendSecondary.List = savedSignalLongSymbolTrendSecondary;
            GlobalData.Settings.Signal.Short.SymbolTrendSecondary.List = savedSignalShortSymbolTrendSecondary;
            GlobalData.Settings.Signal.Long.MarketRsi = savedSignalLongMarketRsi;
            GlobalData.Settings.Signal.Short.MarketRsi = savedSignalShortMarketRsi;
            GlobalData.Settings.Signal.Long.MarketState = savedSignalLongMarketState;
            GlobalData.Settings.Signal.Short.MarketState = savedSignalShortMarketState;
            GlobalData.Settings.Trading.Long.MarketExit = savedTradingLongMarketExit;
            GlobalData.Settings.Trading.Short.MarketExit = savedTradingShortMarketExit;
            GlobalData.Settings.Trading.Long.EntryLimit = savedTradingLongEntryLimit;
            GlobalData.Settings.Trading.Short.EntryLimit = savedTradingShortEntryLimit;
            GlobalData.Settings.Signal.Long.BtcMove = savedSignalLongBtcMove;
            GlobalData.Settings.Signal.Short.BtcMove = savedSignalShortBtcMove;
            GlobalData.Settings.Signal.Long.Weekdays = savedSignalLongWeekdays;
            GlobalData.Settings.Signal.Short.Weekdays = savedSignalShortWeekdays;
            GlobalData.Settings.Signal.Long.MarketRsiCross = savedSignalLongMarketRsiCross;
            GlobalData.Settings.Signal.Short.MarketRsiCross = savedSignalShortMarketRsiCross;
            GlobalData.Settings.Signal.Long.HigherInterval = savedSignalLongHigherInterval;
            GlobalData.Settings.Signal.Short.HigherInterval = savedSignalShortHigherInterval;
            // One closing line naming what did not run, so a batch that ran overnight can be judged
            // from the log without counting rows in the results grid.
            if (blockedEntries.Count > 0 || failedRuns > 0)
                GlobalData.AddErrorToLogTab(
                    $"Queue: finished with {blockedEntries.Count} unusable entry(s) and "
                    + $"{failedRuns} failed run(s) — see the lines above");

            // No VACUUM after every queue file any more (12-12-2026): since a run stays in memory
            // (RunStore) nothing is left in the tables to reclaim, and rewriting the whole session
            // database took most of the wait between two queue files. It is on the menu now
            // (Compact database).
            //try
            //{
            //    EmulatorDb.Vacuum();
            //}
            //catch (Exception vx)
            //{
            //    GlobalData.AddTextToLogTab($"Queue: VACUUM failed — {vx.Message}");
            //}

            _queueProgress = "";
            OnPropertyChanged(nameof(ProgressLabel));
        }

        return !_stopRequested;
    }


    /// <summary>
    /// The label a run is stored and shown under: "&lt;algorithm&gt; &lt;entry label&gt; [&lt;base interval&gt;]".
    /// <para>
    /// The algorithm is only put in front when the entry label does not already name it. Writing the
    /// strategy into the label is what everyone does when editing a queue by hand, and prefixing it
    /// again produced "storsi storsi 3 limiet" in the results grid and in every report built from it.
    /// The match is on a word boundary, so a "dlz" entry does not swallow the front of a label about
    /// "dlz.near".
    /// </para>
    /// <para>
    /// The base interval is only appended when the ENTRY chose one. A queue that compares base
    /// intervals otherwise produces runs that look identical on screen, and a comparison between two
    /// rows with the same name is how one silently turns into nonsense.
    /// </para>
    /// <para>
    /// The start capital follows the same rule and is appended as "[start 5000]". It is worth naming
    /// for the same reason: since the balances really constrain trading, it decides how many
    /// positions can be open at the same time.
    /// Since 26-10-2026 the start capital is a setting (the Default column of Paper assets), so the
    /// queue passes none here and no label carries it any more; the parameter stays for the tests
    /// and for a caller that wants it.
    /// </para>
    /// <para>
    /// Written without a thousands separator and in the invariant culture on purpose. The label is
    /// stored in the database and read back by the reports, so it has to come out the same on every
    /// machine - and "5.000" versus "5,000" means the opposite thing depending on the locale.
    /// </para>
    /// </summary>

    /// <summary>
    /// The replay window of a queue entry: its own dates where it gives them, the run configuration's
    /// where it does not, and whether it gave any at all - that decides whether the period goes into
    /// the run label. Either date may be given on its own; the other then comes from the
    /// configuration, so "the same window but ending in April" is one field, not two.
    /// </summary>
    internal static (DateTime fromDate, DateTime toDate, bool overridden) ResolvePeriod(
        DateTime? entryFromDate, DateTime? entryToDate, DateTime configFromDate, DateTime configToDate)
    {
        DateTime fromDate = entryFromDate ?? configFromDate;
        DateTime toDate = entryToDate ?? configToDate;
        return (fromDate, toDate, entryFromDate.HasValue || entryToDate.HasValue);
    }


    /// <summary>
    /// The period as it appears in a run label: "2026-01-01..2026-04-30". The dates are the ones of
    /// the entry or the run configuration, and the end is exclusive (the replay stops at 00:00 of that
    /// day): the label is kept as typed so runs stay comparable by label with the ones before
    /// 31-10-2026, when this was written down.
    /// </summary>
    internal static string FormatPeriod(DateTime fromDate, DateTime toDate)
        => $"{fromDate:yyyy-MM-dd}..{toDate:yyyy-MM-dd}";


    internal static string BuildRunDescription(string algoName, string entryLabel, string? baseInterval,
        decimal? startCapital = null, string? period = null)
    {
        bool labelAlreadyNamesTheAlgorithm =
            !string.IsNullOrEmpty(algoName)
            && entryLabel.StartsWith(algoName, StringComparison.OrdinalIgnoreCase)
            && (entryLabel.Length == algoName.Length
                || (!char.IsLetterOrDigit(entryLabel[algoName.Length]) && entryLabel[algoName.Length] != '.'));

        string label = labelAlreadyNamesTheAlgorithm ? entryLabel : $"{algoName} {entryLabel}";
        if (!string.IsNullOrWhiteSpace(baseInterval))
            label = $"{label} [{baseInterval}]";
        if (startCapital.HasValue)
            label = $"{label} [start {startCapital.Value.ToString("0.##", CultureInfo.InvariantCulture)}]";
        if (!string.IsNullOrWhiteSpace(period))
            label = $"{label} [{period}]";
        return label;
    }


    /// <summary>
    /// Runs the queued rows of the Results tab one after the other and stops when there are none left
    /// ("Run again" while the emulator is idle, 01-01-2027). The Queue folder is not looked at.
    /// </summary>
    [RelayCommand]
    private async Task RunQueuedRowsAsync()
    {
        if (IsRunning)
            return;

        _stopRequested = false;
        _stopAfterRun = false;
        IsRunning = true;
        try
        {
            while (!_stopRequested && !_stopAfterRun && await TryRunNextQueuedRowAsync())
            {
            }
        }
        finally
        {
            PlayStoppedAfterRunSound();
            _stopAfterRun = false;
            IsRunning = false;
        }
    }


    /// <summary>
    /// Runs the next prepared row (Result "queued", lowest QueuePriority first) straight from the
    /// database - no file involved (14-12-2026). Unlike a folder entry it already carries its own full
    /// configuration and settings (ConfigJson/SettingsJson, the same shape a finished run stores), so
    /// there is nothing to merge against a base configuration: the simple single-run path, the same
    /// shape as <see cref="StartAsync"/>, not the folder batch's per-entry merge logic. The row keeps
    /// its own Id when it runs (<see cref="EmulatorDb.StartRun"/>'s reuseRunId) so it stays in its place
    /// in the Results grid instead of getting a fresh one. An "Extend to…" queues onto the extended
    /// run's own row the same way (<see cref="EmulatorRunConfig.ExtendRunId"/> = that row's own Id) - RunOnceAsync
    /// then goes on from its stored state in place (ContinueRunAsync) instead of starting fresh.
    /// Called from the queue folder's watch loop whenever it is idle; returns whether a row was found
    /// and run, so the caller knows whether to poll the folder instead.
    /// </summary>
    private async Task<bool> TryRunNextQueuedRowAsync()
    {
        CryptoEmulatorRun? row = EmulatorDb.LoadNextQueuedRow();
        if (row == null)
            return false;

        EmulatorRunConfig config;
        try
        {
            config = System.Text.Json.JsonSerializer.Deserialize<EmulatorRunConfig>(row.ConfigJson)
                ?? throw new InvalidOperationException("empty configuration");
        }
        catch (Exception ex)
        {
            GlobalData.AddErrorToLogTab(
                $"Queued run #{row.Id} \"{row.Label}\": stored configuration cannot be read ({ex.Message}) — put on hold, fix it via Edit first");
            EmulatorDb.SetQueueStatus(row.Id, EmulatorDb.HoldResult, null);
            return true;
        }

        string exchangeName = string.IsNullOrWhiteSpace(config.ExchangeName)
            ? GlobalData.Settings.General.ExchangeName : config.ExchangeName;
        if (!GlobalData.ExchangeListName.TryGetValue(exchangeName, out var exchange))
        {
            GlobalData.AddErrorToLogTab($"Queued run #{row.Id} \"{row.Label}\": no such exchange \"{exchangeName}\" — put on hold");
            EmulatorDb.SetQueueStatus(row.Id, EmulatorDb.HoldResult, null);
            return true;
        }
        GlobalData.ActiveExchange = exchange;
        BindRunExchange(exchange, config.ExchangeName);

        GlobalData.AddTextToLogTab($"Queued run #{row.Id}: starting \"{row.Label}\"");
        //Status = $"Queued run #{row.Id}: {row.Label}";
        // An extension says which run it extends and up to when, in front, beside the progress bar as
        // well: the label is long and the words that said so were at its very end (14-12-2026). The run
        // it extends is this very row (EmulatorRerunQueue.QueueExtend queues onto the run's own Id, no
        // second row, 14-12-2026), so there is nothing else to name here.
        string? extendText = config.ExtendRunId != null
            ? $"Extending to {config.ToDate:yyyy-MM-dd}"
            : null;
        Status = extendText != null ? $"{extendText}: {row.Label}" : $"Queued run #{row.Id}: {row.Label}";
        _queueProgress = extendText ?? $"queued run #{row.Id}";
        OnPropertyChanged(nameof(ProgressLabel));

        QueueBaseline.Install(row.SettingsJson);
        bool completed;
        try
        {
            completed = await RunOnceAsync(config, force: true, extendRunId: config.ExtendRunId, reuseRunId: row.Id);
        }
        finally
        {
            QueueBaseline.Restore();
            _queueProgress = "";
            OnPropertyChanged(nameof(ProgressLabel));
        }
        return true;
    }


    /// <summary>
    /// Drives a single replay end-to-end: applies the run overrides, opens an EmulatorRun row,
    /// runs the TickRunner and records the outcome. Shared by <see cref="StartAsync"/> (one run)
    /// and <see cref="RunAllAlgorithmsAsync"/> (one run per algorithm) — neither touches
    /// <see cref="IsRunning"/> here, that's the caller's responsibility since the batch commands
    /// keep it true across multiple calls.
    /// </summary>
    /// <returns>True if the run completed normally; false if it was cancelled or failed.</returns>
    /// <para>
    /// <paramref name="extendRunId"/> extends that run instead of making a new one (EmulatorQueueEntry.Extend).
    /// A new run whose run configuration and settings match a run that was interrupted after an interim
    /// state goes on from that state instead of starting anew (12-12-2026).
    /// </para>
    private async Task<bool> RunOnceAsync(EmulatorRunConfig config, bool force = false, int? extendRunId = null, int? reuseRunId = null)
    {
        ProgressValue = 0;
        Status = $"Starting run \"{config.Description}\"";

        //ApplyRunOverrides(config);
        StepTiming.Measure("run overrides and symbols", ApplyRunOverrides);

        // Put the DB into WAL mode so the per-tick Flush transactions don't each fsync a
        // freshly created/deleted rollback journal. Persistent in the DB file, so it covers
        // every connection the run opens. Core is untouched.
        EmulatorDb.EnableFastWriteMode();

        _cts = new CancellationTokenSource();
        CryptoEmulatorRun? run = null;
        ReplayRunner? runner = null;
        bool completed = false;

        try
        {
            // Tag every signal and position with this run. ConfigJson captures the user's
            // intent (which symbols/period); SettingsJson is a full snapshot of the scanner
            // settings.json (GlobalData.Settings) at run start — serialized with the SAME options
            // the live SaveConfiguration uses — so the exact configuration behind a run can be
            // inspected and the "best" one restored later.
            string configJson = System.Text.Json.JsonSerializer.Serialize(config);
            // Sync the analyzer plugin settings into the AnalyzerSettings blocks first (same as
            // SaveConfiguration does) so the snapshot contains the plugin values of THIS run.
            // The source check of the queue (QueueSourceCheck) takes the same snapshot, so it compares
            // exactly what is stored on the run row.
            string settingsJson = QueueSourceCheck.CaptureSettingsJson();

            // Both blobs are complete now, which is the first moment the run can be recognised as
            // one that has already been measured. Checked here rather than in the queue loop so the
            // checksum is taken over exactly the two strings that end up on the row.
            EmulatorRunFingerprint.Match? duplicateOf = null;
            if (!force && EmulatorRunFingerprint.GetRecentSince(config.DuplicateCheckDays) is DateTime notBefore)
            {
                string fingerprint = EmulatorRunFingerprint.Compute(configJson, settingsJson);
                duplicateOf = EmulatorRunFingerprint.FindRecentMatch(fingerprint, notBefore);
            }

            // A recognised repeat gets NO row at all. It used to get one with result "duplicate of
            // run N" so the Results grid showed that the experiment had been asked for, but on a
            // queue that is restarted a few times those rows are the majority of the grid and they
            // carry no numbers - the run they point at already says everything. The log line below
            // is what remains, and that is the right place for "asked for, not replayed".
            // An extension, or a run that was interrupted after an interim state: it goes on from its
            // stored state, on its own row (12-12-2026)
            // A queued row starts on its own row, never on that of another interrupted run with the same settings
            int? continueRunId = extendRunId
                ?? (reuseRunId == null ? EmulatorDb.FindResumable(EmulatorRunFingerprint.Compute(configJson, settingsJson)) : null);
            //if (continueRunId is int continueId)
            //    return await ContinueRunAsync(config, continueId, extension: extendRunId != null, settingsJson);
            // Not when it trades on a ZigZag whose rules changed since: then the whole run again, on its own
            // row, so it does not follow two sets of rules (31-12-2026)
            string? freshReason = null;
            if (continueRunId is int continueId)
            {
                freshReason = EmulatorDb.FreshReplayReason(continueId, config.ToDate);
                if (freshReason == null)
                    return await ContinueRunAsync(config, continueId, extension: extendRunId != null, settingsJson);

                GlobalData.AddTextToLogTab($"Run #{continueId} is replayed from {config.FromDate:yyyy-MM-dd} up to {config.ToDate:yyyy-MM-dd} "
                    + $"instead of going on from its stored state: {freshReason}");
                config.ExtendRunId = null;
                config.Description = config.Description.Replace($"(run #{continueId} extended to ", $"(run #{continueId} replayed fresh to ");
                configJson = System.Text.Json.JsonSerializer.Serialize(config);
                reuseRunId = continueId;
                EmulatorDb.ClearForFreshReplay(continueId);
            }

            //if (duplicateOf != null)
            if (duplicateOf != null && freshReason == null)
            {
                string result = $"duplicate of run {duplicateOf.Id}";
                GlobalData.AddTextToLogTab(
                    $"\"{config.Description}\" not replayed — identical configuration to run "
                    + $"#{duplicateOf.Id} \"{duplicateOf.Label}\" ({duplicateOf.Profit:N2} over "
                    + $"{duplicateOf.PositionCount} position(s), finished {duplicateOf.FinishedAt:yyyy-MM-dd HH:mm}). "
                    + "Add \"Force\": true to the queue entry to replay it anyway.");
                Status = $"\"{config.Description}\" — {result}";
                completed = true;
                return true;
            }

            // A row that ran before starts clean
            if (reuseRunId is int clearRunId)
                EmulatorDb.ClearRunData(clearRunId);

            string? gitSha = GetGitShortSha();
            run = EmulatorDb.StartRun(configJson, config.FromDate, config.ToDate, config.Description,
                settingsJson, gitSha, GetBuildStamp(), reuseRunId);
            GlobalData.AddTextToLogTab($"Run #{run.Id} \"{config.Description}\" started: {config.ExchangeName} {config.FromDate:yyyy-MM-dd} → {config.ToDate:yyyy-MM-dd}");

            // RunParallel deliberately not set here: TickRunner owns the default, so it can be changed
            // in one place. Setting it here as well meant the default was silently overruled.
            runner = new ReplayRunner
            {
                Progress = new Progress<ReplayProgress>(OnTickProgress),
            };

            // Run the replay on a background thread. 
            await Task.Run(() => runner.RunAsync(config, _cts.Token), _cts.Token);

            // The TickRunner's replay loop breaks out cleanly on cancellation (it checks the token
            // at the top of each iteration) rather than throwing, so a Stop during replay returns
            // here normally — NOT via the OperationCanceledException catch below. Inspect the token
            // so a stopped run is recorded as "cancelled" instead of "completed". (Cancelling during
            // the warmup phase still throws and is handled by the catch.)
            if (_cts.IsCancellationRequested)
            {
                StepTiming.Measure("finish run", () => EmulatorDb.FinishRun("cancelled"));
                Status = $"Run \"{config.Description}\" cancelled.";
                GlobalData.AddTextToLogTab($"Run #{run.Id} cancelled");
            }
            else
            {
                StepTiming.Measure("finish run", () => EmulatorDb.FinishRun("completed"));
                Status = $"Run \"{config.Description}\" completed.";
                GlobalData.AddTextToLogTab($"Run #{run.Id} completed");
                completed = true;
            }
        }
        catch (OperationCanceledException)
        {
            EmulatorDb.FinishRun("cancelled");
            Status = $"Run \"{config.Description}\" cancelled.";
            GlobalData.AddTextToLogTab($"Run cancelled");
        }
        catch (Exception ex)
        {
            EmulatorDb.FinishRun($"failed: {ex.GetType().Name}");
            Status = $"Run failed: {ex.Message}";
            GlobalData.AddTextToLogTab($"Run FAILED — {ex.GetType().Name}: {ex.Message}");
            // Failed before it started: on hold, or the queue would pick the same row again and again
            if (run == null && reuseRunId is int heldRunId)
                EmulatorDb.HoldIfQueued(heldRunId);
        }
        finally
        {
            // Persist any candles the run pulled in beyond what the up-front fetch stored.
            // The DLZ zone calculation (ZoneDlz.CalculateZonesAsync → ZoneCandleEngine.FetchFrom)
            // fetches its own CandleCount window per zone interval, which can reach further back
            // than our warmup window — those candles land in the in-memory CandleList but the
            // per-tick SaveCandleDataToDiskAsync is intentionally disabled during replay (see
            // ZoneThreadCalculate). A single save here captures them; the replay's own candles
            // are already in the DB so re-upserting them is a cheap idempotent no-op (composite
            // PK on Candle). Runs in finally so a cancelled or failed run still keeps whatever
            // was fetched, avoiding a needless refetch next time.
            try
            {
                //GlobalData.AddTextToLogTab("Run: persisting fetched candles to database");
                //bool candlesSaved = await CandleDatabase.SaveCandlesAsync();
                // Only the barometer candles since 14-12-2026: a run fetches nothing from the exchange (the
                // DLZ note above dates from before ZoneCandleEngine.FetchFrom stopped fetching during a
                // run), so saving every candle in memory took 16-27 s and wrote nothing new.
                // Also after a Stop (29-12-2026): every measured minute is right on its own, see
                // BarometerSeriesMarker.
                if (runner != null)
                    await Task.Run(runner.SaveBarometerCandles);
            }
            catch (Exception sx)
            {
                GlobalData.AddTextToLogTab($"Run: persisting candles FAILED — {sx.Message}");
            }

            // The run just added/updated its EmulatorRun row (and its signals/positions); pull
            // the fresh numbers into the Results tab so it reflects this run immediately.
            //RunResults.Refresh();
            //CapitalCurve.ShowLatest();
            StepTiming.Measure("Results grid and capital curve", () =>
            {
                RunResults.Refresh();
                CapitalCurve.ShowLatest();
            });

            _cts?.Dispose();
            _cts = null;
        }

        return completed;
    }


    /// <summary>
    /// Takes up run <paramref name="runId"/> again from the state it stored: an extension to the end date
    /// of <paramref name="config"/>, or a resume after an interruption. The run row is only written when
    /// the replay completed (EmulatorDb.FinishRun), so a crash or a Stop leaves the run as it was.
    /// The caller has applied the run overrides and opened the token source.
    /// </summary>
    private async Task<bool> ContinueRunAsync(EmulatorRunConfig config, int runId, bool extension, string settingsJson)
    {
        RunStateRestore? state;
        string? storedSettings;
        try
        {
            using var database = new CryptoDatabase();
            database.Open();
            state = RunStateRestore.Load(database, runId);
            storedSettings = Dapper.SqlMapper.QueryFirstOrDefault<string?>(database.Connection,
                "select SettingsJson from EmulatorRun where Id = @runId", new { runId });
        }
        catch (Exception ex)
        {
            Status = $"Run #{runId} cannot go on: {ex.Message}";
            GlobalData.AddErrorToLogTab($"Run #{runId} cannot go on — the stored state cannot be read: {ex.Message}");
            EmulatorDb.HoldIfQueued(runId);
            return false;
        }

        using (state)
        {
            // An extension that is already done (the queue file started again after a Stop, so its
            // first entries come round once more): nothing to do, and no failure either (12-12-2026)
            if (extension && state != null && config.ToDate <= state.Time)
            {
                GlobalData.AddTextToLogTab($"Run #{runId} already goes up to {state.Time:yyyy-MM-dd HH:mm}: the extension to {config.ToDate:yyyy-MM-dd} is skipped");
                EmulatorDb.HoldIfQueued(runId);
                return true;
            }

            if (state == null || state.Stopped || config.ToDate <= state.Time)
            {
                string reason = state == null ? "it has no stored state"
                    : state.Stopped ? "it ended on a Stop"
                    : $"it already goes up to {state.Time:yyyy-MM-dd}";
                Status = $"Run #{runId} cannot go on: {reason}";
                GlobalData.AddErrorToLogTab($"Run #{runId} cannot go on: {reason}");
                EmulatorDb.HoldIfQueued(runId);
                return false;
            }

            // A setting that is gone, or new, is only reported: unused settings disappear all the time
            foreach (string line in SettingsDifferences(storedSettings, settingsJson))
                GlobalData.AddTextToLogTab($"Run #{runId}: setting differs from the stored run — {line}");

            EmulatorDb.ContinueRun(runId, state.Time, config.ToDate, extension);
            Status = $"Run #{runId} goes on from {state.Time:yyyy-MM-dd} to {config.ToDate:yyyy-MM-dd}";

            ReplayRunner runner = new()
            {
                Progress = new Progress<ReplayProgress>(OnTickProgress),
                Resume = state,
            };

            bool completed = false;
            try
            {
                await Task.Run(() => runner.RunAsync(config, _cts!.Token), _cts!.Token);
                completed = !_cts.IsCancellationRequested;
                StepTiming.Measure("finish run", () => EmulatorDb.FinishRun(completed ? "completed" : "cancelled"));
                GlobalData.AddTextToLogTab($"Run #{runId} " + (completed ? $"extended to {config.ToDate:yyyy-MM-dd}" : "stopped"));
                Status = completed ? $"Run #{runId} extended to {config.ToDate:yyyy-MM-dd}." : $"Run #{runId} stopped.";
            }
            catch (OperationCanceledException)
            {
                EmulatorDb.FinishRun("cancelled");
                Status = $"Run #{runId} stopped.";
            }
            catch (Exception ex)
            {
                EmulatorDb.FinishRun($"failed: {ex.GetType().Name}");
                Status = $"Run #{runId} failed: {ex.Message}";
                GlobalData.AddTextToLogTab($"Run #{runId} going on FAILED — {ex.GetType().Name}: {ex.Message}");
            }
            return completed;
        }
    }


    /// <summary>
    /// The settings that differ between the run as stored and as it goes on now, as "path: old → new",
    /// at most 25 of them. Only for the log.
    /// </summary>
    internal static List<string> SettingsDifferences(string? stored, string? current)
    {
        Dictionary<string, string> before = [], after = [];
        try
        {
            Flatten(string.IsNullOrEmpty(stored) ? null : System.Text.Json.Nodes.JsonNode.Parse(stored), "", before);
            Flatten(string.IsNullOrEmpty(current) ? null : System.Text.Json.Nodes.JsonNode.Parse(current), "", after);
        }
        catch (System.Text.Json.JsonException)
        {
            return ["the stored settings cannot be read"];
        }

        List<string> lines = [];
        foreach (string path in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            string? old = before.GetValueOrDefault(path), now = after.GetValueOrDefault(path);
            if (old == now)
                continue;
            lines.Add(old == null ? $"{path}: new ({now})" : now == null ? $"{path}: gone (was {old})" : $"{path}: {old} → {now}");
        }
        if (lines.Count > 25)
            lines = [.. lines.Take(25), $"and {lines.Count - 25} more"];
        return lines;

        static void Flatten(System.Text.Json.Nodes.JsonNode? node, string path, Dictionary<string, string> into)
        {
            switch (node)
            {
                case System.Text.Json.Nodes.JsonObject obj:
                    foreach (var (key, value) in obj)
                        Flatten(value, path.Length == 0 ? key : $"{path}.{key}", into);
                    break;
                default:
                    into[path] = node?.ToJsonString() ?? "null";
                    break;
            }
        }
    }


    /// <summary>
    /// Lets the run in progress finish and starts nothing after it - no cancelled, half-measured run.
    /// When the folder queue is only waiting for a new file it stops right away.
    /// </summary>
    /// <summary>
    /// Plays a sound when a batch ended because "Stop after this run" was pressed, so whoever pressed
    /// it hears that the run in progress has finished and the emulator is free. Played as a test
    /// sound: it does not depend on the sound switch of the scanner settings, which the queue puts
    /// on its defaults, and it is not held back by the repeat filter of the sound player.
    /// </summary>
    private void PlayStoppedAfterRunSound()
    {
        if (!_stopAfterRun)
            return;
        try
        {
            //ThreadSoundPlayer.AddToQueue("sound-trade-notification.wav", true);
            // Not the trade sound: the end of the emulator has to be told apart from a trade of the
            // live scanner on the same machine (05-12-2026).
            ThreadSoundPlayer.AddToQueue(Path.Combine("Other", "boxing_bell.wav"), true);
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"Stop after this run: the sound could not be played — {ex.Message}");
        }
    }


    [RelayCommand]
    private void StopAfterRun()
    {
        _stopAfterRun = true;
        _waitCts?.Cancel();
        Status = "Stopping after the run in progress…";
        StopNotice = "Stops after the run in progress";
        GlobalData.AddTextToLogTab("Stop after the run in progress requested");
    }


    [RelayCommand]
    private void Stop()
    {
        _stopRequested = true;
        _cts?.Cancel();
        _waitCts?.Cancel();
        Status = "Cancelling…";
        StopNotice = "Stopping, the run in progress is cancelled";
    }


    /// <summary>
    /// Run-start safety overrides. The emulator must never accidentally drive the real
    /// exchange or starve waiting for live services, so this method forces the bits the
    /// engine depends on:
    ///   • ThreadCheckPosition exists (NewCandleArrivedAsync calls AddToQueue on it).
    ///   • Trading goes through PaperTrade — never RealTrading, no matter what settings.json
    ///     contained. The emulator's own paper-trade logic fills orders on candle high/low.
    /// The quote coins are left as the settings have them (29-12-2026): a run replays the coins of the
    /// quote coins that are switched on there (RunSymbols.WholeExchange).
    /// </summary>
    private static void ApplyRunOverrides()
    {
        // 1. Make sure a position-check thread exists. Live App.axaml.cs sets this via
        //    ScannerSession.Start; we don't run the session so we wire a bare instance.
        //    No Execute()/threads — the emulator only uses AddToQueue, which works in the
        //    IsEmulatorMode branch without a running worker loop.
        GlobalData.ThreadCheckPosition ??= new ThreadCheckFinishedPosition();

        // 1b. Wire a ThreadZoneCalculate instance so SignalPrepare.Execute's DLZ branch can
        //     enqueue (symbol, interval) work via AddToQueue. We do NOT start its ExecuteAsync
        //     worker loop — the TickRunner drains the queue synchronously after each tick
        //     (DrainQueueAsync) so zone calculation stays on the deterministic replay thread.
        //     Without this instance the AddToQueue null-conditional silently drops every DLZ
        //     recalculation and no DLZ zones would ever form during a run.
        //     Correction 31-10-2026: in the emulator SignalPrepare calls ZoneThreadCalculate.CalculateZones
        //     directly, so nothing is queued and the drain is always empty; the instance is kept
        //     for the code paths that still null-check it.
        GlobalData.ThreadZoneCalculate ??= new ZoneThreadCalculate();

        // 1c. Wire a ThreadSaveObjects instance. Signal/position/zone persistence all go through
        //     GlobalData.ThreadSaveObjects!.AddToQueue(...) with a null-forgiving '!' — without
        //     an instance the very first created signal or zone diff throws a NullReferenceException.
        //     As with the zone worker we do NOT start its background Execute loop; the TickRunner
        //     calls Flush() synchronously at each tick boundary so the DB is current before
        //     ZoneDlz.LoadZonesForSymbol reloads zones on the next calculation.
        GlobalData.ThreadSaveObjects ??= new ThreadSaveObjects();


        var exchange = GlobalData.ActiveExchange!;

        // Clear positions, assets etc
        exchange.Data.Clear();

        // Clear the live-dashboard dedupe queue so a previous run's (symbol, interval) entries
        // do not suppress that combination's first live update in this run.
        GlobalData.LiveDataQueue.Clear();
        GlobalData.LiveDataQueueAdded.Clear();

        exchange.GetApiInstance().ExchangeDefaults();

        // Clear symbols and refresh
        exchange.Clear();
        GlobalData.LoadSymbols();
        // LoadSymbols makes new symbol objects; the per-quote index (quoteData.SymbolList) still
        // pointed at the objects of the bootstrap, so the market RSI, the market state and the
        // market move measured over symbols the replay never filled (31-10-2026). Rebuilt here, the
        // way the bootstrap, the candle sync and the settings applier do.
        ThreadLoadData.IndexQuoteDataSymbols(exchange, notifyUserInterface: false);

        // Force paper-trading. The user's settings.json is otherwise authoritative;
        // overriding here protects against accidental RealTrading after a Configure edit.
        GlobalData.Settings.Signal.Active = true;
        GlobalData.Settings.Trading.Active = true;
        GlobalData.Settings.Trading.TradeVia = CryptoTradeVia.PaperTrade;

        // The run's own asset choice wins over settings.json for the duration of the run. It lands
        // in the settings snapshot that is written just after this call, so a finished run says
        // whether the balances constrained it - reading that back from the label alone has burned us
        // before. The start capital itself is in the run config, which is stored with the run.
        // Since 26-10-2026 both are settings of their own (Trading.UseAssetManagement and the Default
        // column of Paper assets), so the run follows them as they are - a queue entry changes them
        // through TradingOverrides - and they reach the snapshot without help.
        //GlobalData.Settings.Trading.UseAssetManagement = config.UseAssetManagement;

        // Start from a clean IN-MEMORY zone slate. Stored zones are now tagged per run (EmulatorRunId)
        // and loaded per run, so a fresh run already starts with no zones of its own — no DB wipe and no
        // look-ahead from a previous run. This only clears the in-memory lists so the first inline
        // FVG/SMC scan does not see leftover zones from an earlier run in the same app session.
        List<string> runSymbols = [.. RunSymbols.WholeExchange(exchange).Select(s => s.Name)];
        EmulatorDb.ClearZonesForSymbols(exchange, runSymbols);
        GlobalData.AddTextToLogTab($"Run: cleared in-memory zones for {runSymbols.Count} symbol(s)");

        // Just to be sure, do the basic stuff
        GlobalData.IndexStrategySettings();
        TradingConfig.IndexStrategyInternally();
        TradingConfig.InitWhiteAndBlackListSettings();

        SignalPrepare.Prepare();
        SignalExecute.Prepare();

        //GlobalData.LoadAssets(); // not sure if we need this (papertrading perhaps?)
        // Not needed, and harmful (31-10-2026): on a fresh database it seeded the start capital
        // before the run row existed, so the ledger got StartCapital lines without a run id, and
        // ReplayRunner.RunAsync seeded again through PaperAssets.ResetAssets - which also reloads
        // the balances from the database itself.
    }


    private void OnTickProgress(ReplayProgress p)
    {
        // The Progress<T> callback already marshals to the UI thread when constructed on the
        // UI thread; the explicit Post is defensive in case this VM ever runs in a worker.
        Dispatcher.UIThread.Post(() => ProgressValue = p.Percent);
    }


    /// <summary>
    /// When the running binary was built, taken from the write time of its own assembly file.
    /// <para>
    /// Nothing is compiled in and no tracked file changes, so a build leaves git alone. It answers
    /// the one question that keeps coming up about an older run: was this made before or after a
    /// given repair.
    /// </para>
    /// </summary>
    private static DateTime? GetBuildStamp()
    {
        try
        {
            string path = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "";
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                path = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return null;
            // UTC, like StartedAt and FinishedAt: the grid converts it to local time for display
            // (RunResultsViewModel). Stored as local time until 31-10-2026, which the grid then
            // shifted once more - rows from before that date show their build an hour or two late.
            return File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return null;
        }
    }


    private static string? GetGitShortSha()
    {
        // The commit the binary was BUILT from, as Directory.Build.props stamps it into every assembly
        // ("972a0555", or "972a0555-dirty" when the build had uncommitted changes). The emulator runs
        // from a copied bin folder outside the working copy, where the git call below finds nothing, so
        // GitSha stayed empty for every Session2 run. The git call stays as the fallback for a build
        // without the stamp (DisableGitStamp, or git missing at build time).
        string? stamped = GetBuildGitCommit();
        if (!string.IsNullOrEmpty(stamped))
            return stamped;

        try
        {
            var psi = new ProcessStartInfo("git", "rev-parse --short HEAD")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return null;
            string output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(3000);
            return string.IsNullOrEmpty(output) ? null : output;
        }
        catch
        {
            return null;
        }
    }


    /// <summary>
    /// The "GitCommit" assembly metadata of the emulator itself, written at build time by the
    /// StampGitCommit target in Directory.Build.props; null when the build carries no stamp.
    /// </summary>
    internal static string? GetBuildGitCommit()
    {
        try
        {
            var assembly = typeof(MainWindowViewModel).Assembly;
            foreach (var attribute in assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false))
            {
                if (attribute is System.Reflection.AssemblyMetadataAttribute metadata
                    && metadata.Key == "GitCommit" && !string.IsNullOrWhiteSpace(metadata.Value))
                    return metadata.Value.Trim();
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}
