using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Const;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Helpers;
using CryptoScanner.Core.Messages;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Telegram;
using CryptoScanner.Core.Trader;
using CryptoScanner.Core.Zones;

using System.Text.RegularExpressions;
using System.Timers;

namespace CryptoScanner.Core.Services;


public class ScannerSession : IScannerSession
{
    private bool IsStarted { get; set; } = false;
    private bool IsStartedBefore { get; set; } = false;
    private bool IsStopInProgress { get; set; } = false;

    // Timer voor het verversen van de exchange symbols (en bijbehorende volume enzovoort)
    private readonly System.Timers.Timer TimerGetExchangeInfoAndCandles = new() { Enabled = false };
    // Iedere x uren de candles bewaren (anders veel achterstand bij crash)
    private readonly System.Timers.Timer TimerSaveCandleData = new() { Enabled = false };
    // Draaien de streams nog steeds, check + restart indien het een duwtje nodig heeft
    private readonly System.Timers.Timer TimerCheckDataStream = new() { Enabled = false };
    // Vervolg van check, herstel actie in de vorm van exchangeinfo + achterstand candles inhalen
    private readonly System.Timers.Timer TimerRestartStreams = new() { Enabled = false };

    // Heart beat to make blue tooth speakers awake
    private readonly System.Timers.Timer TimerSoundHeartBeat = new() { Enabled = false };

    // Voor het geval de user ticker het laat afwaten controleren we de posities ook 1x per uur
    private readonly System.Timers.Timer TimerCheckPositions = new() { Enabled = false };

    // The barometer is market breadth over the full symbol pool of a quote. It used to be
    // recalculated from the Avalonia dashboard viewmodel, which meant any other host (Photino,
    // Web) never got a barometer at all — and SignalExecute rejects every signal when
    // PriceBarometer has no value ("Barometer x not calculated"). Recalculating it here makes
    // it host independent. BarometerTools.ExecuteAsync() is guarded by its own Monitor.TryEnter,
    // so an overlapping call from the dashboard simply returns instead of doing double work.
    private readonly System.Timers.Timer TimerBarometer = new() { Enabled = false };

    // Writes the daily capital history the growth chart on the dashboard is drawn from. The work
    // itself happens once a day; this only checks whether the day already has a snapshot, which is
    // a comparison of two dates. See AssetSnapshotTools.
    private readonly System.Timers.Timer TimerAssetSnapshot = new() { Enabled = false };

    // Periodiek de strategy performance herberekenen (adaptieve feedback)
    //private readonly System.Timers.Timer TimerCheckStrategyPerformance = new() { Enabled = false };

    // Exchange events
    private AddTextEvent ConnectionWasLostEvent { get; set; }
    private AddTextEvent ConnectionWasRestoredEvent { get; set; }

    // The data loading started by Start(). StopAsync has to wait for it before anything is torn down
    // or reconfigured: on a cold start it runs for minutes (symbols, candle history, subscriptions)
    // and it works on statics that the configuration screen replaces the moment another exchange is
    // chosen. Letting it run on made the loading of the previous exchange finish its work on the new
    // one - it subscribed the new exchange's ticker to the old exchange's symbols, after which the
    // real start found that ticker "already started" and nothing was ever fetched.
    private Task? LoadDataTask { get; set; }

    // Upper bound for that wait. The loading checks the cancellation token between its steps, so it
    // normally ends within a second; this only prevents a hang when a call in flight ignores the token.
    private static readonly TimeSpan LoadDataStopTimeout = TimeSpan.FromSeconds(30);


    public ScannerSession()
    {
        TimerCheckPositions.Elapsed += TimerCheckPositions_Tick;
        TimerBarometer.Elapsed += TimerBarometer_Tick;
        TimerAssetSnapshot.Elapsed += TimerAssetSnapshot_Tick;
        TimerCheckDataStream.Elapsed += TimerCheckDataStream_Tick;
        TimerRestartStreams.Elapsed += TimerRestartStreams_Tick;
        TimerSoundHeartBeat.Elapsed += TimerHeartBeath_Tick;

        TimerSaveCandleData.Elapsed += TimerSaveCandleData_Tick;
        //TimerCheckStrategyPerformance.Elapsed += TimerCheckStrategyPerformance_Tick;

        ConnectionWasLostEvent += new AddTextEvent(ConnectionWasLostEvent_Tick);
        ConnectionWasRestoredEvent += new AddTextEvent(ConnectionWasRestoredEvent_Tick);

        TimerGetExchangeInfoAndCandles.Elapsed += TimerGetExchangeInfoAndCandles_Tick;
        GlobalData.SetCandleTimerEnableEvent += new SetCandleTimerEnable(SetCandleTimerEnableHandler);
    }

