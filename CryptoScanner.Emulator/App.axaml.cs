using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

using CryptoScanner.Core.Const;
using CryptoScanner.Core.Core;
using CryptoScanner.Emulator.Views;

namespace CryptoScanner.Emulator;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }


    /// <summary>
    /// Applies the scanner's dark/light/system theme choice (<c>Settings.General.Theme</c>) to the
    /// emulator. The live scanner does this in ScannerSession.Start; the emulator doesn't run that
    /// session, so without this call it would always stay on the default (system) variant and
    /// ignore the user's settings.json choice. Call after settings are loaded and again after the
    /// Configure dialog so a changed theme takes effect immediately.
    /// </summary>
    public static void ApplyThemeFromSettings()
    {
        if (Current == null)
            return;

        ThemeVariant chosen = GlobalData.Settings.General.Theme switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };

        if (Current.RequestedThemeVariant != chosen)
            Current.RequestedThemeVariant = chosen;
    }


    public override void OnFrameworkInitializationCompleted()
    {
        // Register the DI container before any window is built. SecureStringConverter (used
        // by SaveConfiguration when settings.json contains credentials) reaches into
        // GlobalData.Services on its very first construction — without a registered
        // IStringProtectorService its ctor throws TargetInvocationException deep inside the
        // System.Text.Json type-info pipeline.
        GlobalData.Services = EmulatorServices.Build();

        // Register the analyzer strategy plugins (Vbs, Bre, StoRsi) exactly like the live
        // scanner does in its App.axaml.cs. Must happen once, before EmulatorBootstrap runs:
        // the bootstrap restores the plugin settings from settings.json and builds the
        // strategy index from PluginManager.LoadedPlugins.
        Analyzers.AnalyzerRegistration.RegisterAll();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Two-stage startup:
            // 1. SetupWindow asks for data folder + exchange (DB doesn't exist yet, so the
            //    exchange combo is fed from the static seed list in CryptoDatabase).
            // 2. On OK: apply the folder, optionally seed settings.json from the live scanner,
            //    run EmulatorBootstrap (DB + LoadExchanges/Symbols/Settings + strategy index),
            //    then swap in the MainWindow.
            //    On Cancel: shut down the application.
            var setup = new SetupWindow();
            setup.Closed += async (_, _) => await OnSetupClosed(desktop, setup);
            desktop.MainWindow = setup;
        }
        base.OnFrameworkInitializationCompleted();
    }


    private static async Task OnSetupClosed(IClassicDesktopStyleApplicationLifetime desktop, SetupWindow setup)
    {
        if (!setup.ViewModel.Confirmed)
        {
            desktop.Shutdown();
            return;
        }

        // 1. Apply the chosen data folder. The dialog only confirms after DataFolderLock claimed
        //    it (see SetupWindowViewModel.Ok), so nothing else is working in it.
        //    Everything that reads GlobalData.AppDataFolder
        //    after this point — DB connection, settings.json — points here.
        GlobalData.AppDataFolder = setup.ViewModel.DataFolder;
        Directory.CreateDirectory(GlobalData.AppDataFolder);

        // 1b. Apply the candle folder. When left empty, CandleDatabase falls back to AppDataFolder.
        GlobalData.CandleDataFolder = setup.ViewModel.CandleFolder;
        if (!string.IsNullOrWhiteSpace(GlobalData.CandleDataFolder))
            Directory.CreateDirectory(GlobalData.CandleDataFolder);

        // 2. Logging must be initialised AFTER AppDataFolder is known (the NLog files land in that
        //    folder's Log subdirectory) but BEFORE Bootstrap runs so its first AddTextToLogTab
        //    calls already write to file and the in-app Log tab. Same NLog setup as the scanner:
        //    a default log, an error log, and (in DEBUG) a Trace log. GlobalData.AddTextToLogTab
        //    writes to NLog itself — independently of the UI Log tab — so those lines (bootstrap,
        //    runs, the Timing line, the per-run log) always land on disk. That used to be the job
        //    of EmulatorLogBridge, which is why the bridge no longer exists.
        ScannerLog.InitializeLogging(true);

        // 3. Seed settings.json from the live scanner if this is a fresh emulator folder.
        //    Keeps the same convention as before; only the call site moved out of Program.cs.
        BootstrapFromLiveScanner();

        // 4. Initialise the data plumbing — DB, exchanges, intervals, settings, strategies,
        //    plus the per-exchange candle loads so LastCandleSynchronized is primed before
        //    the user clicks Fetch candles. The setup-chosen exchange wins.
        await EmulatorBootstrap.InitializeAsync(setup.ViewModel.SelectedExchange);

        // 4b. Apply the dark/light/system theme from settings.json now that settings are loaded.
        //     The live scanner does this in ScannerSession.Start, which the emulator never runs.
        ApplyThemeFromSettings();

        // 5. Now show the actual main window.
        var main = new MainWindow();
        desktop.MainWindow = main;
        main.Show();

        // Only now below the normal priority (it used to be the first line of Program.Main). The
        // start-up itself is short work the user waits for: at below normal it only got what the
        // live scanners left over, so an emulator started first was ready after the scanners
        // started later (05-12-2026). The runs come after this point, so they still give way.
        //LastFolderMemory.CreatePlatformService().LowerProcessPriority();
        // Since 01-01-2027 only once the window is drawn and the UI thread is idle: Show() returns before
        // the first layout and render, so those still ran below normal. With three scanners starting at
        // the same time and a build running, the Results tab then took 38 seconds instead of 5.
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => LastFolderMemory.CreatePlatformService().LowerProcessPriority(),
            Avalonia.Threading.DispatcherPriority.ContextIdle);

        // Signal readiness. Logged AFTER the MainWindow exists so the LogTabViewModel (which
        // subscribes in its constructor) is already hooked and shows it; the file log captures
        // it too. Tells the user bootstrap finished and the app is ready for input.
        string candleInfo = string.IsNullOrWhiteSpace(GlobalData.CandleDataFolder)
            ? "" : $", candle folder {GlobalData.CandleDataFolder}";
        GlobalData.AddTextToLogTab($"Emulator ready — exchange {GlobalData.ActiveExchange?.Name}, data folder {GlobalData.AppDataFolder}{candleInfo}");
    }


    /// <summary>
    /// Re-shows the SetupWindow from the running MainWindow so the user can pick a different
    /// data folder / exchange without restarting the application. On OK the current MainWindow
    /// is replaced by a fresh one backed by a new bootstrap; on Cancel nothing changes.
    /// Called from <see cref="ViewModels.MainWindowViewModel.ChangeDatabaseCommand"/>.
    /// </summary>
    public static async Task SwitchDatabaseAsync(Window currentMainWindow)
    {
        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        var setup = new SetupWindow();
        await setup.ShowDialog(currentMainWindow);

        if (!setup.ViewModel.Confirmed)
            return;

        // The claim on the new folder was taken by the dialog itself; the old one is released only
        // when that succeeded, so a refused folder never gets this far.
        // The old window's shutdown checkpoint while AppDataFolder still points at its database: it is
        // closed only after the new window is shown below, when the folder already changed (31-10-2026).
        if (currentMainWindow is MainWindow oldMain)
            oldMain.CheckpointBeforeDatabaseSwitch();

        // Apply the new folder + exchange exactly like the first-time startup path.
        GlobalData.AppDataFolder = setup.ViewModel.DataFolder;
        Directory.CreateDirectory(GlobalData.AppDataFolder);

        GlobalData.CandleDataFolder = setup.ViewModel.CandleFolder;
        if (!string.IsNullOrWhiteSpace(GlobalData.CandleDataFolder))
            Directory.CreateDirectory(GlobalData.CandleDataFolder);

        BootstrapFromLiveScanner();
        await EmulatorBootstrap.InitializeAsync(setup.ViewModel.SelectedExchange);
        ApplyThemeFromSettings();

        // Swap the MainWindow: create the new one first, assign it as the lifetime's
        // MainWindow, show it, then close the old one.
        var main = new MainWindow();
        desktop.MainWindow = main;
        main.Show();
        currentMainWindow.Close();

        string candleInfo2 = string.IsNullOrWhiteSpace(GlobalData.CandleDataFolder)
            ? "" : $", candle folder {GlobalData.CandleDataFolder}";
        GlobalData.AddTextToLogTab($"Emulator ready — exchange {GlobalData.ActiveExchange?.Name}, data folder {GlobalData.AppDataFolder}{candleInfo2}");
    }


    /// <summary>
    /// One-time copy of the live scanner's CryptoScanBot-settings.json into the emulator
    /// folder when the emulator has no settings file yet. The live folder is the parent of
    /// the emulator folder by convention (..\CryptoScanBot\Emulator → ..\CryptoScanBot).
    /// No-op if the user picked a folder that doesn't fit the convention or the live folder
    /// has no settings — the emulator then starts fresh and the user fills in the dialog.
    /// </summary>
    private static void BootstrapFromLiveScanner()
    {
        string filename = $"{Constants.AppName}-settings.json";
        string emulatorSettings = Path.Combine(GlobalData.AppDataFolder, filename);
        if (File.Exists(emulatorSettings))
            return;

        string? liveFolder = Path.GetDirectoryName(GlobalData.AppDataFolder);
        if (string.IsNullOrEmpty(liveFolder))
            return;

        string liveSettings = Path.Combine(liveFolder, filename);
        if (!File.Exists(liveSettings))
            return;

        try
        {
            File.Copy(liveSettings, emulatorSettings);
        }
        catch
        {
            // Non-fatal: emulator simply starts with default settings.
        }
    }
}
