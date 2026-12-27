using Avalonia.Collections;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;

using CryptoScanner.Core.Core;
using CryptoScanner.Core.Messages;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal;

namespace CryptoScanner.ViewModels;

public partial class SignalGridViewModel : ObservableObject
{
    private DispatcherTimer _timerAddSignalsFromQueue = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    private DispatcherTimer _timerClearAndUpdateSignals = new() { Interval = TimeSpan.FromMinutes(1) };

    [ObservableProperty]
    private AvaloniaList<SignalViewModel> _signals = [];


    public SignalGridViewModel()
    {
        System.Diagnostics.Debug.WriteLine("SignalGridViewModel constructor called");

        GlobalData.AnalyzeSignalCreated = ReceivedCreatedSignals;

        WeakReferenceMessenger.Default.Register<ConfigurationChangedMessage>(this, OnConfigurationChanged);
        WeakReferenceMessenger.Default.Register<ExchangeSwitchedMessage>(this, OnExchangeSwitched);
        WeakReferenceMessenger.Default.Register<SignalDeleteAllMessage>(this, OnSignalsDeleted);
        WeakReferenceMessenger.Default.Register<ThemeChangedMessage>(this, OnThemeChanged);

        _timerAddSignalsFromQueue.Tick += TimerAddSignalsFromQueueTick;
        _timerAddSignalsFromQueue.Start();

        //_timerUpdatePositions.Tick += async (s, e) => await TimerClearAndUpdateSignalsTick();
        _timerClearAndUpdateSignals.Tick += TimerClearAndUpdateSignalsTick;
        _timerClearAndUpdateSignals.Start();

        // Load signals
        var viewModels = GlobalData.LoadSignals(_currentFilter).Select(signal => new SignalViewModel { Object = signal });
        Signals = [.. viewModels];
    }

    public void Dispose()
    {
        WeakReferenceMessenger.Default.Unregister<ConfigurationChangedMessage>(this);
        WeakReferenceMessenger.Default.Unregister<ExchangeSwitchedMessage>(this);
        WeakReferenceMessenger.Default.Unregister<SignalDeleteAllMessage>(this);
        WeakReferenceMessenger.Default.Unregister<ThemeChangedMessage>(this);

        _timerAddSignalsFromQueue.Stop();
        _timerAddSignalsFromQueue.Tick -= TimerAddSignalsFromQueueTick;

        _timerClearAndUpdateSignals.Stop();
        _timerClearAndUpdateSignals.Tick -= TimerClearAndUpdateSignalsTick;
    }

    private void OnSignalsDeleted(object recipient, SignalDeleteAllMessage message)
    {
        if (Monitor.TryEnter(GlobalData.SignalQueue))
        {
            try { GlobalData.SignalQueue.Clear(); }
            finally { Monitor.Exit(GlobalData.SignalQueue); }
        }
        Signals.Clear();
    }

    private void OnConfigurationChanged(object recipient, ConfigurationChangedMessage message)
    {
        foreach (var signal in Signals)
            signal.ResetColors();
    }

    /// <summary>
    /// Green and red come from the theme, and a row keeps the brush it was first drawn with, so the
    /// rows that are already on screen have to let go of theirs when the theme changes.
    /// </summary>
    private void OnThemeChanged(object recipient, ThemeChangedMessage message)
    {
        foreach (var signal in Signals)
            signal.ResetCachedBrushes();
    }

    private void OnExchangeSwitched(object recipient, ExchangeSwitchedMessage message)
    {
        // Discard any queued signals that may belong to the previous exchange
        if (Monitor.TryEnter(GlobalData.SignalQueue))
        {
            try { GlobalData.SignalQueue.Clear(); }
            finally { Monitor.Exit(GlobalData.SignalQueue); }
        }

        // Reload signals for the now-active exchange and apply current filter
        Signals.Clear();
        var viewModels = GlobalData.LoadSignals(_currentFilter).Select(s => new SignalViewModel { Object = s });
        Signals.AddRange(viewModels);
    }


    private void TimerAddSignalsFromQueueTick(object? sender, EventArgs e)
    {
        if (GlobalData.ApplicationIsClosing)
            return;

        // Speed up adding signals
        if (GlobalData.SignalQueue.Count > 0)
        {
            if (Monitor.TryEnter(GlobalData.SignalQueue))
            {
                try
                {
                    List<SignalViewModel> signalList = [];
                    while (GlobalData.SignalQueue.Count > 0)
                    {
                        CryptoSignal signal = GlobalData.SignalQueue.Dequeue();
                        if (signal != null)
                        {
                            var symbol = signal.Symbol;
                            if (string.IsNullOrWhiteSpace(_currentFilter) || symbol.Name.Contains(_currentFilter, StringComparison.OrdinalIgnoreCase))
                            {
                                var s = new SignalViewModel
                                {
                                    Object = signal,
                                };
                                signalList.Add(s);
                                //Signals.Add(s);
                            }
                        }
                    }
                    Signals.AddRange(signalList);
                }
                finally
                {
                    Monitor.Exit(GlobalData.SignalQueue);
                }
            }
        }
    }

    private void ReceivedCreatedSignals(CryptoSignal signal)
    {
        // Counter, log line, SignalQueue, per strategy sound and Telegram now live in the shared
        // Core helper so the Photino/Web hosts get exactly the same behaviour.
        SignalNotification.HandleCreatedSignal(signal);
    }

    static CandleTime LastStatisticUpdate = CandleTime.MinValue;

    private void TimerClearAndUpdateSignalsTick(object? sender, EventArgs e)
    {
        if (GlobalData.IsEmulatorMode)
            return;

        // Avoid duplicate calls (when the list is serious long)
        if (Monitor.TryEnter(Signals))
        {
            try
            {
                // Circa 1x per minuut de verouderde signalen opruimen
                if (Signals.Count > 0)
                {
                    // Avoid frequent updates: the price statistics once per minute
                    CandleTime x = CandleTime.AlignFromDateTime(DateTime.UtcNow, 1);
                    bool updateStats = x != LastStatisticUpdate;
                    LastStatisticUpdate = x;

                    for (int index = Signals.Count - 1; index >= 0; index--)
                    {
                        var signalInfo = Signals[index];
                        var signal = signalInfo.Object;

                        // A failure on one signal (e.g. a missing interval) used to abort the whole
                        // tick here, which left every signal before it in the loop (the older ones,
                        // since the loop runs backwards) without a chance to expire ever again.
                        try
                        {
                            DateTime expirationDate = Helper.GetExpirationDate(signal, signal.Interval);
                            if (expirationDate < DateTime.UtcNow)
                            {
                                Signals.RemoveAt(index);
                                continue;
                            }

                            if (updateStats)
                            {
                                if (signalInfo.UpdateSignalStatistics())
                                {
                                    GlobalData.ThreadSaveObjects!.AddToQueue(signal);
                                }
                            }
                        }
                        catch (Exception error)
                        {
                            ScannerLog.Logger.Error(error, "TimerClearAndUpdateSignalsTick");
                        }
                    }
                }
            }
            finally
            {
                Monitor.Exit(Signals);
            }
        }
    }

    string _currentFilter = string.Empty;
    public void OnFilterTextChanged(object? sender, string filterText)
    {
        _currentFilter = filterText;

        Signals.Clear();
        var list = GlobalData.LoadSignals(_currentFilter);
        foreach (var signal in list)
        {
            var s = new SignalViewModel
            {
                Object = signal,
            };
            Signals.Add(s);
        }
    }

}