    public void AfterStartup()
    {
        System.Diagnostics.Debug.WriteLine($"ScannerSession.AfterStarup");

        // Database initialization + load some basic objects
        Directory.CreateDirectory(GlobalData.AppDataFolder);
        CryptoDatabase.SetDatabaseDefaults();
        GlobalData.LoadExchanges();
        GlobalData.LoadIntervals();

        // A data folder without a settings file is a new installation (or a new folder given with -f).
        // Nobody has chosen its exchange yet: the one in SettingsGeneral is only a default.
        bool newInstallation = !File.Exists(Path.Combine(GlobalData.AppDataFolder, $"{Constants.AppName}-settings.json"));

        // Load settings and combine with the application parameters (-e ExchangeName)
        GlobalData.LoadConfiguration();
        PickupExchangeFromParameter(newInstallation);

        // Without -e the user picks the exchange; the host asks before it starts anything
        // (ApplyConfigurationAsync, Start), see ChooseExchange.
        GlobalData.ExchangeChoicePending = newInstallation && ApplicationParams.Options!.ExchangeName == null;
    }

    private static void PickupExchangeFromParameter(bool newInstallation)
    {
        // Pick the exchange from the application parameters (-e exchangename) if present
        // Initialize the exchange name, otherwise we take the exchange from the settings
        string? exchangeName = ApplicationParams.Options!.ExchangeName;
        if (exchangeName != null)
        {
            // People forget to use the right casing, and a shortcut made before 27-08-2026 still says
            // "<exchange> Futures" where the market is now called "<exchange> Perpetual"
            exchangeName = GlobalData.FixLegacyExchangeName(exchangeName.Trim());
            string? found = GlobalData.ExchangeListName.Values.Where(x => x.Name.Equals(exchangeName, StringComparison.CurrentCultureIgnoreCase)).SingleOrDefault()?.Name;

            // An unknown name used to be lowercased and written into the settings anyway. That did
            // three unpleasant things at once: ApplyConfigurationAsync threw "Exchange x does not
            // exist" as an unhandled thread exception, the screens then crashed on the null
            // ActiveExchange (PositionOpenGridViewModel.LoadOpenPositions), and the bad name was
            // saved to the settings file, so the next start was broken as well - without the -e.
            // Seen on 15-08-2026 with -e "Coinbase Perpetual", which is simply not implemented (only
            // Coinbase Spot is). Refuse here, where the name is still the user's typo, and say
            // which names DO exist.
            if (found == null)
            {
                string known = string.Join(", ", GlobalData.ExchangeListName.Values.Select(x => x.Name).Order());
                throw new Exception($"Exchange \"{exchangeName}\" (parameter -e) does not exist. Known exchanges: {known}");
            }

            GlobalData.Settings.General.ExchangeName = found;
        }
    }

    public void ChooseExchange(string exchangeName)
    {
        if (!GlobalData.ExchangeListName.TryGetValue(exchangeName, out Model.CryptoExchange? exchange))
        {
            string known = string.Join(", ", GlobalData.ExchangeListName.Values.Select(x => x.Name).Order());
            throw new ArgumentException($"Exchange \"{exchangeName}\" does not exist. Known exchanges: {known}");
        }

        GlobalData.Settings.General.ExchangeName = exchange.Name;
        GlobalData.ExchangeChoicePending = false;
        GlobalData.AddTextToLogTab($"New installation, exchange {exchange.Name} chosen");

        // Written right away and not only at the shutdown: a scanner that never gets that far would
        // otherwise ask the same question again on its next start
        try
        {
            GlobalData.SaveConfiguration();
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "ChooseExchange(SaveConfiguration)");
        }
    }

    public async Task ApplyConfigurationAsync(bool loadSymbols)
    {
        System.Diagnostics.Debug.WriteLine($"ScannerSession.ApplySettings");

        // Initialize the active exchange
        var currentExchange = GlobalData.ActiveExchange;
        if (GlobalData.ExchangeListName.TryGetValue(GlobalData.Settings.General.ExchangeName, out Model.CryptoExchange? activeExchange))
            GlobalData.ActiveExchange = activeExchange;
        else
            throw new Exception($"Exchange {GlobalData.Settings.General.ExchangeName} does not exist");

        // Initialize the exchange defaults (once), or when it has changed
        if (currentExchange != GlobalData.ActiveExchange)
        {
            GlobalData.ActiveExchange!.GetApiInstance().ExchangeDefaults();

            // The quotes and the default paper assets of this exchange (since 31-10-2026 kept per
            // exchange in the database). An exchange without any quote gets its default quote, as an
            // active one - "no quote rows", not "no active quote": switching every quote off on purpose
            // has to stay that way.
            if (ExchangeSettingsStore.Activate(GlobalData.ActiveExchange!))
                ExchangeSettingsStore.AddDefaultQuote();
        }


        //// Add a default quote if needed
        //string? defaultQuote = ExchangeBase.ExchangeOptions.DefaultQuote;
        //// strange default //if (string.IsNullOrEmpty(defaultQuote)) //    defaultQuote = "USDT";
        //if (!string.IsNullOrEmpty(defaultQuote) && !GlobalData.Settings.QuoteCoins.ContainsKey(defaultQuote))
        //{
        //    CryptoQuoteData defaultQuoteData = GlobalData.AddQuoteData(defaultQuote);
        //    defaultQuoteData.FetchCandles = true;
        //    // The boundary comes from the exchange itself: what counts as a tradable 24 hour volume on
        //    // Binance leaves nothing at all on a small exchange like HyperLiquid. Only applies to a quote
        //    // the settings have never seen, so an existing (user adjusted) value is never overwritten.
        //    defaultQuoteData.MinimalVolume = ExchangeBase.ExchangeOptions.MinimalVolume;
        //}
        //if (GlobalData.ActiveExchange!.SymbolListName.Count == 0)
        //    GlobalData.LoadSymbols(); // need this for the information dashboard (needs refactoring, todo)

        // ????? Do we need this, it looks like a lot of work in Avalonia...
        //if ((GlobalData.Settings.General.FontSizeNew != Font.Size) || (GlobalData.Settings.General.FontNameNew.Equals(Font.Name)))
        //{
        //    Font = new System.Drawing.Font(GlobalData.Settings.General.FontNameNew, GlobalData.Settings.General.FontSizeNew,
        //        System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Point, ((byte)(0)));

        //    dashBoardControl1.Font = Font;
        //}

        PluginManager.RestoreSettings(GlobalData.Settings.Signal.AnalyzerSettings);
        GlobalData.IndexStrategySettings();
        TradingConfig.IndexStrategyInternally();
        TradingConfig.InitWhiteAndBlackListSettings();

        SignalPrepare.Prepare();
        SignalExecute.Prepare();

        // Report enabled strategies that can never signal (plugin missing from this build, stale
        // settings entry). Silent in the healthy case.
        Signal.Indicators.StrategyDiagnostics.Report();

        SetTimerDefaults();

        // Change theme if needed
        GlobalData.SetTheme?.Invoke(GlobalData.Settings.General.Theme ?? "Default");

        SetApplicationTitle();
        GlobalData.SetIcon?.Invoke();

        if (loadSymbols)
        {
            // Positions will be loaded later
            GlobalData.LoadAssets(); // not sure if we need this (papertrading perhaps?)
            GlobalData.LoadSymbols(); // need to load these before the tickers are created
            GlobalData.SendMvvmMessage(new SymbolsHaveChangedMessage());
        }

        // Restart Telegram if token changed
        if (!GlobalData.Telegram.Enabled)
        {
            // Switching Telegram off stops the bot. The remembered token has to go as well: it is what
            // the comparison below looks at, so leaving it there would make an unchanged token compare
            // equal and the bot would never come back when Telegram is switched on again.
            await ThreadTelegramBot.StopAsync();
            ThreadTelegramBot.Token = "";
            ThreadTelegramBot.ChatId = "";
        }
        else if (GlobalData.Telegram.Token != ThreadTelegramBot.Token || GlobalData.Telegram.ChatId != ThreadTelegramBot.ChatId)
            await ThreadTelegramBot.Start(GlobalData.Telegram.Token, GlobalData.Telegram.ChatId);
        //ThreadTelegramBot.ChatId = GlobalData.Telegram.ChatId;
    }


    private static void SetApplicationTitle()
    {
        GlobalData.SetTitle?.Invoke(GlobalData.ApplicationTitle);
    }



    public bool Start(int delay)
    {
        //GlobalData.AddTextToLogTab("Debug: ScannerSession.Start");
        ScannerLog.Logger.Trace($"ScannerSession.Starting");

        // StopAsync clears IsStarted only in its finally block, so a stop that is still running leaves
        // the flag set. Falling through the guard below without saying anything made the caller report
        // a successful start while the stop tore the session down a moment later, which left the
        // scanner silent until the application was restarted (seen after a sleep: the candle save of
        // the suspend was frozen by the system and finished after the resume had already run).
        if (IsStopInProgress)
        {
            ScannerLog.Logger.Trace($"ScannerSession.Start refused, a stop is still in progress");
            GlobalData.AddTextToLogTab("Scanner not started: the previous shutdown is still running");
            return false;
        }

        if (!IsStarted)
        {
            try
            {
                GlobalData.ApplicationStatus = CryptoApplicationStatus.Initializing;

                ExchangeBase.CancellationTokenSource = new();
                ExchangeBase.CancellationToken = ExchangeBase.CancellationTokenSource.Token;

                GlobalData.ThreadSaveObjects = new ThreadSaveObjects();
                GlobalData.ThreadMonitorCandle = new ThreadMonitorCandle();
                GlobalData.ThreadMonitorOrder = new ThreadMonitorOrder();
                GlobalData.ThreadCheckPosition = new ThreadCheckFinishedPosition();
                GlobalData.ThreadZoneCalculate = new ZoneThreadCalculate();

                //if (GlobalData.TradingApi.Key != "")
                //    _ = ExchangeBase.UserTicker!.StartAsync();
                // Vanuit hybernate wachten ivm netwerk verbindingen..
                if (delay > 0)
                    Thread.Sleep(delay);

                // De task start "traag" en dan heeft ie de nieuwe true te pakken
                bool checkPositions = IsStartedBefore;
                LoadDataTask = Task.Run(async () => { await ThreadLoadData.ExecuteAsync(checkPositions); });
            }
            finally
            {
                IsStarted = true;
                IsStartedBefore = true;
            }
        }
        ScannerLog.Logger.Trace($"ScannerSession.Started");
        return true;
    }


    public async Task StopAsync()
    {
        ScannerLog.Logger.Trace($"ScannerSession.Stopping");
        if (IsStarted && !IsStopInProgress)
        {
            IsStopInProgress = true;
            GlobalData.ApplicationStatus = CryptoApplicationStatus.Initializing;
            try
            {
                TimerCheckPositions.Enabled = false;
                TimerBarometer.Enabled = false;
                TimerAssetSnapshot.Enabled = false;
                TimerCheckDataStream.Enabled = false;
                TimerRestartStreams.Enabled = false;
                TimerSoundHeartBeat.Enabled = false;
                TimerGetExchangeInfoAndCandles.Enabled = false;
                TimerSaveCandleData.Enabled = false;
                //TimerCheckStrategyPerformance.Enabled = false;

                ScannerLog.Logger.Trace($"Debug: Request for ticker cancel");
                ExchangeBase.CancellationTokenSource.Cancel();

                // First let the data loading of this session end (see LoadDataTask). Everything below
                // stops threads and saves candles that the loading is still writing to, and the caller
                // (the configuration screen) activates another exchange the moment this method returns.
                await WaitForLoadDataAsync().ConfigureAwait(false);

                Task task;
                List<Task> taskList = [];

                task = Task.Run(ThreadTelegramBot.Stop);
                taskList.Add(task);

                task = Task.Run(() => { GlobalData.ThreadSaveObjects?.Stop(); });
                taskList.Add(task);

                task = Task.Run(() => { GlobalData.ThreadMonitorCandle?.Stop(); });
                taskList.Add(task);

                //GlobalData.ThreadMonitorOrder?.Stop();
                task = Task.Run(() => { GlobalData.ThreadMonitorOrder?.Stop(); });
                taskList.Add(task);

                //GlobalData.ThreadDoubleCheckPosition?.Stop();
                task = Task.Run(() => { GlobalData.ThreadCheckPosition?.Stop(); });
                taskList.Add(task);

                task = Task.Run(() => { GlobalData.ThreadZoneCalculate?.Stop(); });
                taskList.Add(task);

                //if (ExchangeBase.UserTicker != null && !GlobalData.ApplicationIsClosing)
                //{
                //    task = Task.Run(async () => { await ExchangeBase.UserTicker.StopAsync(); });
                //    taskList.Add(task);
                //}

                if (ExchangeBase.KLineTicker != null && !GlobalData.ApplicationIsClosing)
                {
                    //await ExchangeHelper.KLineTicker?.StopAsync();
                    task = Task.Run(async () => { await ExchangeBase.KLineTicker.StopAsync(); });
                    taskList.Add(task);
                }

                //if (ExchangeBase.PriceTicker != null && !GlobalData.ApplicationIsClosing)
                //{
                //    //await ExchangeHelper.PriceTicker?.Stop();
                //    task = Task.Run(() => { ExchangeBase.PriceTicker?.StopAsync(); });
                //    taskList.Add(task);
                //}

                //task = Task.Run(DataStore.SaveCandlesAsync);
                task = Task.Run(CandleDatabase.SaveCandlesAsync);
                taskList.Add(task);

                await Task.WhenAll(taskList).ConfigureAwait(false);

                // On application close the timers are no longer needed; disposing them releases
                // the threadpool callbacks that would otherwise keep the process alive
                if (GlobalData.ApplicationIsClosing)
                {
                    TimerCheckPositions.Dispose();
                    TimerBarometer.Dispose();
                    TimerAssetSnapshot.Dispose();
                    TimerCheckDataStream.Dispose();
                    TimerRestartStreams.Dispose();
                    TimerSoundHeartBeat.Dispose();
                    TimerGetExchangeInfoAndCandles.Dispose();
                    TimerSaveCandleData.Dispose();
                }
            }
            finally
            {
                IsStopInProgress = false;
                IsStarted = false;
            }
        }
        ScannerLog.Logger.Trace($"ScannerSession.Stopped");
    }


    /// <summary>
    /// Wait for the data loading of this session, after its cancellation was requested. Never throws:
    /// a failed or cancelled loading is not a reason to abort the shutdown.
    /// </summary>
    private async Task WaitForLoadDataAsync()
    {
        Task? loadDataTask = LoadDataTask;
        if (loadDataTask == null || loadDataTask.IsCompleted)
            return;

        ScannerLog.Logger.Trace($"ScannerSession.Stopping: waiting for the data loading to finish");
        Task finished = await Task.WhenAny(loadDataTask, Task.Delay(LoadDataStopTimeout)).ConfigureAwait(false);
        if (finished != loadDataTask)
        {
            GlobalData.AddTextToLogTab($"The data loading did not stop within {LoadDataStopTimeout.TotalSeconds:N0} seconds, continuing anyway");
            return;
        }

        try
        {
            // Observe the outcome so a failed loading does not surface as an unobserved task exception
            await loadDataTask.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Trace($"ScannerSession.Stopping: the data loading ended with {error.Message}");
        }
    }


    // How often the candle database is saved and cleaned up
    private const int SaveCandleDataIntervalSeconds = 1 * 60 * 60; // 1 hour

    private async void TimerSaveCandleData_Tick(object? sender, EventArgs? e)
    {
        // The first tick is deliberately half an interval early (see SetTimerDefaults) so this
        // housekeeping does not run in the same second as TimerGetExchangeInfoAndCandles. From here
        // on the period is the configured one again.
        TimerSaveCandleData.InitTimerInterval(SaveCandleDataIntervalSeconds);

        // Save the candles each x hours..
        //await DataStore.SaveCandlesAsync();
        await CandleDatabase.SaveCandlesAsync();

        // Hourly cleanup of the experimental SQLite candle store. Independent of the file
        // save above — even if the .compressed save fails this still runs so the DB does
        // not grow without bound. CandleDatabase has its own try/catch per symbol.
        await CandleDatabase.CleanCandlesAsync();

        // After the DB cleanup, sweep the exchange/quote folders for leftover .compressed
        // files of symbols that are dormant, below volume threshold, or no longer listed.
        await DataStore.CleanOrphanCandleFilesAsync();
    }

    public void SetTimerDefaults()
    {
        TimerCheckDataStream.InitTimerInterval(5 * 60); // 5 minutes

        // Restart data stream's every day
        TimerRestartStreams.InitTimerInterval(24 * 60 * 60); // 24 hours

        // Bewaar de candle data iedere x uur
        // Started at half the interval so the first save does not land in the same second as the
        // exchange info + candle refresh below (both are one hour and both start here, which had
        // the database save, the cleanup, the symbol refresh and the resubscribe all run at once).
        // TimerSaveCandleData_Tick restores the full interval on its first tick.
        TimerSaveCandleData.InitTimerInterval(SaveCandleDataIntervalSeconds / 2);

        // Controleer de posities (fix probleem user ticker)
        TimerCheckPositions.InitTimerInterval(1 * 60 * 60); // 1 hours

        // The barometer produces one value per minute, so recalculating every 30 seconds keeps
        // it at most one candle behind without doing meaningful extra work (the internal
        // bookkeeping only iterates the candles that were not calculated yet).
        TimerBarometer.InitTimerInterval(30);

        // A snapshot per calendar day, so checking every minute puts the first one of a day at most
        // a minute past midnight.
        TimerAssetSnapshot.InitTimerInterval(60);

        // Interval voor het ophalen van de exchange info (delisted coins) + bijwerken candles
        TimerGetExchangeInfoAndCandles.InitTimerInterval(GlobalData.Settings.General.GetCandleInterval * 60);

        TimerSoundHeartBeat.InitTimerInterval(GlobalData.Settings.General.SoundHeartBeatMinutes * 60);

        // Herbereken strategy performance elke 15 minuten
        //TimerCheckStrategyPerformance.InitTimerInterval(15 * 60);
    }


    public void ScheduleRefresh()
    {
        // Asked for from outside (a settings change, or the user), so it must not be called off by
        // the check in TimerRestartStreams_Tick.
        _restartRequestedByDataStreamCheck = false;
        TimerRestartStreams.InitTimerInterval(1 * 5);
    }


    private async void TimerHeartBeath_Tick(object? sender, EventArgs? e)
    {
        GlobalData.PlaySomeMusic(GlobalData.Settings.General.SoundHeartBeat);
    }


    private void TimerAssetSnapshot_Tick(object? sender, EventArgs? e)
    {
        if (GlobalData.ApplicationStatus != CryptoApplicationStatus.Running)
            return;
        if (GlobalData.ActiveExchange == null)
            return;

        // The emulator takes its own snapshots, on emulator time and tagged with the run (see
        // ReplayRunner). Letting this timer join in would write a second snapshot for the same day
        // from a background thread, halfway through a replay.
        if (GlobalData.IsEmulatorMode)
            return;

        try
        {
            AssetSnapshotTools.CaptureIfDue(GlobalData.ActiveExchange);
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "TimerAssetSnapshot");
        }
    }


    private void TimerBarometer_Tick(object? sender, EventArgs? e)
    {
        // The emulator replays a handful of symbols; a barometer over that subset is meaningless
        // (BarometerHelper treats a missing barometer as neutral in emulator mode).
        if (GlobalData.IsEmulatorMode || GlobalData.ApplicationIsClosing)
            return;
        if (GlobalData.ApplicationStatus != CryptoApplicationStatus.Running)
            return;

        Task.Run(() =>
        {
            try
            {
                BarometerTools barometerTools = new();
                barometerTools.ExecuteAsync();
                GlobalData.SendMvvmMessage(new BarometerRefreshMessage());
            }
            catch (Exception error)
            {
                ScannerLog.Logger.Error(error, "TimerBarometer");
            }
        });
    }


    private async void TimerRestartStreams_Tick(object? sender, EventArgs? e)
    {
        // A restart that the data-stream check scheduled is worth asking about again: the library
        // reconnects on its own, so by now the subscriptions can be delivering while the timer is
        // still on its way. On 04-09-2026 all six Okx connections were back at 12:56:04 and the
        // restart fired at 12:56:14, costing a save, a reload, a resubscribe and half a minute
        // without data for nothing. A refresh asked for through ScheduleRefresh is never cancelled
        // here - that one is not about a stalled ticker.
        if (_restartRequestedByDataStreamCheck)
        {
            _restartRequestedByDataStreamCheck = false;
            if (ExchangeBase.KLineTicker != null && !ExchangeBase.KLineTicker.NeedsRestart())
            {
                _dataStreamProblemCount = 0;
                TimerRestartStreams.InitTimerInterval(24 * 60 * 60);
                GlobalData.AddTextToLogTab("ScannerSession.Restart cancelled — every subscription is delivering again");
                return;
            }
        }

        // The counter counts CONSECUTIVE failing checks, and a restart is the answer to them - so it
        // starts at zero afterwards. Without this it kept its old value, and the first check during
        // the next outage was already "check 3": a full restart straight away instead of the cheap
        // attempt to restart the affected subscriptions first.
        _dataStreamProblemCount = 0;

        GlobalData.AddTextToLogTab("ScannerSession.Restart");
        GlobalData.AddTextToTelegram("ScannerSession.Restart", CryptoTelegramCategory.System);

        TimerRestartStreams.Enabled = false;
        TimerCheckDataStream.Enabled = false;
        //GlobalData.ApplicationStatus = CryptoApplicationStatus.AppStatusExiting;
        //GlobalData.ApplicationStatus = CryptoApplicationStatus.Initializing;
        //try
        //{
        //CloseScannerSession().Wait();
        await Task.Run(StopAsync).ConfigureAwait(false);   //.Wait();
        Start(5000);
        //}
        //finally
        //{
        //lastCandlesKLineCount = 0;
        //TimerCheckDataStream.InitTimerInterval(5 * 60); // reset interval (back to 5m)
        //TimerRestartStreams.InitTimerInterval(4 * 60 * 60); // reset interval (back to 4h)
        //}
    }


    private async void TimerCheckPositions_Tick(object? sender, EventArgs? e)
    {
        if (TimerCheckPositions.Enabled)
        {
            await TradeTools.CheckOpenPositions();
        }

        // Daarnaast gaarne een controle op de user ticker en een herstart van de user ticker indien deze oproblemen heeft gehad
        //if (ExchangeHelper.UserData.NeedsRestart())
        //{
        //    //?
        //}
    }

    // Number of consecutive checks that found a stalled ticker. Restarting the whole scanner session is
    // a heavy hammer for a single inactive subscription, so the first attempt only restarts the affected
    // subscriptions and the session restart is kept as the fallback.
    private int _dataStreamProblemCount = 0;

    // True when the restart was scheduled by the check above rather than asked for through
    // ScheduleRefresh (a settings change, or the user). Only that kind may be called off when the
    // subscriptions turn out to be delivering again by the time the timer fires.
    private bool _restartRequestedByDataStreamCheck = false;

    private void TimerCheckDataStream_Tick(object? sender, EventArgs? e)
    {
        if (ExchangeBase.KLineTicker != null)
        {
            if (ExchangeBase.KLineTicker.NeedsRestart())
            {
                _dataStreamProblemCount++;
                GlobalData.AddTextToLogTab($"One of {ExchangeBase.KLineTicker.TickerType} tickers has stopped (check {_dataStreamProblemCount})");

                // First try to restart only the subscriptions that reported a problem
                //
                // Twice, since 29-12-2026. When some of them cannot connect during the first round, the
                // next check (30 seconds later) used to go straight to a restart of the whole session.
                // HyperLiquid Perpetual 24-12-2026 08:55: 12 of 16 came back in the round, 4 did not, and
                // everything was torn down for those 4. The second round only takes the ones still failing.
                if (_dataStreamProblemCount < 3)
                {
                    Task.Run(async () =>
                    {
                        await ExchangeBase.KLineTicker.CheckSubscriptions();

                        // A round can land in the middle of the outage: CheckSubscriptions then stops
                        // the subscriptions and cannot start them again, and nothing happens until the
                        // next check five minutes later. That is what made the Okx outage of 04-09-2026
                        // last 8 minutes 47 seconds - the round hit at 12:43:30, fifteen seconds before
                        // the network was back, and the next check was at 12:48:30. Binance and
                        // HyperLiquid needed no round at all and were back in 2,5 minutes on their own.
                        // Asking again after 30 seconds costs one extra check and catches exactly this.
                        //
                        // The same when the round left a subscription alone because its connection
                        // had only just dropped (HasReconnectingSubscriptions is set by the
                        // NeedsRestart call in front of it).
                        if (ExchangeBase.KLineTicker != null
                            && (ExchangeBase.KLineTicker.NeedsRestart() || ExchangeBase.KLineTicker.HasReconnectingSubscriptions))
                            TimerCheckDataStream.InitTimerInterval(30);
                    });
                    return;
                }

                // That did not help, schedule a restart of the streams in 1m max
                if (!TimerRestartStreams.Enabled || TimerRestartStreams.Interval > 60 * 1000)
                {
                    _restartRequestedByDataStreamCheck = true;
                    TimerRestartStreams.InitTimerInterval(1 * 60);
                }
            }
            else
            {
                _dataStreamProblemCount = 0;

                // A connection that dropped less than a minute ago is left to the package, which
                // normally has it back within seconds (Subscription.ConnectionLossGracePeriod). It
                // does not count as a problem, but five minutes is too long to wait for the answer:
                // look again after 30 seconds until it is either back or old enough to be restarted.
                if (ExchangeBase.KLineTicker.HasReconnectingSubscriptions)
                {
                    if (TimerCheckDataStream.Interval != 30 * 1000)
                        TimerCheckDataStream.InitTimerInterval(30);
                }
                else
                {
                    // Back to the normal rhythm after a shortened check (see above)
                    if (TimerCheckDataStream.Interval < 5 * 60 * 1000)
                        TimerCheckDataStream.InitTimerInterval(5 * 60);
                }

                // A single symbol that falls silent inside a living subscription is accepted on
                // purpose: a minute without a trade is filled flat, LastCandleSynchronized waits at
                // the first filled minute, and the hourly refresh asks the exchange for that stretch.
                // A delisted symbol leaves the subscriptions through the hourly symbol refresh
                // (Status 0). The per-symbol REST catch-up that used to run here (27-09-2026) was
                // built on a delisting mistaken for a dead stream and was removed on 11-10-2026.
            }
        }
    }


    public void ConnectionWasLost(string text)
    {
        ConnectionWasLostEvent?.Invoke(text);
    }

    private void ConnectionWasLostEvent_Tick(string text)
    {
        // Plan alvast een verversing omdat er een connection timeout was.
        // Dit kan een aantal berekeningen onderbroken hebben
        // (er komen een aantal reconnects, daarom circa 120 seconden)
        if (!TimerGetExchangeInfoAndCandles.Enabled) // anders krijg je 100 van die dingen achter elkaar
            TimerGetExchangeInfoAndCandles.InitTimerInterval(2 * 60);
    }


    // A reconnect shorter than this loses nothing worth a refresh cycle: the stream is back before the
    // minute it interrupted is even closed, and the flush of that minute happens afterwards anyway.
    // Below the boundary the refresh is left where it is - a full round is a REST call per symbol plus
    // a re-read of the whole instrument list. Coinbase spent 82 of those rounds in the night of
    // 16-08-2026 on reconnects that lasted half a second, and that is what ran into its rate limit.
    private static readonly TimeSpan MinimumDowntimeForRefresh = TimeSpan.FromSeconds(30);

    public void ConnectionWasRestored(string text, TimeSpan downtime)
    {
        if (downtime < MinimumDowntimeForRefresh)
            return;

        ConnectionWasRestoredEvent?.Invoke(text);
    }

    private void ConnectionWasRestoredEvent_Tick(string text)
    {
        // Pas de geplande verversing omdat er een connection timeout was.
        // Dit kan een aantal berekeningen onderbroken hebben
        // (er komen een aantal reconnects, daarom circa 30 seconden)
        //if (TimerGetExchangeInfoAndCandles.Enabled && TimerGetExchangeInfoAndCandles.Interval == 2 * 60) //?
        //    TimerGetExchangeInfoAndCandles.InitTimerInterval(30);
        //else if (!TimerGetExchangeInfoAndCandles.Enabled) // Anders krijg je diverse achter elkaar
        //    TimerGetExchangeInfoAndCandles.InitTimerInterval(30);
        TimerGetExchangeInfoAndCandles.InitTimerInterval(30);
    }

    private void SetCandleTimerEnableHandler(bool value)
    {
        if (value)
            TimerGetExchangeInfoAndCandles.InitTimerInterval(GlobalData.Settings.General.GetCandleInterval * 60);
        else
            TimerGetExchangeInfoAndCandles.InitTimerInterval(0); // disable
    }


    // Guards against a second refresh cycle starting while the previous one is still busy. Replaces
    // the old approach of switching the timer off during the refresh, which also restarted its
    // countdown afterwards and stretched the effective period far beyond the configured interval.
    private int _getExchangeInfoAndCandlesRunning = 0;

    // Set when the timer fired while a cycle was still running; the finishing cycle then reschedules
    // the timer on a short delay instead of letting the request wait a whole interval.
    private int _getExchangeInfoAndCandlesRequestedWhileRunning = 0;

    private void TimerGetExchangeInfoAndCandles_Tick(object? sender, EventArgs? e)
    {
        // Ophalen van candle candles bijwerken
        // Reschedule before doing any work so the next run is exactly one interval away from this one,
        // regardless of how long the refresh itself takes.
        int intervalMinutes = GlobalData.Settings.General.GetCandleInterval;
        TimerGetExchangeInfoAndCandles.InitTimerInterval(intervalMinutes * 60);
        GlobalData.AddTextToLogTab($"Next refresh of exchange info and candles at {GlobalData.Clock.UtcNow.AddMinutes(intervalMinutes).ToLocalTime():HH:mm:ss}");

        if (Interlocked.CompareExchange(ref _getExchangeInfoAndCandlesRunning, 1, 0) != 0)
        {
            // Not lost, only postponed: the running cycle asks again as soon as it is done (see the
            // finally below). Skipping outright meant that the refresh ConnectionWasLost schedules two
            // minutes after a drop fell away whenever the hourly cycle was still fetching, and the gap
            // that drop left was only closed a full interval later (doorlichting subscriptions 25-09-2026).
            Interlocked.Exchange(ref _getExchangeInfoAndCandlesRequestedWhileRunning, 1);
            GlobalData.AddTextToLogTab("Refresh of exchange info and candles is still running, repeating it right after");
            return;
        }

        // restart tickers if errors
        Task.Run(async () =>
        {
            try
            {
                var api = GlobalData.ActiveExchange!.GetApiInstance();

                await api.Symbol.GetSymbolsAsync();

                // Rebuild the per-quote index from the refreshed symbol table. The subscription
                // synchronisation and the barometer read that index, the candle fetch reads the
                // table itself; without this a coin listed after startup was fetched every hour
                // but never subscribed (Okx Perpetual, night of 02/03-09-2026). The message that
                // tells the grids to rebuild is sent once, below, after the volume decisions.
                ThreadLoadData.IndexQuoteDataSymbols(GlobalData.ActiveExchange!, notifyUserInterface: false);

                // A symbol that went to status 0 above gets no candles any more, so an open position
                // on it would never move again. Close it in our own administration (open point 120).
                await DelistedPositions.CloseAsync();

                // The tick sizes were just refreshed too, and the decimals a candle is stored with
                // follow from them - so this goes before anything that can write one.
                CandleBase.UpdateSymbolPrecision();

                // The volume decision for this whole cycle is taken here, right after the volumes were
                // refreshed, so the synchronisation and the candle fetch below agree on who qualifies.
                CandleBase.UpdateVolumeDecisions();

                // The symbols and their volumes were just replaced in place. Both user interfaces
                // cache the formatted volume per row and only rebuild on this message, so without it
                // the symbol grid keeps showing the volumes of the moment the scanner was started.
                GlobalData.SendMvvmMessage(new SymbolsHaveChangedMessage());

                if (ExchangeBase.KLineTicker != null)
                    await ExchangeBase.KLineTicker.CheckSubscriptions(); // herstarten van ticker indien errors
                //if (ExchangeBase.PriceTicker != null)
                //    await ExchangeBase.PriceTicker.CheckSubscriptions(); // herstarten van ticker indien errors
                //if (ExchangeBase.UserTicker != null)
                //    await ExchangeBase.UserTicker.CheckSubscriptions(); // herstarten van ticker indien errors

                // Subscribe BEFORE fetching, so the live 1m stream and the REST catch-up overlap. The
                // other way around leaves a gap for every minute boundary that passes in between, and
                // that candle only arrives an hour later with the next catch-up.
                if (ExchangeBase.KLineTicker != null)
                    await ExchangeBase.KLineTicker.SynchronizeSymbolsAsync();

                await api.Candle.GetCandlesForAllSymbolsAndIntervalsAsync();
            }
            catch (Exception error)
            {
                ScannerLog.Logger.Error(error, "TimerGetExchangeInfoAndCandles");
                GlobalData.AddErrorToLogTab("error refreshing exchange info and candles " + error.ToString());
            }
            finally
            {
                Interlocked.Exchange(ref _getExchangeInfoAndCandlesRunning, 0);

                // A request that arrived while this cycle was running is served now, half a minute
                // from here, and not at the next full interval.
                if (Interlocked.Exchange(ref _getExchangeInfoAndCandlesRequestedWhileRunning, 0) != 0
                    && TimerGetExchangeInfoAndCandles.Enabled)
                    TimerGetExchangeInfoAndCandles.InitTimerInterval(30);
            }
        });
        //_ = ExchangeHelper.KLineTicker.CheckKlineTickers(); // herstarten van ticker indien errors
        //_ = ExchangeHelper.FetchCandlesAsync(); // niet wachten tot deze klaar is
    }



    static void ProcessFile(string fileName, Model.CryptoExchange exchange, CryptoQuoteData quoteData)
    {
        string extension = Path.GetExtension(fileName);
        if (extension.Equals(".compressed") || extension.Equals(".bin"))
        {
            string baseName = Path.GetFileNameWithoutExtension(fileName);
            var match = Regex.Match(baseName, @"^(?<name>.+)-(?<interval>\d+[a-zA-Z]+)$");
            if (match.Success)
            {
                string symbolName = match.Groups["name"].Value;
                string intervalName = match.Groups["interval"].Value;
                if (GlobalData.IntervalListPeriodName.TryGetValue(intervalName, out CryptoInterval? interval))
                {
                    if (exchange.TryGetSymbolByPair(symbolName + quoteData.Name, out CryptoSymbol? symbol))
                    {
                        if (symbol.IsBarometerSymbol())
                            return;

                        if (!symbol.QuoteData.FetchCandles || symbol.Status != 1)
                        {
                            File.Delete(fileName);
                            GlobalData.AddTextToLogTab($"{baseName}{quoteData.Name}.{extension} deleted");
                        }
                    }
                }
            }
            else if (exchange.TryGetSymbolByPair(baseName + quoteData.Name, out CryptoSymbol? symbol))
            {
                if (!symbol.QuoteData.FetchCandles || symbol.Status != 1)
                {
                    File.Delete(fileName);
                    GlobalData.AddTextToLogTab($"{baseName}{quoteData.Name}.{extension} deleted");
                }
            }
        }
    }

    // clean the exchange folder (this will not clear the old pivots folder!)
    private void TimerClearData_Tick(object? sender, ElapsedEventArgs e)
    {
        var exchange = GlobalData.ActiveExchange;
        if (exchange != null)
        {
            string exchangeStoragePath = Path.Combine(GlobalData.AppDataFolder, exchange.Name.ToLower());

            foreach (CryptoQuoteData quoteData in GlobalData.Settings.QuoteCoins.Values)
            {
                string storagePath = Path.Combine(exchangeStoragePath, quoteData.Name.ToLower());

                if (Directory.Exists(storagePath))
                {
                    string[] files = Directory.GetFiles(storagePath);
                    foreach (string file in files)
                    {
                        ProcessFile(file, exchange, quoteData);
                    }
                }
            }

        }
    }

}
