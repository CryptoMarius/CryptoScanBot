using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

using CryptoScanner.Chart.ViewModels.Chart;
using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Messages;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Services;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trend;
using CryptoScanner.Core.Zones;
using CryptoScanner.Helpers;

using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;

using System.Diagnostics;
using System.Globalization;

namespace CryptoScanner.ViewModels;

public partial class ChartWindowViewModel : ObservableObject
{
    // Symbol related data
    private readonly ZoneSession Session = new();
    private CryptoSymbol Symbol { get; set; }
    private CryptoInterval Interval { get; set; }
    private CryptoSymbolInterval SymbolInterval { get; set; }

    // Signals and positions for this symbol
    public List<CryptoSignal> SignalList { get; set; } = [];
    public List<CryptoPosition> PositionList { get; set; } = [];
    private CandleTime lastLoadedSignalsAndPositions = CandleTime.MinValue;

    // ZigZag data for the FIB trend and Main trend display
    private TrendZigZagIndicatorList TrendZigZagIndicatorList { get; set; } = [];

    [ObservableProperty]
    private bool _isCalculating = false;

    [ObservableProperty]
    private OxyPlot.Avalonia.PlotView _plotView;

    [ObservableProperty]
    private PlotModel _plotModel;

    // Controller for the XAML-hosted PlotView. The PlotView itself lives in ChartWindow.axaml
    // (<oxy:PlotView>); the View assigns both this controller and the control reference back to
    // the VM. See the constructor for why the control is NOT created in the VM.
    public IPlotController PlotController { get; }

    // Chart crosshair annotations
    private LineAnnotation? CrossHairX;
    private LineAnnotation? CrossHairY;
    // Second vertical crosshair for the stoch/RSI sub-panel; null when that panel is hidden.
    private LineAnnotation? CrossHairXStoch;
    // Vertical crosshair for the MACD sub-panel; null when that panel is hidden.
    private LineAnnotation? CrossHairXMacd;
    // Vertical crosshair for the barometer's own sub-panel; null when that panel is hidden.
    private LineAnnotation? CrossHairXBarometer;
    // Third vertical crosshair for the volume sub-panel; null when that panel is hidden.
    private LineAnnotation? CrossHairXVolume;

    // Sub-ViewModels for modular UI
    [ObservableProperty]
    private ChartSymbolSelectorViewModel _symbolSelector;

    [ObservableProperty]
    private ChartTrendSettingsViewModel _trendSettings;

    [ObservableProperty]
    private ChartFibSettingsViewModel _fibSettings;

    [ObservableProperty]
    private ChartOptionsViewModel _displayOptions;

    [ObservableProperty]
    private string _windowTitle = "Chart";

    // Why the chart is empty, shown over the plot; null when there are candles. The same words as
    // the Photino chart (ChartEmptyReason in Core).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEmptyReason))]
    private string? _emptyReason;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEmptyWindow))]
    private string? _emptyWindow;

    public bool HasEmptyReason => EmptyReason != null;
    public bool HasEmptyWindow => EmptyWindow != null;
    public string EmptyTitle => ChartEmptyReason.Title;

    // TODO: How to fix this?
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
    public ChartWindowViewModel()
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
    {
        // Initialize sub-ViewModels
        _symbolSelector = new ChartSymbolSelectorViewModel();
        _trendSettings = new ChartTrendSettingsViewModel();
        _fibSettings = new ChartFibSettingsViewModel();
        _displayOptions = new ChartOptionsViewModel();

        _plotModel = CreatePlotModel();

        // The chart is hosted as <oxy:PlotView> in ChartWindow.axaml with Model bound to PlotModel,
        // and the View assigns the control back into PlotView (plus this controller) once it exists.
        // Do NOT create the PlotView here and host it via a ContentControl: a code-created PlotView
        // placed in a ContentControl never gets its OxyPlot control theme applied and renders as a
        // completely blank panel (no axes, no candles) — even though the model is fully populated.
        PlotController = CreateController();
        // A double click with the left button hides the indicator panels and the next one shows them
        // again (since 08-11-2026, the same as the Photino chart). Click count 2, so the first click
        // still pans as before.
        ((PlotController)PlotController).BindMouseDown(OxyMouseButton.Left, OxyModifierKeys.None, 2,
            new DelegatePlotCommand<OxyMouseDownEventArgs>((_, _, _) => ToggleIndicatorPanels()));

        // Load session
        ClearOptions();
        Session = LoadSessionSettings();
        Session.UseOptimizing = false;

        // Load settings into sub-ViewModels
        SymbolSelector.LoadFromSession(Session);
        TrendSettings.LoadFromSession(Session);
        FibSettings.LoadFromSession(Session);
        DisplayOptions.LoadFromSession(Session);

        // Subscribe to changes from sub-ViewModels
        SymbolSelector.PropertyChanged += OnSymbolChanged;
        TrendSettings.PropertyChanged += TrendSettingsChanged;
        FibSettings.PropertyChanged += FibSettingsChanged;
        DisplayOptions.PropertyChanged += (sender, e) =>
        {
            // Switching the DLZ or FVG zones on brings them up to date first (SymbolOrIntervalChangedAsync
            // calculates and then draws), otherwise the chart would only show what the database held.
            if ((e.PropertyName == nameof(ChartOptionsViewModel.ShowDlzZones) && DisplayOptions.ShowDlzZones)
                || (e.PropertyName == nameof(ChartOptionsViewModel.ShowFvgZones) && DisplayOptions.ShowFvgZones))
                _ = SymbolOrIntervalChangedAsync(false);
            else
                DisplayOptionsChanged(sender, e);
        };

        foreach (var overlay in PluginManager.ChartOverlays)
            overlay.RequestRedraw += OnOverlayRequestRedraw;

        // Another figure picked for the dashboard barometer graph redraws the barometer line
        WeakReferenceMessenger.Default.Register<BarometerGraphChangedMessage>(this, (_, _) => OnBarometerGraphChanged());

        // Redraw by itself when the live data changed, as the Photino chart does
        _autoRefreshTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(AutoRefreshSeconds) };
        _autoRefreshTimer.Tick += (_, _) => AutoRefreshTick();
        _autoRefreshTimer.Start();

        // NOTE: do NOT start RefreshCommand here. Starting it in the ctor causes a race
        // with Window.Show()'s ExecuteInitialLayoutPass — the async refresh mutates
        // PlotView.Model.Series while OxyPlot's Render is iterating it, throwing NRE in
        // PlotElementUtilities.GetClippingRect because Series.XAxis/YAxis are populated
        // only by PlotModel.Update which runs after Render finished its first pass.
        // The Window's Opened event triggers the first refresh; by that point the initial
        // layout pass is done and mutating Series is safe.
        System.Diagnostics.Debug.WriteLine($"VisualisationViewModel default constructor called");
    }


    //private string lastDisplay = string.Empty;
    private void ClearOptions(string symbolName = "", string intervalName = "")
    {
        //lastDisplay = string.Empty;

        Symbol = null!;
        Interval = null!;
        SymbolInterval = null!;
        SignalList.Clear();
        PositionList.Clear();
        optionsInChart.Clear();
        optionsInChart["symbol"] = symbolName;
        optionsInChart["interval"] = intervalName;

        ResetZigZagIndicators();
    }

    private void ResetZigZagIndicators()
    {
        TrendZigZagIndicatorList.Clear();
        TrendZigZagIndicatorList[(TrendType.Primary, false)] = new(TrendType.Primary, false);
        TrendZigZagIndicatorList[(TrendType.Primary, true)] = new(TrendType.Primary, true);
        TrendZigZagIndicatorList[(TrendType.Secondary, false)] = new(TrendType.Secondary, false);
        TrendZigZagIndicatorList[(TrendType.Secondary, true)] = new(TrendType.Secondary, true);
    }



    //// A weird option to position the form over Altrady graph
    //private void TransparentClick(object? sender, EventArgs e)
    //{
    //    if (EditTransparant.Checked)
    //    {
    //        BackColor = Color.Lime;
    //        TransparencyKey = Color.Lime;
    //        plotView.BackColor = Color.Lime;
    //    }
    //    else
    //    {
    //        BackColor = SystemColors.Control;
    //        TransparencyKey = Color.Lime;
    //        plotView.BackColor = Color.Black;
    //    }
    //    flowLayoutPanel1.BackColor = SystemColors.Control;
    //}




    //private void ButtonGoLeftOrRight(int direction)
    //{
    //    if (Data != null && plotModel != null)
    //    {
    //        PickupUserInput();
    //        Session.MaxDate += direction * Interval.Duration;
    //        _ = CalculateAsync();
    //    }
    //}


    //private async void ButtonIntervalPlusOrMin(int direction)
    //{
    //    if (Data != null && plotModel != null &&
    //        Session.ActiveInterval + direction >= CryptoIntervalPeriod.interval1m &&
    //        Session.ActiveInterval + direction <= CryptoIntervalPeriod.interval1w)
    //    {
    //        Session.ActiveInterval += direction;
    //        foreach (var serie in plotModel.Series)
    //        {
    //            if (serie.Title == "Candles")
    //            {
    //                plotModel.Series.Remove(serie);
    //                break;
    //            }
    //        }

    //        Symbol.Data.CalculatingZones = true;
    //        try
    //        {
    //            CryptoSymbolInterval symbolInterval = Symbol.GetSymbolInterval(Session.ActiveInterval);
    //            await ZoneCandleEngine.ReadCandlesFromDiskAsync(Symbol, symbolInterval.Interval);
    //            Chart.Candles.Draw(plotModel, Symbol, symbolInterval.Interval, Session.MinDate, Session.MaxDate);
    //        }
    //        finally
    //        {
    //            await ZoneCandleEngine.CleanLoadedCandlesAsync(Symbol);
    //            Symbol.Data.CalculatingZones = false;
    //        }

    //        labelInterval.Text = Session.ActiveInterval.ToString();
    //        plotModel?.InvalidatePlot(true);
    //    }
    //}


    private static PlotController CreateController()
    {
        var controller = new PlotController();

        // Change the default behaviour
        controller.BindMouseDown(OxyMouseButton.Left, PlotCommands.PanAt);
        controller.BindMouseDown(OxyMouseButton.Left, OxyModifierKeys.Shift, PlotCommands.ZoomRectangle);
        controller.BindMouseDown(OxyMouseButton.Left, OxyModifierKeys.Control, PlotCommands.ZoomRectangle);
        controller.BindMouseDown(OxyMouseButton.Left, OxyModifierKeys.Control | OxyModifierKeys.Alt, 2, PlotCommands.ResetAt);
        //controller.UnbindMouseDown(OxyMouseButton.Left, OxyModifierKeys.Shift);

        controller.BindMouseDown(OxyMouseButton.Right, OxyModifierKeys.Control | OxyModifierKeys.Alt, PlotCommands.ZoomRectangle);
        controller.BindMouseDown(OxyMouseButton.Right, OxyModifierKeys.Control, 2, PlotCommands.ResetAt);
        controller.BindMouseDown(OxyMouseButton.Right, OxyModifierKeys.Alt, PlotCommands.PanAt);
        controller.BindMouseDown(OxyMouseButton.Right, OxyModifierKeys.Shift, PlotCommands.SnapTrack);
        return controller;
    }


    // Tracks the last day number shown in a label, to avoid repeating it within the same day.
    // Reset whenever x goes backward, which signals the start of a new render pass.
    private static int _lastShownDay = -1;
    private static double _lastTickX = double.MinValue;

    // Upper bound for an axis value (CandleTime minutes) that still converts to a valid DateTime.
    // OxyPlot can call the formatter / hit-test with values far outside the data during margin and
    // tick measurement; (uint)x of a negative or huge value wraps and then epoch.AddMinutes overflows
    // DateTime — which aborted the entire render (blank chart). ~4e9 min ≈ year 9580, safely inside range.
    private const double MaxAxisMinutes = 4_000_000_000d;

    private static string LabelFormatterX(double x)
    {
        // Guard against out-of-range axis values (see MaxAxisMinutes): otherwise the conversion below
        // throws ArgumentOutOfRangeException and OxyPlot's render pass aborts, leaving the chart blank.
        if (x < 0 || x > MaxAxisMinutes)
            return "";

        // OxyPlot renders ticks left-to-right within a single pass.
        // If x goes backward, a new render pass has started - reset day tracking.
        if (x < _lastTickX)
            _lastShownDay = -1;
        _lastTickX = x;

        var unix = new CandleTime((uint)x);
        DateTime date = unix.ToLocalTime();  // Local: used for all labels and boundary detection

        if (date.Hour == 0 && date.Minute == 0)
        {
            // Local midnight tick: show local day number
            _lastShownDay = date.Day;
            string s = date.Day.ToString();
            if (date.Day == 1)
            {
                // First of month: add month name on second line
                string monthName = date.ToString("MMM", CultureInfo.InvariantCulture);
                s += "\r\n" + monthName;
            }
            return s;
        }

        // Intra-day tick: show local time, add day on second line only on the first tick of each new local day
        string time = $"{date.Hour:D2}:{date.Minute:D2}";
        if (date.Day != _lastShownDay)
        {
            _lastShownDay = date.Day;
            time += "\r\n" + date.Day;
        }
        return time;
    }

    private string LabelFormatterY(double x)
    {
        string s = x.ToString(Symbol?.PriceDisplayFormat);
        return s;
    }


    public PlotModel CreatePlotModel()
    {
        // Create the PlotModel (model) once..

        PlotModel chart = new()
        {
            Background = Const.ChartSurfaceColor,

            //Title = "Chart 1.2.3.",
            //Subtitle = "...",
            TitleFont = Const.OxyFontName,
            TitleColor = OxyColors.White,

            TextColor = Const.ChartTextColor,
            SubtitleFont = Const.OxyFontName,
            SubtitleColor = OxyColors.White,
            SubtitleFontWeight = FontWeights.Bold,
        };

        chart.Axes.Clear();

        // x-axis: uses LocalMidnightLinearAxis so major ticks align to local midnight (00:00) instead of UTC midnight
        chart.Axes.Add(new LocalMidnightLinearAxis
        {
            //Title = "Time",
            //StringFormat = "dd-MM HH:mm",
            Font = Const.OxyFontName,
            FontSize = Const.OxyFontSize,
            TextColor = Const.ChartTextColor,
            LabelFormatter = LabelFormatterX,
            Position = AxisPosition.Bottom,

            //MajorTickSize = 15,
            //MinorTickSize = 5,
            TicklineColor = OxyColors.Gray,
            TickStyle = OxyPlot.Axes.TickStyle.Inside,

            AxislineStyle = LineStyle.Solid,
            AxislineColor = OxyColors.Gray,
            AxislineThickness = 2,

            //MajorGridlineStyle = LineStyle.Solid,
            //MinorGridlineStyle = LineStyle.Dot

            //MinorGridlineStyle = LineStyle.None,
            //MinorGridlineColor = OxyColors.Gray,

            //MajorStep = (24 * 60 * 60 / _interval?.Duration) * _interval?.Duration,
            //MinorStep = (24 * 60 * 60 / _interval?.Duration) * _interval?.Duration / 6,
        });


        // Y-axis (Price) — index 1; Key "price" allows AdjustPanels to find it by key.
        // StartPosition/EndPosition are adjusted at runtime when the stoch panel is toggled.
        chart.Axes.Add(new LinearAxis
        {
            Key = "price",
            Title = "Price",
            LabelFormatter = LabelFormatterY,
            Font = Const.OxyFontName,
            FontSize = Const.OxyFontSize,
            //Font = PlotModel.TitleFont,
            TextColor = Const.ChartTextColor,
            Position = AxisPosition.Right,
            StartPosition = 0.0,
            EndPosition = 1.0,

            MajorTickSize = 15,
            MinorTickSize = 5,
            TicklineColor = OxyColors.Gray,
            TickStyle = OxyPlot.Axes.TickStyle.Inside,

            AxislineStyle = LineStyle.Solid,
            AxislineColor = OxyColors.Gray,
            AxislineThickness = 2,

            //MajorGridlineStyle = LineStyle.Solid,
            //MinorGridlineStyle = LineStyle.Dot
        });


        CrossHairX = new LineAnnotation
        {
            Type = LineAnnotationType.Vertical,
            Color = OxyColors.White,
            LineStyle = LineStyle.Dash,
            StrokeThickness = 0.5,
            Tag = "crosshair",
        };
        chart.Annotations.Add(CrossHairX);

        CrossHairY = new LineAnnotation
        {
            Type = LineAnnotationType.Horizontal,
            Color = OxyColors.White,
            LineStyle = LineStyle.Dash,
            StrokeThickness = 0.5,
            Tag = "crosshair",
        };
        chart.Annotations.Add(CrossHairY);

#pragma warning disable CS0618 // Type or member is obsolete
        chart.MouseMove += PlotModel_MouseMove; // Declared obsolete, but since there is no suggestion how to solve it (ridiculous)
        chart.MouseDown += PlotModel_MouseDown; // Declared obsolete, but since there is no suggestion how to solve it (ridiculous)
        chart.Axes[0].AxisChanged += (s, e) =>
        {
            UpdateAxisTicks(chart.Axes[0]);
            ExtendWindowBackwardIfNeeded(chart.Axes[0]);
        };
#pragma warning restore CS0618 // Type or member is obsolete

        return chart;
    }

    private static void UpdateAxisTicks(Axis axis)
    {
        // ActualMinimum/ActualMaximum reflect the current visible range (respects zoom and pan).
        // After Axis.Reset() ActualMinimum/Maximum are set to the full data range (not the zoom
        // range), so they cannot be trusted here when Minimum/Maximum have just been set
        // explicitly by ZoomLast. Use the overload with an explicit range in that case.
        double min = double.IsNaN(axis.ActualMinimum) ? axis.Minimum : axis.ActualMinimum;
        double max = double.IsNaN(axis.ActualMaximum) ? axis.Maximum : axis.ActualMaximum;
        UpdateAxisTicks(axis, min, max);
    }

    private static void UpdateAxisTicks(Axis axis, double min, double max)
    {
        double visibleRange = max - min;
        if (double.IsNaN(visibleRange) || visibleRange <= 0)
            return;

        (double major, double minor) = PickTickSteps(visibleRange);
        axis.MajorStep = major;
        axis.MinorStep = minor;
    }

    /// <summary>
    /// Returns (majorStep, minorStep) in minutes based on the visible range (also in minutes).
    /// Major ticks get a date/time label via LabelFormatterX; minor ticks only get a tick mark.
    /// At midnight the formatter shows the day number; at other hours it shows "HH:mm".
    /// </summary>
    private static (double majorStep, double minorStep) PickTickSteps(double visibleRange)
    {
        // visibleRange in minutes
        if (visibleRange <= 4 * 60) return (30, 5);          // = 4h:  major 30min,  minor 5min
        if (visibleRange <= 12 * 60) return (60, 15);         // = 12h: major 1h,     minor 15min
        if (visibleRange <= 3 * 1440) return (240, 60);        // = 3d:  major 4h,     minor 1h   ? "04:00","08:00" etc.
        if (visibleRange <= 7 * 1440) return (480, 240);       // = 7d:  major 8h,     minor 4h   ? "08:00","16:00" per dag
        if (visibleRange <= 30 * 1440) return (1440, 240);      // = 30d: major 1d,     minor 4h
        if (visibleRange <= 90 * 1440) return (10080, 1440);    // = 90d: major 1w,     minor 1d
        return (43200, 10080);                                     // >90d:  major ~1mo,   minor 1w
    }

    //private static double SnapToNiceInterval(double rawStep)
    //{
    //    // Nice intervals in minutes, from 1m up to ~2 months
    //    double[] niceIntervals =
    //    [
    //        1, 5, 10, 15, 30,           // minutes
    //    60, 120, 240, 360, 720,     // hours
    //    1440, 2880, 7200, 10080,    // days / weeks
    //    20160, 43200, 86400         // 2w / month / 2m
    //    ];

    //    foreach (var interval in niceIntervals)
    //        if (interval >= rawStep)
    //            return interval;

    //    return niceIntervals[^1];
    //}





    // Save the edits to the session configuration
    private void PickupUserInput()
    {
        SymbolSelector.SaveToSession(Session);
        TrendSettings.SaveToSession(Session);
        FibSettings.SaveToSession(Session);
        DisplayOptions.SaveToSession(Session);
    }

    // The file handling moved to Core (ZoneSessionStore) so the Blazor chart page can persist
    // exactly the same session file. Behaviour here is unchanged.
    public static ZoneSession LoadSessionSettings()
    {
        return ZoneSessionStore.Load();
    }

    public void SaveSessionSettings()
    {
        PickupUserInput();
        ZoneSessionStore.Save(Session);
    }


    private void OnSymbolChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChartSymbolSelectorViewModel.SelectedSymbol) ||
            e.PropertyName == nameof(ChartSymbolSelectorViewModel.SelectedInterval))
        {
            RequestRefresh();
        }
    }

    /// <summary>
    /// Queue a refresh of the chart's candles/signals/positions for the current symbol, interval
    /// and window. Called from <see cref="OnSymbolChanged"/> when the user changes the symbol or
    /// interval combo box, AND explicitly by <see cref="CryptoScanner.Views.ChartWindowLauncher"/>
    /// after it reuses an already-open window for a different position. That second caller is
    /// required because SelectedBase/Quote/Interval's generated setters skip the PropertyChanged
    /// notification when the new value equals the current one (e.g. picking a different position
    /// on the same symbol+interval, common when browsing a run's position grid) — without this
    /// explicit call OnSymbolChanged would never fire, so the WindowStart/WindowEnd/WindowEmulatorRunId
    /// that were just updated would silently never be picked up and the chart would keep showing
    /// the previous position's candles.
    /// </summary>
    public void RequestRefresh()
    {
        if (IsCalculating)
        {
            // A refresh is already running; remember to retry once it finishes.
            // The retry picks up the latest ViewModel state via PickupUserInput().
            _pendingRefresh = true;
            return;
        }
        // Defer to the next dispatcher cycle. Otherwise, when CommandShowChart sets
        // SelectedBase/Quote/Interval just before calling Window.Show(), this handler
        // would start the async refresh synchronously — and it would still be busy
        // mutating PlotModel.Series when ExecuteInitialLayoutPass runs the first
        // render, throwing NRE in OxyPlot.PlotElementUtilities.GetClippingRect.
        // The Post queues the refresh AFTER Show()'s layout pass completes.
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => _ = RefreshCommand.ExecuteAsync(null),
            Avalonia.Threading.DispatcherPriority.Background);
    }

    [RelayCommand]
    private void OpenTradingApp()
    {
        if (Symbol != null)
        {
            CryptoExternalUrlType tradingAppInternExtern = CryptoExternalUrlType.External;
            if (GlobalData.Settings.General.TradingApp == CryptoTradingApp.TradingView || GlobalData.Settings.General.TradingApp == CryptoTradingApp.ExchangeUrl)
                tradingAppInternExtern = GlobalData.Settings.General.TradingAppInternExtern;
            CommandHelper.ActivateTradingApp(GlobalData.Settings.General.TradingApp, Symbol, Interval, tradingAppInternExtern);
        }
    }

    private static void RemoveFromChart(PlotModel chart, string tag)
    {
        var series = chart.Series.Where(s => s.Tag?.ToString() == tag).ToList();
        foreach (var serie in series)
        {
            chart.Series.Remove(serie);
        }

        var annotations = chart.Annotations.Where(s => s.Tag?.ToString() == tag).ToList();
        foreach (var annotation in annotations)
        {
            if (annotation.Tag?.ToString() != "crosshair")
                chart.Annotations.Remove(annotation);
        }
    }


    /// <summary>
    /// Adds or removes the indicator sub-panels (Stoch/RSI oscillator, MACD and/or Volume) and
    /// adjusts the price panel height. Each requested panel gets its own Y-axis added to the
    /// model; disabled panels have their axis (and crosshair) removed entirely. Dynamically
    /// adding/removing the axes avoids OxyPlot rendering artefacts that occur when an axis is
    /// "collapsed" by setting StartPosition == EndPosition == 0.
    ///
    /// Sub-panels stack from the bottom of the chart upwards in fixed order:
    ///   volume (bottom) → MACD (middle) → Stoch/RSI (top sub-panel) → price.
    /// The barometer line gets a panel of its own between Stoch/RSI and price, but only for a figure
    /// that is not 0..100; a 0..100 figure goes into the Stoch/RSI panel (see BarometerOverlay).
    /// Heights are fixed; positions are computed from which combination is active so that any
    /// subset still leaves a sensible 1 % gap between sub-panels and a 2 % gap to the price
    /// panel.
    /// </summary>
    private void AdjustPanels(bool showOscillator, bool showMacd, bool showVolume, bool showBarometer = false)
    {
        var priceAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == "price");
        if (priceAxis == null)
            return;

        // Compute the panel slots from the bottom up. Heights and gaps mirror the previous
        // hard-coded layout so the visuals stay close to what they were before MACD existed.
        const double volumeHeight = 0.10;
        const double macdHeight = 0.10; // was 0.14
        const double subGap = 0.01; // gap between two sub-panels
        const double priceGap = 0.01; // 0.02 gap between the topmost sub-panel and the price panel

        double cursor = 0.0;

        double volStart = 0.0, volEnd = 0.0;
        if (showVolume)
        {
            volStart = cursor;
            volEnd = cursor + volumeHeight;
            cursor = volEnd;
        }

        double macdStart = 0.0, macdEnd = 0.0;
        if (showMacd)
        {
            if (cursor > 0)
                cursor += subGap;
            macdStart = cursor;
            macdEnd = cursor + macdHeight;
            cursor = macdEnd;
        }

        // ---------- Oscillator (Stoch / RSI) sub-panel ----------
        if (showOscillator)
        {
            // When stacked on top of another sub-panel the oscillator shrinks by 1 % to leave
            // room for the inter-panel gap; when alone it gets the full 0.20 slot.
            if (cursor > 0)
                cursor += subGap;
            double stochStart = cursor;
            double stochEnd = cursor + (cursor == 0.0 ? 0.20 : 0.19);
            cursor = stochEnd;

            // Add the axis if missing, otherwise just keep its bounds in sync.
            var existingStoch = PlotModel.Axes.FirstOrDefault(a => a.Key == "stoch");
            if (existingStoch is LinearAxis stochAxisLinear)
            {
                stochAxisLinear.StartPosition = stochStart;
                stochAxisLinear.EndPosition = stochEnd;
            }
            else
            {
                PlotModel.Axes.Add(new LinearAxis
                {
                    Key = "stoch",
                    Title = "Stoch / RSI",
                    Font = Const.OxyFontName,
                    FontSize = Const.OxyFontSize,
                    TextColor = Const.ChartTextColor,
                    Position = AxisPosition.Right,
                    StartPosition = stochStart,
                    EndPosition = stochEnd,
                    Minimum = 0,
                    Maximum = 100,
                    IsZoomEnabled = false,
                    IsPanEnabled = false,
                    MajorStep = 20,
                    MinorStep = 10,
                    TicklineColor = OxyColors.Gray,
                    TickStyle = OxyPlot.Axes.TickStyle.Inside,
                    AxislineStyle = LineStyle.Solid,
                    AxislineColor = OxyColors.Gray,
                    AxislineThickness = 1,
                    MajorGridlineStyle = LineStyle.Dot,
                    MajorGridlineColor = OxyColor.FromAColor(80, OxyColors.Gray),
                });
            }

            // Add a vertical crosshair for the stoch panel if not yet present.
            if (CrossHairXStoch == null)
            {
                CrossHairXStoch = new LineAnnotation
                {
                    Type = LineAnnotationType.Vertical,
                    Color = OxyColors.White,
                    LineStyle = LineStyle.None,
                    StrokeThickness = 0.5,
                    YAxisKey = "stoch",
                    Tag = "crosshair",
                };
                PlotModel.Annotations.Add(CrossHairXStoch);
            }
        }
        else
        {
            // Defensive cleanup: orphan every series + annotation that still references the
            // "stoch" axis BEFORE removing it. Without this, OxyPlot can hit a
            // NullReferenceException in PlotElementUtilities.GetClippingRect for the brief
            // window between Axes.Remove and the subsequent Toggle → RemoveFromChart that
            // would otherwise clean the series. Stricter series (RectangleBarSeries) surface
            // it; tolerant LineSeries silently absorb the dangling axis reference.
            foreach (var s in PlotModel.Series.OfType<LineSeries>().Where(x => x.YAxisKey == "stoch").ToList())
                PlotModel.Series.Remove(s);
            foreach (var s in PlotModel.Series.OfType<RectangleBarSeries>().Where(x => x.YAxisKey == "stoch").ToList())
                PlotModel.Series.Remove(s);
            foreach (var a in PlotModel.Annotations.OfType<LineAnnotation>().Where(x => x.YAxisKey == "stoch").ToList())
                PlotModel.Annotations.Remove(a);

            // Remove the indicator axis so it does not interfere with the price panel.
            var stochAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == "stoch");
            if (stochAxis != null)
                PlotModel.Axes.Remove(stochAxis);

            // The annotation cleanup above already removed the crosshair; just null the field.
            CrossHairXStoch = null;
        }

        // ---------- Barometer sub-panel ----------
        // Directly under the price panel, for a barometer figure that has no 0..100 scale to share
        // with the oscillator panel. Title and range are set by BarometerOverlay.Draw per figure.
        if (showBarometer)
        {
            if (cursor > 0)
                cursor += subGap;
            double barometerStart = cursor;
            double barometerEnd = cursor + 0.12;
            cursor = barometerEnd;

            var existingBarometer = PlotModel.Axes.FirstOrDefault(a => a.Key == BarometerOverlay.AxisKey);
            if (existingBarometer is LinearAxis barometerAxisLinear)
            {
                barometerAxisLinear.StartPosition = barometerStart;
                barometerAxisLinear.EndPosition = barometerEnd;
            }
            else
            {
                PlotModel.Axes.Add(new LinearAxis
                {
                    Key = BarometerOverlay.AxisKey,
                    Title = "Barometer",
                    Font = Const.OxyFontName,
                    FontSize = Const.OxyFontSize,
                    TextColor = Const.ChartTextColor,
                    Position = AxisPosition.Right,
                    StartPosition = barometerStart,
                    EndPosition = barometerEnd,
                    IsZoomEnabled = false,
                    IsPanEnabled = false,
                    TicklineColor = OxyColors.Gray,
                    TickStyle = OxyPlot.Axes.TickStyle.Inside,
                    AxislineStyle = LineStyle.Solid,
                    AxislineColor = OxyColors.Gray,
                    AxislineThickness = 1,
                    MajorGridlineStyle = LineStyle.Dot,
                    MajorGridlineColor = OxyColor.FromAColor(80, OxyColors.Gray),
                });
            }

            if (CrossHairXBarometer == null)
            {
                CrossHairXBarometer = new LineAnnotation
                {
                    Type = LineAnnotationType.Vertical,
                    Color = OxyColors.White,
                    LineStyle = LineStyle.None,
                    StrokeThickness = 0.5,
                    YAxisKey = BarometerOverlay.AxisKey,
                    Tag = "crosshair",
                };
                PlotModel.Annotations.Add(CrossHairXBarometer);
            }
        }
        else
        {
            // Same defensive cleanup as the other panels: nothing may point at the axis once it is gone
            foreach (var s in PlotModel.Series.OfType<LineSeries>().Where(x => x.YAxisKey == BarometerOverlay.AxisKey).ToList())
                PlotModel.Series.Remove(s);
            foreach (var a in PlotModel.Annotations.OfType<LineAnnotation>().Where(x => x.YAxisKey == BarometerOverlay.AxisKey).ToList())
                PlotModel.Annotations.Remove(a);

            var barometerAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == BarometerOverlay.AxisKey);
            if (barometerAxis != null)
                PlotModel.Axes.Remove(barometerAxis);

            CrossHairXBarometer = null;
        }

        // ---------- MACD sub-panel ----------
        if (showMacd)
        {
            var existingMacd = PlotModel.Axes.FirstOrDefault(a => a.Key == "macd");
            if (existingMacd is LinearAxis macdAxisLinear)
            {
                macdAxisLinear.StartPosition = macdStart;
                macdAxisLinear.EndPosition = macdEnd;
            }
            else
            {
                PlotModel.Axes.Add(new LinearAxis
                {
                    Key = "macd",
                    Title = "MACD",
                    Font = Const.OxyFontName,
                    FontSize = Const.OxyFontSize,
                    TextColor = Const.ChartTextColor,
                    Position = AxisPosition.Right,
                    StartPosition = macdStart,
                    EndPosition = macdEnd,
                    // Auto-range: MACD values can be positive or negative and depend on price
                    // scale (BTC vs DOGE), so we let OxyPlot size the axis to the data.
                    // Trim the default 1 % padding on both ends so the highest/lowest bars
                    // (almost) touch the panel edges instead of leaving a visibly empty band.
                    MinimumPadding = 0,
                    MaximumPadding = 0,
                    IsZoomEnabled = false,
                    IsPanEnabled = false,
                    TicklineColor = OxyColors.Gray,
                    TickStyle = OxyPlot.Axes.TickStyle.Inside,
                    AxislineStyle = LineStyle.Solid,
                    AxislineColor = OxyColors.Gray,
                    AxislineThickness = 1,
                    MajorGridlineStyle = LineStyle.Dot,
                    MajorGridlineColor = OxyColor.FromAColor(80, OxyColors.Gray),
                });
            }

            if (CrossHairXMacd == null)
            {
                CrossHairXMacd = new LineAnnotation
                {
                    Type = LineAnnotationType.Vertical,
                    Color = OxyColors.White,
                    LineStyle = LineStyle.None,
                    StrokeThickness = 0.5,
                    YAxisKey = "macd",
                    Tag = "crosshair",
                };
                PlotModel.Annotations.Add(CrossHairXMacd);
            }
        }
        else
        {
            // Same defensive cleanup pattern as the stoch/volume branches: orphan every series
            // and annotation pointing at the "macd" axis before the axis itself goes away.
            foreach (var s in PlotModel.Series.OfType<LineSeries>().Where(x => x.YAxisKey == "macd").ToList())
                PlotModel.Series.Remove(s);
            foreach (var s in PlotModel.Series.OfType<RectangleBarSeries>().Where(x => x.YAxisKey == "macd").ToList())
                PlotModel.Series.Remove(s);
            foreach (var a in PlotModel.Annotations.OfType<LineAnnotation>().Where(x => x.YAxisKey == "macd").ToList())
                PlotModel.Annotations.Remove(a);

            var macdAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == "macd");
            if (macdAxis != null)
                PlotModel.Axes.Remove(macdAxis);

            CrossHairXMacd = null;
        }

        // ---------- Volume sub-panel ----------
        if (showVolume)
        {
            // Always at the very bottom — leaves the MACD/oscillator panels directly above it.
            // Half the height of the oscillator panel (10 % of the chart instead of 20 %).
            // volStart/volEnd are computed at the top of AdjustPanels.

            var existingVol = PlotModel.Axes.FirstOrDefault(a => a.Key == "volume");
            if (existingVol is LinearAxis volAxisLinear)
            {
                volAxisLinear.StartPosition = volStart;
                volAxisLinear.EndPosition = volEnd;
            }
            else
            {
                PlotModel.Axes.Add(new LinearAxis
                {
                    Key = "volume",
                    Title = "Volume",
                    Font = Const.OxyFontName,
                    FontSize = Const.OxyFontSize,
                    TextColor = Const.ChartTextColor,
                    Position = AxisPosition.Right,
                    StartPosition = volStart,
                    EndPosition = volEnd,
                    // Auto-range: volume scale varies wildly per symbol so we let OxyPlot pick.
                    Minimum = 0,
                    // Trim the default 1 % maximum padding so the tallest bar (almost) touches
                    // the top of the sub-panel instead of leaving a visibly empty band there.
                    MinimumPadding = 0,
                    MaximumPadding = 0,
                    IsZoomEnabled = false,
                    IsPanEnabled = false,
                    // Avoid OxyPlot's default scientific notation ("1E+06"). Format the tick
                    // labels with metric suffixes (K / M / B / T) so the scale stays readable
                    // across symbols whose volume ranges from a few hundred to billions.
                    LabelFormatter = FormatVolumeAxisLabel,
                    TicklineColor = OxyColors.Gray,
                    TickStyle = OxyPlot.Axes.TickStyle.Inside,
                    AxislineStyle = LineStyle.Solid,
                    AxislineColor = OxyColors.Gray,
                    AxislineThickness = 1,
                    MajorGridlineStyle = LineStyle.Dot,
                    MajorGridlineColor = OxyColor.FromAColor(80, OxyColors.Gray),
                });
            }

            if (CrossHairXVolume == null)
            {
                CrossHairXVolume = new LineAnnotation
                {
                    Type = LineAnnotationType.Vertical,
                    Color = OxyColors.White,
                    LineStyle = LineStyle.None,
                    StrokeThickness = 0.5,
                    YAxisKey = "volume",
                    Tag = "crosshair",
                };
                PlotModel.Annotations.Add(CrossHairXVolume);
            }
        }
        else
        {
            // Same defensive cleanup as the stoch branch — orphan every series + annotation
            // pointing at the "volume" axis before the axis itself goes away, so render
            // passes between this point and the trailing Toggle → RemoveFromChart cannot
            // see a series with a dangling YAxis reference (NRE in GetClippingRect).
            foreach (var s in PlotModel.Series.OfType<RectangleBarSeries>().Where(x => x.YAxisKey == "volume").ToList())
                PlotModel.Series.Remove(s);
            foreach (var s in PlotModel.Series.OfType<LineSeries>().Where(x => x.YAxisKey == "volume").ToList())
                PlotModel.Series.Remove(s);
            foreach (var a in PlotModel.Annotations.OfType<LineAnnotation>().Where(x => x.YAxisKey == "volume").ToList())
                PlotModel.Annotations.Remove(a);

            var volAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == "volume");
            if (volAxis != null)
                PlotModel.Axes.Remove(volAxis);

            // The annotation cleanup above already removed the crosshair; just null the field.
            CrossHairXVolume = null;
        }

        // ---------- Price panel height ----------
        // Sub-panels stack from the bottom up; `cursor` holds the top edge of the topmost
        // visible sub-panel. The price panel takes everything above that minus a 2 % gap.
        // Example layouts (showOscillator, showMacd, showVolume):
        //   none       → price 0.00..1.00
        //   stoch only → price 0.22..1.00, stoch  0.00..0.20
        //   vol only   → price 0.12..1.00, volume 0.00..0.10
        //   stoch+vol  → price 0.32..1.00, stoch  0.11..0.30, volume 0.00..0.10
        //   macd only  → price 0.16..1.00, macd   0.00..0.14
        //   all three  → price 0.47..1.00, stoch  0.26..0.45, macd 0.11..0.25, volume 0.00..0.10
        if (cursor > 0)
        {
            priceAxis.StartPosition = cursor + priceGap;
            priceAxis.EndPosition = 1.0;
        }
        else
        {
            priceAxis.StartPosition = 0.0;
            priceAxis.EndPosition = 1.0;
        }
    }

    /// <summary>
    /// LabelFormatter for the volume Y-axis. Returns "850K", "1.5M", "12.4B" etc instead of
    /// OxyPlot's default "1E+06" scientific notation. Sub-1000 values are shown as integers.
    /// Sign is preserved so anyone reusing this on a signed axis still gets a sensible label.
    /// </summary>
    private static string FormatVolumeAxisLabel(double value)
    {
        double absVal = Math.Abs(value);
        string sign = value < 0 ? "-" : "";
        if (absVal >= 1_000_000_000_000d)
            return $"{sign}{absVal / 1_000_000_000_000d:0.##}T";
        if (absVal >= 1_000_000_000d)
            return $"{sign}{absVal / 1_000_000_000d:0.##}B";
        if (absVal >= 1_000_000d)
            return $"{sign}{absVal / 1_000_000d:0.##}M";
        if (absVal >= 1_000d)
            return $"{sign}{absVal / 1_000d:0.##}K";
        return value.ToString("0.##");
    }

    private bool _refreshChart = false;
    private bool _pendingRefresh = false; // set when a symbol/interval change arrived while IsCalculating
    private readonly Dictionary<string, string> optionsInChart = [];
    private bool Toggle(PlotModel model, string group, bool currentValue, string prefix = "")
    {
        optionsInChart.TryAdd(group, "");
        string stored = optionsInChart[group];
        string current = currentValue ? prefix + "1" : prefix + "0";

        if (stored != current)
        {
            _refreshChart = true;
            optionsInChart[group] = current;

            if (currentValue)
            {
                return true; // draw indicator
            }
            else
            {
                RemoveFromChart(model, group);
                return false; // already done..
            }
        }
        return false;
    }


    private void TrendSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Display options changed
        if (Symbol == null)
            return;
        PickupUserInput();
        var model = PlotModel;

        string group = "maintrend.title";
        if (Toggle(model, group, true, $"{Session.SymbolBase}{Session.SymbolQuote}{Interval.Name}{Session.TrendType}"))
        {
            SettingsZigZag mainTrend = Session.TrendType == TrendType.Primary ? GlobalData.Settings.Trend.Primary : GlobalData.Settings.Trend.Secondary;
            var mainIndicator = TrendZigZagIndicatorList[(mainTrend.TrendType, mainTrend.UseHighLow)];
            CryptoTrendIndicator trendIndicator = TrendInterval.InterpretZigZagPoints(mainIndicator, null);
            model.Title = $"{Session.SymbolBase}{Session.SymbolQuote} {Interval.Name} " +
                $"{trendIndicator} candles={mainIndicator.CandleCount} points={mainIndicator.ZigZagList.Count}";
        }

        // Draw trend zigzag
        group = "candles.zigzag";
        if (Toggle(model, group, Session.TrendShowZigZag, Session.TrendType.ToString()))
        {
            RemoveFromChart(model, group);
            SettingsZigZag mainTrend = Session.TrendType == TrendType.Primary ? GlobalData.Settings.Trend.Primary : GlobalData.Settings.Trend.Secondary;
            var mainIndicator = TrendZigZagIndicatorList[(mainTrend.TrendType, mainTrend.UseHighLow)];
            ZigZag.Draw(model, mainIndicator.ZigZagList, "maintrend",
                OxyColors.White, Session.MinDate, Session.MaxDate, group, "zigzag");
        }

        // Support/resistance (open point 46); redrawn when a candle arrives or the symbol changes
        group = "candles.supportresistance";
        if (Toggle(model, group, Session.ShowSupportResistance,
            $"{Session.SymbolBase}{Session.SymbolQuote}{Interval.Name}{lastCandleTime.Minutes}"))
        {
            RemoveFromChart(model, group);
            //SupportResistanceOverlay.Draw(model, WindowCandleList, group);
            // The same input as the Photino chart: the whole live list, or the window of a
            // position. The window plus warmup gave other pivots, so other levels.
            List<CryptoCandle> srCandles = WindowStart == null && Symbol != null
                ? [.. Symbol.GetSymbolInterval(Interval.IntervalPeriod).CandleList.GetSnapshot().Select(kv => kv.Value)]
                : WindowCandleList;
            SupportResistanceOverlay.Draw(model, srCandles, group);
        }

        if (_refreshChart && sender != null)
        {
            model.InvalidatePlot(true);
            OnPropertyChanged(nameof(ChartWindowViewModel.PlotModel));
            OnPropertyChanged(nameof(PlotView));
            _refreshChart = false;
        }
    }

    private void FibSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Display options changed
        if (Symbol == null)
            return;
        PickupUserInput();
        var model = PlotModel;

        // Draw FIB retracement
        string group = "fib.indicator";
        if (Toggle(model, group, Session.ShowFibRetracement))
            FibRetracement.Draw(model, Symbol, Interval,
                TrendZigZagIndicatorList[(Session.FibTrend == 0 ? TrendType.Primary : TrendType.Secondary, true)], group);

        // Draw FIB zigzag
        group = "fib.trendlines";
        if (Toggle(model, group, Session.ShowFibZigZag, Session.FibTrend.ToString()))
        {
            RemoveFromChart(model, group);
            ZigZag.Draw(model,
                TrendZigZagIndicatorList[(Session.FibTrend == 0 ? TrendType.Primary : TrendType.Secondary, true)].ZigZagList,
                "fib", OxyColors.White, Session.MinDate, Session.MaxDate, group, "fibZigzag");
        }

        if (_refreshChart && sender != null)
        {
            model.InvalidatePlot(true);
            OnPropertyChanged(nameof(PlotModel));
            OnPropertyChanged(nameof(PlotView));
            _refreshChart = false;
        }
    }

    /// <summary>
    /// True after a double click in the chart: the indicator panels (Stoch/RSI/Lux, MACD and the
    /// barometer) are hidden so the candles get the height; the volume panel stays. Only for this
    /// window and not saved, the display options themselves are untouched.
    /// </summary>
    private bool _indicatorPanelsHidden;

    private bool ShowStochNow => Session.ShowStoch && !_indicatorPanelsHidden;
    private bool ShowRsiNow => Session.ShowRsi && !_indicatorPanelsHidden;
    private bool ShowLuxNow => Session.ShowLux && !_indicatorPanelsHidden;
    private bool ShowMacdNow => Session.ShowMacd && !_indicatorPanelsHidden;
    private bool ShowBarometerNow => Session.ShowBarometer && !_indicatorPanelsHidden;

    /// <summary>Hide or show the indicator panels, see <see cref="_indicatorPanelsHidden"/>.</summary>
    private void ToggleIndicatorPanels()
    {
        if (Symbol == null || Interval == null || IsCalculating)
            return;
        _indicatorPanelsHidden = !_indicatorPanelsHidden;
        DisplayOptionsChanged(this, null!);
    }

    private CandleTime lastCandleTime = CandleTime.MinValue;
    private DateTime? _previousWindowStart;
    private DateTime? _previousWindowEnd;
    private int? _previousWindowEmulatorRunId;

    /// <param name="zoneLockAlreadyHeld">True when the caller (SymbolOrIntervalChangedAsync) already
    /// holds Symbol.Data.ZoneLock for its whole load+calc+draw block — the SMC section below must
    /// not try to acquire it again itself in that case (not because it would deadlock — Wait(0) never
    /// blocks — but because a failed Wait(0) there would otherwise be indistinguishable from "the live
    /// engine is using it right now", incorrectly skipping Detect even though it's already safe to run).
    /// False when invoked directly as the DisplayOptions.PropertyChanged handler (e.g. the user flips
    /// the "Show SMC zones" checkbox), where nothing holds the lock yet and it must be taken here.</param>
    private void DisplayOptionsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e, bool zoneLockAlreadyHeld = false)
    {
        // Display options changed
        if (Symbol == null)
            return;
        PickupUserInput();

        // Keep panel proportions in sync — oscillator panel is active when stoch OR rsi is
        // enabled, MACD and volume panels each have their own toggle.
        // The barometer line opens the oscillator panel for a 0..100 figure, otherwise a panel of its own.
        //bool barometerInOscillator = Session.ShowBarometer && BarometerOverlay.InOscillatorPanel();
        //AdjustPanels(Session.ShowStoch || Session.ShowRsi || Session.ShowLux || barometerInOscillator, Session.ShowMacd, Session.ShowVolume,
        //    Session.ShowBarometer && !barometerInOscillator);
        // The ...Now flags are false while a double click hid the indicator panels (ToggleIndicatorPanels)
        bool barometerInOscillator = ShowBarometerNow && BarometerOverlay.InOscillatorPanel();
        AdjustPanels(ShowStochNow || ShowRsiNow || ShowLuxNow || barometerInOscillator, ShowMacdNow, Session.ShowVolume,
            ShowBarometerNow && !barometerInOscillator);

        SettingsZigZag mainTrend = Session.TrendType == TrendType.Primary ? GlobalData.Settings.Trend.Primary : GlobalData.Settings.Trend.Secondary;
        var mainIndicator = TrendZigZagIndicatorList[(mainTrend.TrendType, mainTrend.UseHighLow)];
        var model = PlotModel;

        // Draw double top/bottom
        string group = "dtb";
        if (Toggle(model, group, Session.ShowDtb)) // Test double top/bottom
            Dtb.Draw(model, Interval, mainIndicator, group);

        // Draw DLZ zones
        group = "dlz.zones";
        if (Toggle(model, group, Session.ShowDlzZones))
            DlzZones.Draw(model, Symbol, Session.MinDate, Session.MaxDate, group);

        // Draw FVG zones
        group = "fvg.zones";
        if (Toggle(model, group, Session.ShowFvgZones))
            FvgZones.Draw(model, Symbol, Session.MinDate, Session.MaxDate, group);

        // Draw SMC zones (Order Blocks). The detector runs synchronously on toggle for every
        // SMC-enabled interval (Settings.Signal.ZonesSmc), results are kept in
        // CryptoSymbolInterval.SmcZones and rendered directly. In the live scanner the same
        // ZoneSmc.Detect is driven by SignalPrepare on the interval boundary.
        //
        // Locking: ZoneSmc.Detect's incremental path mutates the live SmcZones list in place
        // (Add/Sort/RemoveRange), which is not safe if the live engine's SignalPrepare-driven Detect
        // call (on a background thread) runs at the same time. When zoneLockAlreadyHeld is true
        // (called from SymbolOrIntervalChangedAsync, which holds the lock for its whole block) that's
        // already covered — taking it again here is unnecessary (SemaphoreSlim isn't reentrant, so a
        // second Wait(0) would just always fail, which is harmless but pointless). Otherwise (the
        // direct DisplayOptions.PropertyChanged handler, e.g. the user flipping the "Show SMC zones"
        // checkbox) nothing holds the lock yet, so take it non-blocking here — mirrors SignalPrepare's
        // own Wait(0) guard: if the engine is mid-recalculation for this symbol, skip Detect for this
        // redraw and show whatever SmcZones already holds; the next toggle/redraw retries.
        group = "smc.zones";
        if (Toggle(model, group, Session.ShowSmcZones))
        {
            //bool tookLock = !zoneLockAlreadyHeld && Symbol.Data.ZoneLock.Wait(0);
            //if (zoneLockAlreadyHeld || tookLock)
            //{
            //    try
            //    {
            //        foreach (string smcIntervalName in GlobalData.Settings.Signal.ZonesSmc.IntervalList)
            //        {
            //            if (GlobalData.IntervalListPeriodName.TryGetValue(smcIntervalName, out CryptoInterval? smcInterval))
            //                Core.Zones.ZoneSmc.Detect(Symbol, smcInterval);
            //        }
            //    }
            //    finally
            //    {
            //        if (tookLock)
            //            Symbol.Data.ZoneLock.Release();
            //    }
            //}
            // The same detection as the Photino chart (SmcChartSelection in Core)
            SmcChartSelection.Detect(Symbol, zoneLockAlreadyHeld);
            SmcZones.Draw(model, Symbol, Session.MinDate, Session.MaxDate, group);
        }

        // Draw Nadaraya Watson Envelope (non repainting)
        group = "nwe.notrepainting";
        if (Toggle(model, group, Session.ShowNwe))
            Nwe.Draw(model, WindowCandleSource, Interval, Session.MinDate, Session.MaxDate, false, group);

        // Draw Nadaraya Watson Envelope (repainting)
        group = "nwe.repainting";
        if (Toggle(model, group, Session.ShowNweRepainting))
            Nwe.Draw(model, WindowCandleSource, Interval, Session.MinDate, Session.MaxDate, true, group);

        // Draw Bollinger Bands
        group = "bb";
        if (Toggle(model, group, Session.ShowBollingerBand))
            Bollingerbands.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);

        // Draw Keltner Channel
        group = "kc";
        if (Toggle(model, group, Session.ShowKeltnerChannel))
            KeltnerChannel.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);

        // Draw plugin overlays
        foreach (var overlay in CryptoScanner.Core.Contracts.PluginManager.ChartOverlays)
        {
            group = overlay.GroupKey;
            bool isOn = Session.PluginOverlayStates.TryGetValue(group, out bool v) && v;
            if (Toggle(model, group, isOn))
                overlay.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);
        }

        // Draw PSar
        group = "psar";
        if (Toggle(model, group, Session.ShowPSar))
            PSar.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);

        // Draw SMA lines
        //group = "sma";
        //if (Toggle(model, group, Session.ShowSmaLinesSbm))
        //{
        //    Sma.Draw(model, Symbol, Interval, WindowCandleList, 200, OxyColors.Red, Session.MinDate, Session.MaxDate, group);
        //    Sma.Draw(model, Symbol, Interval, WindowCandleList, 50, OxyColors.Orange, Session.MinDate, Session.MaxDate, group);
        //    Sma.Draw(model, Symbol, Interval, WindowCandleList, 20, OxyColors.Green, Session.MinDate, Session.MaxDate, group);
        //}
        // One group per line, as in the Photino chart: the SBM set switches all three on, and each
        // line can also be switched on by itself (SMA 20 / SMA 50 / SMA 200 in the overlay list).
        group = "sma200";
        if (Toggle(model, group, Session.ShowSma200 || Session.ShowSmaLinesSbm))
            Sma.Draw(model, Symbol, Interval, WindowCandleList, 200, OxyColors.Red, Session.MinDate, Session.MaxDate, group);
        group = "sma50";
        if (Toggle(model, group, Session.ShowSma50 || Session.ShowSmaLinesSbm))
            Sma.Draw(model, Symbol, Interval, WindowCandleList, 50, OxyColors.Orange, Session.MinDate, Session.MaxDate, group);
        group = "sma20";
        if (Toggle(model, group, Session.ShowSma20 || Session.ShowSmaLinesSbm))
            Sma.Draw(model, Symbol, Interval, WindowCandleList, 20, OxyColors.Green, Session.MinDate, Session.MaxDate, group);

        // BBMA is now drawn dynamically via PluginManager.ChartOverlays below (Bbma plugin).


        // Draw Stochastic lines (%K / %D)
        group = "stoch";
        if (Toggle(model, group, ShowStochNow))
            Stoch.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);

        group = "stoch.tresholds";
        if (Toggle(model, group, ShowStochNow))
            Stoch.DrawLines(model, group);


        // Draw RSI(14) line
        group = "rsi";
        if (Toggle(model, group, ShowRsiNow))
            Rsi.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);

        group = "rsi.tresholds";
        if (Toggle(model, group, ShowRsiNow))
            Rsi.DrawLines(model, group);

        // Draw the Lux (RSI Multi Length [LuxAlgo], 5m) line in the shared oscillator panel
        group = "lux";
        if (Toggle(model, group, ShowLuxNow))
            Lux.Draw(model, WindowCandleSource, Interval, Session.MinDate, Session.MaxDate, group);

        //// Draw Bollinger %B (pink) + band width (red widening / green narrowing) in the oscillator panel
        //group = "bbpercent";
        //if (Toggle(model, group, Session.ShowBbPercent))
        //    Bollingerbands.DrawPercentWidth(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);

        // Draw MACD (line + signal + histogram) in dedicated sub-panel (auto-range "macd" Y axis)
        group = "macd";
        if (Toggle(model, group, ShowMacdNow))
            Macd.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);

        group = "macd.tresholds";
        if (Toggle(model, group, ShowMacdNow))
            Macd.DrawLines(model, group);

        // Draw Volume bars in dedicated sub-panel (auto-range "volume" Y axis)
        group = "volume";
        //if (Toggle(model, group, Session.ShowVolume))
        //    Volume.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);
        // With the running candle, as the Photino chart: its volume so far is part of the picture.
        // Keyed on the last candle as well, so a new candle redraws the bars.
        if (Toggle(model, group, Session.ShowVolume, Session.IntervalName + lastCandleTime.Minutes.ToString()))
        {
            RemoveFromChart(model, group);
            Volume.Draw(model, Symbol, Interval, WindowCandleListWithRunning(), Session.MinDate, Session.MaxDate, group);
        }


        // Other options
        // Draw candles (note: we draw additional candles each minutes if needed)
        group = "candles";
        if (Toggle(model, group, Session.ShowCandles, Session.IntervalName + lastCandleTime.Minutes.ToString()))
        {
            // A new candle draws the series again; the old one goes first, or both stay on the chart
            RemoveFromChart(model, group);
            lastCandleTime = Candles.Draw(model, Symbol, Interval, WindowCandleList, Session.MinDate, Session.MaxDate, group);
        }

        // The figure of the dashboard barometer graph, in the oscillator panel (0..100) or in a panel
        // of its own (AdjustPanels above made the right one). Redrawn when a candle arrives and when
        // another figure or interval is picked on the dashboard, see BarometerChartOverlay.
        group = BarometerChartOverlay.OverlayKey;
        ApplicationStateService? barometerState = GlobalData.GetService<ApplicationStateService>();
        if (Toggle(model, group, ShowBarometerNow,
            $"{barometerState?.BarometerGraphValue}/{barometerState?.BarometerInterval}/{Session.SymbolQuote}/{Interval.Name}/{lastCandleTime.Minutes}"))
        {
            RemoveFromChart(model, group);
            //BarometerOverlay.Draw(model, WindowCandleList, Interval, Session.SymbolQuote, Session.MinDate, Session.MaxDate, group);
            // A point on the running candle too, as the Photino chart
            BarometerOverlay.Draw(model, WindowCandleListWithRunning(), Interval, Session.SymbolQuote, Session.MinDate, Session.MaxDate, group);
        }

        // Draw pivots
        group = "pivots";
        if (Toggle(model, group, Session.ShowPoints))
            //Points.Draw(model, mainIndicator.PivotList, Session.MinDate, Session.MaxDate, group);
            // The points of the zigzag itself, which alternate high and low: the PivotList holds every
            // local high and low before the zigzag filtered them, so two highs in a row showed up
            // there (Marius, 15-10-2026: "ik wil de ruwe lijst niet eens zien")
            Points.Draw(model, mainIndicator.ZigZagList, Session.MinDate, Session.MaxDate, group);

        // The window this refresh is for: part of the "positions"/"signals" keys below, so switching to
        // another position (another WindowStart/WindowEnd, or another WindowEmulatorRunId) always
        // redraws them. Without this, Toggle's key only depended on the ShowSignals/ShowPositions
        // checkbox (plus, for positions, which sub-panels are open) - a value that does not change when
        // the emulator's position grid opens a DIFFERENT position of the same symbol/interval in the
        // same chart window, so Toggle reported "nothing changed" and the stale (or empty) overlay of
        // the previous position was left standing while the candles underneath it were redrawn fine
        // (14-12-2026).
        string windowKey = $"{WindowStart:O}|{WindowEnd:O}|{WindowEmulatorRunId}";

        // Draw signals
        group = "signals";
        if (Toggle(model, group, Session.ShowSignals, windowKey))
            //Signals.Draw(model, SignalList, Session.MinDate, Session.MaxDate, group);
            // Up to the end of the running candle, as the positions and the Photino chart: a 5m
            // signal inside the running hour belongs on the 1h chart now, not once the hour closed
            Signals.Draw(model, SignalList, Session.MinDate, Session.MaxDate + Interval.Duration, group);

        // Draw signals
        group = "positions";
        //if (Toggle(model, group, Session.ShowPositions))
        //    // Same bound as the load: open levels run on to the end of the running candle, not to
        //    // its start, or a position opened during that candle is drawn from right to left.
        //    Positions.Draw(model, Symbol, PositionList, Interval, Session.MinDate, Session.MaxDate + Interval.Duration, group);
        // The open moment also runs through the sub-panels, so the set of panels is part of the key:
        // a panel switched on gets its line, and a line never outlives the axis it stands on.
        List<string> subPanelAxisKeys = model.Axes
            .Where(a => a.Key == "stoch" || a.Key == "macd" || a.Key == "volume" || a.Key == BarometerOverlay.AxisKey)
            .Select(a => a.Key)
            .ToList();
        if (Toggle(model, group, Session.ShowPositions, windowKey + "|" + string.Join(",", subPanelAxisKeys)))
        {
            RemoveFromChart(model, group);
            // Same bound as the load: open levels run on to the end of the running candle, not to
            // its start, or a position opened during that candle is drawn from right to left.
            Positions.Draw(model, Symbol, WindowCandleSource, PositionList, Interval, Session.MinDate, Session.MaxDate + Interval.Duration, group, subPanelAxisKeys);
        }

        // The signal the chart was opened from. Independent of the "signals" checkbox: the user asked
        // for this one signal. The bounds are part of the key, so the line keeps clear of the wicks
        // of a candle that is still running.
        group = "signalmarker";
        ChartSignalMarker? marker = SignalMarker;
        bool showMarker = false;
        string markerKey = "";
        CandleTime markerTime = default;
        (decimal Top, decimal Above, decimal Below, decimal Bottom) markerBounds = default;
        if (marker != null)
        {
            markerTime = marker.GetCandleOpenTime(Interval.Duration);
            showMarker = markerTime >= Session.MinDate && markerTime <= Session.MaxDate + Interval.Duration;
            if (showMarker)
            {
                markerBounds = marker.GetLineBounds(WindowCandleListWithRunning(), markerTime);
                markerKey = $"{windowKey}|{marker}|{markerBounds}|{string.Join(",", subPanelAxisKeys)}|";
            }
        }
        if (Toggle(model, group, showMarker, markerKey))
        {
            RemoveFromChart(model, group);
            Signals.DrawMarker(model, marker!, markerTime, markerBounds, group, subPanelAxisKeys);
        }


        if (_refreshChart && sender != null)
        {
            model.InvalidatePlot(true);
            OnPropertyChanged(nameof(ChartWindowViewModel.PlotModel));
            OnPropertyChanged(nameof(PlotView));
            _refreshChart = false;
        }
        else
        {
            // Manual invocation (sender == null) from Calculate. Calculate calls
            // InvalidatePlot(true) itself later, BUT if Show() runs before that point the
            // very first OxyPlot layout pass tries to render the freshly-added annotations
            // without their XAxis/YAxis being resolved yet (PlotBase only calls Update when
            // isUpdateRequired is set, which InvalidatePlot would do). Force a non-data
            // model update right here so EnsureAxes runs and every annotation we just added
            // has its axes wired — fixes NRE in PlotElementUtilities.GetClippingRect during
            // ChartWindow.Show() on the initial layout pass.
            ((IPlotModel)model).Update(false);
        }
    }

    [RelayCommand]
    private async Task Calculate()
    {
        await SymbolOrIntervalChangedAsync(true);
    }

    [RelayCommand]
    private async Task Refresh()
    {
        await SymbolOrIntervalChangedAsync(false);
    }

    // ------------------------------------------------------------------------------------------
    // Auto refresh, the same as the Photino chart: every 15 seconds a cheap signature of the live
    // data (ChartDataSignature in Core), and only when it changed a refresh. Without it the running
    // candle never moved and a fill or a new signal only showed up after Refresh.
    // ------------------------------------------------------------------------------------------
    private const int AutoRefreshSeconds = 15;

    // Set when the symbol, interval or window changed, cleared once ZoomLast fitted the chart on it.
    // An overlay toggle, a colour change or the auto refresh keeps the zoom and position the user set.
    private bool _zoomToLastPending = true;

    // Position charts only load [position lifetime ± WindowMarginCandles] (see PrepareSessionDataAsync)
    // so a multi-month run's tens of thousands of candles aren't all pulled in at once. Set by
    // ExtendWindowBackwardIfNeeded once the user pans/zooms within WindowMarginCandles of that left
    // edge: the CandleTime the window must now reach back to. Null while no backfill is outstanding;
    // reset to null whenever the symbol, interval or window changes (a new position starts fresh).
    private CandleTime? _backfillMinDate;
    private readonly Avalonia.Threading.DispatcherTimer _autoRefreshTimer;
    private string _dataSignature = "";

    private void AutoRefreshTick()
    {
        if (GlobalData.ApplicationIsClosing || Symbol == null || Interval == null || IsCalculating)
            return;
        try
        {
            string signature = ChartDataSignature.Build(Symbol, Interval.IntervalPeriod, WindowStart, WindowEnd, Session.ShowPositions);
            if (signature == _dataSignature)
                return;
            bool first = _dataSignature == "";
            _dataSignature = signature;
            // The first tick only takes the signature of what the chart was just built from
            if (first)
                return;

            // The layers that follow the live data are drawn again: the candles (the running one
            // moves without a new key), the volume and the barometer line, and the signals and
            // positions are read again.
            var model = PlotModel;
            foreach (string group in new[] { "candles", "volume", "signals", "positions" })
            {
                RemoveFromChart(model, group);
                optionsInChart[group] = "";
            }
            optionsInChart[BarometerChartOverlay.OverlayKey] = "";
            lastLoadedSignalsAndPositions = CandleTime.MinValue;

            _ = SymbolOrIntervalChangedAsync(false);
        }
        catch (Exception error)
        {
            // A refresh that cannot even determine what changed must never take the timer down
            ScannerLog.Logger.Error(error, "Chart auto refresh");
        }
    }

    [RelayCommand]
    private void ZoomLast()
    {
        if (Symbol != null && PlotView.Model != null && WindowCandleList.Count > 0)
        {
            decimal l = decimal.MaxValue;
            decimal h = decimal.MinValue;

            CryptoCandle xfirst;
            CryptoCandle xlast;

            if (WindowStart.HasValue)
            {
                // Explicit window (emulator: a position's lifetime ± margin) → zoom to the whole drawn
                // window [MinDate, MaxDate]; the Y range comes from the candles inside it. Iterate the
                // bounded WindowCandleList (a few hundred candles) instead of the full history, skipping
                // the leading warmup candles (< MinDate) that the list carries for the indicators.
                xfirst = default;
                xlast = default;
                var min = Session.MinDate + (WindowMarginCandles - 30) * Interval.Duration;
                var max = Session.MaxDate - (WindowMarginCandles - 30) * Interval.Duration;

                foreach (var c in WindowCandleList)
                {
                    if (c.OpenTime < min)
                        continue;
                    if (c.OpenTime > max)
                        break;
                    if (xfirst.OpenTime == 0)
                        xfirst = c;
                    xlast = c;
                    if (c.High > h)
                        h = c.High;
                    if (c.Low < l)
                        l = c.Low;
                }
                if (xfirst.OpenTime == 0)
                    return; // no candles in the window
            }
            else
            {
                // Anchor the zoom on the last candle in the window (≤ Session.MaxDate) and walk back
                // CandleCountZoom candles. WindowCandleList is bounded and ends at MaxDate, so its last
                // element is that anchor and we just walk back over the list's tail — no full-history scan.
                CryptoCandle candleLast = WindowCandleList[^1];
                xlast = candleLast;
                xfirst = candleLast;

                int count = GlobalData.Settings.Signal.ZonesDlz.CandleCountZoom;
                for (int i = WindowCandleList.Count - 1; i >= 0 && count > 0; i--, count--)
                {
                    CryptoCandle candle = WindowCandleList[i];
                    if (candle.High > h)
                        h = candle.High;
                    if (candle.Low < l)
                        l = candle.Low;
                    if (candle.Date < xfirst.Date)
                        xfirst = candle;
                }
            }




            int extra = 5;
            if (Session.ShowFibRetracement)
                extra = 25;
            // X axis
            double xMin = xfirst.OpenTime.Minutes - 5 * Interval.Duration;
            double xMax = xlast.OpenTime.Minutes + extra * Interval.Duration;
            PlotView.ActualModel.Axes[0].Reset();
            PlotView.ActualModel.Axes[0].Minimum = xMin;
            PlotView.ActualModel.Axes[0].Maximum = xMax;

            // Y axis
            l -= 0.02m * l;
            h += 0.02m * h;
            PlotView.ActualModel.Axes[1].Reset();
            PlotView.ActualModel.Axes[1].Minimum = (double)l;
            PlotView.ActualModel.Axes[1].Maximum = (double)h;

            // Pass the explicit zoom range so the tick step is computed from the zoomed window,
            // not from ActualMinimum/Maximum which Reset() just set to the full data range.
            UpdateAxisTicks(PlotView.ActualModel.Axes[0], xMin, xMax);
            PlotModel?.InvalidatePlot(true);
            OnPropertyChanged(nameof(PlotModel));
        }
    }

    /// <summary>
    /// Called after the window's first OxyPlot render so that ActualMinimum/ActualMaximum
    /// are valid. Re-applies the correct axis tick spacing without resetting the zoom level.
    /// </summary>
    public void RefreshAxisTicks()
    {
        if (PlotView?.ActualModel?.Axes.Count > 0)
        {
            UpdateAxisTicks(PlotView.ActualModel.Axes[0]);
            PlotModel?.InvalidatePlot(false);
        }
    }

    //public async Task RenderChartToImage()
    //{
    //    var pngExporter = new OxyPlot.PngExporter { Width = 1200, Height = 800 };
    //    using var stream = new MemoryStream();
    //    pngExporter.Export(PlotModel, stream);
    //    stream.Object = 0;

    //    // Convert to Avalonia Bitmap
    //    var bitmap = new Avalonia.Media.Imaging.Bitmap(stream);
    //    OnPropertyChanged(nameof(ChartBitmap)); // Bind to Image
    //}


    // Display
    private void ShowProgress(string text)
    {
        WindowTitle = text;
    }


    private bool IsMeasuring = false;
    private double? mouseDownPointX = null;
    private double? mouseDownPointY = null;
    private RectangleAnnotation? lastRectangle = null;

    private void PlotModel_MouseDown(object? sender, OxyMouseDownEventArgs e)
    {
        // start a measurement
        if (!IsMeasuring && e.ChangedButton == OxyMouseButton.Left && e.IsShiftDown)
        {
            mouseDownPointX = e.Position.X;
            mouseDownPointY = e.Position.Y;
            IsMeasuring = true;
            e.Handled = true;
            return;
        }

        // stop the measurement, the rectangle stay's until next mouse click
        if (IsMeasuring && e.ChangedButton == OxyMouseButton.Left && !e.IsShiftDown)
        {
            IsMeasuring = false;
            e.Handled = true;
            return;
        }

        // remove the measurement rectangle if it existed
        if (!IsMeasuring && e.ChangedButton == OxyMouseButton.Left && lastRectangle != null)
        {
            if (lastRectangle != null)
            {
                PlotModel?.Annotations.Remove(lastRectangle);
                lastRectangle = null;
                mouseDownPointX = null;
                e.Handled = true;
            }
            return;
        }
    }

    /// <summary>
    /// Update the crosshair and show some information
    /// </summary>
    private void PlotModel_MouseMove(object? sender, OxyMouseEventArgs e)
    {
        var model = PlotModel;
        if (Symbol != null && CrossHairY != null && CrossHairX != null)
        {
            var screenPoint = new ScreenPoint(e.Position.X, e.Position.Y);
            double x = model.Axes[0].InverseTransform(screenPoint.X);
            double y = model.Axes[1].InverseTransform(screenPoint.Y);

            // When the cursor is outside the plotted data, InverseTransform returns values far outside
            // the axis. (uint)x would then wrap and CandleTime.ToDateTime would overflow — which threw on
            // EVERY mouse move and was logged twice each time (the real cause of the chart feeling slow).
            if (x < 0 || x > MaxAxisMinutes)
                return;

            var symbolInterval = Symbol.GetSymbolInterval(Session.ActiveInterval);
            CandleTime unix = new CandleTime((uint)x) + symbolInterval.Interval.Duration / 2;
            unix = IntervalTools.StartOfIntervalCandle(unix, symbolInterval.Interval.Duration);
            if (unix < 0)
                return;

            try
            {

                // Update crosshair coordinates
                CrossHairX.X = unix.Minutes;
                CrossHairY.Y = y;
                CrossHairX.LineStyle = LineStyle.DashDot;
                CrossHairY.LineStyle = LineStyle.DashDot;

                // Keep the stoch-panel vertical crosshair in sync when the panel is visible.
                if (CrossHairXStoch != null)
                {
                    CrossHairXStoch.X = unix.Minutes;
                    CrossHairXStoch.LineStyle = LineStyle.DashDot;
                }

                // Same for the MACD-panel crosshair.
                if (CrossHairXMacd != null)
                {
                    CrossHairXMacd.X = unix.Minutes;
                    CrossHairXMacd.LineStyle = LineStyle.DashDot;
                }

                // Same for the volume-panel crosshair.
                if (CrossHairXVolume != null)
                {
                    CrossHairXVolume.X = unix.Minutes;
                    CrossHairXVolume.LineStyle = LineStyle.DashDot;
                }

                // Same for the barometer-panel crosshair.
                if (CrossHairXBarometer != null)
                {
                    CrossHairXBarometer.X = unix.Minutes;
                    CrossHairXBarometer.LineStyle = LineStyle.DashDot;
                }

                string subtitle;
                if (TryGetWindowCandle(symbolInterval, unix, out CryptoCandle candle))
                {
                    subtitle = $"{candle.Date.ToLocalTime():ddd yyyy-MM-dd HH:mm}, price: {y.ToString(Symbol.PriceDisplayFormat)}";
                    subtitle += $" (O: {candle.Open.ToString(Symbol.PriceDisplayFormat)}";
                    subtitle += $" H: {candle.High.ToString(Symbol.PriceDisplayFormat)}";
                    subtitle += $" L: {candle.Low.ToString(Symbol.PriceDisplayFormat)}";
                    subtitle += $" C: {candle.Close.ToString(Symbol.PriceDisplayFormat)}";
                    subtitle += $" V: {candle.Volume.ToString0()})";
                }
                else
                {
                    DateTime date = unix.ToDateTime();
                    subtitle = $"{date.ToLocalTime():yyyy-MM-dd HH:mm}, price: {y.ToString(Symbol.PriceDisplayFormat)}";
                }
                model.Subtitle = subtitle;

                PlotView.InvalidatePlot(true);
            }
            catch (Exception error)
            {
                ScannerLog.Logger.Error(error, "Calculate error");
                ScannerLog.Logger.Info("PlotModel_MouseMove.Error " + error.ToString());
            }
        }

        //if (IsMeasuring Control.ModifierKeys == Keys.Shift && mouseDownPointX != null && mouseDownPointY != null)
        if (IsMeasuring && mouseDownPointX != null && mouseDownPointY != null)
        {
            ScreenPoint mouseUpPoint = new(e.Position.X, e.Position.Y);
            // assuming your x-axis is at the bottom and your y-axis is at the left.
            Axis? xAxis = model!.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom);
            Axis? yAxis = model!.Axes.FirstOrDefault(a => a.Position == AxisPosition.Right);
            if (xAxis == null || yAxis == null)
                return;

            double xstart = xAxis.InverseTransform((double)mouseDownPointX);
            double ystart = yAxis.InverseTransform((double)mouseDownPointY);
            double xend = xAxis.InverseTransform(mouseUpPoint.X);
            double yend = yAxis.InverseTransform(mouseUpPoint.Y);
            double perc = 100 * (yend - ystart) / Math.Min(yend, ystart);
            WindowTitle = $"{Session.SymbolBase}{Session.SymbolQuote} {perc:N2}%";

            if (lastRectangle != null)
                model.Annotations.Remove(lastRectangle);

            lastRectangle = new RectangleAnnotation
            {
                Layer = AnnotationLayer.BelowSeries,
                MinimumX = xstart,
                MaximumX = xend,
                MinimumY = ystart,
                MaximumY = yend,
                TextRotation = 0,
                Text = $"{perc:N2}%",
                Fill = OxyColor.FromAColor(99, OxyColors.Blue),
                Stroke = OxyColors.Black,
                StrokeThickness = 2
            };
            model.Annotations.Add(lastRectangle);
        }

        model.InvalidatePlot(true);
        OnPropertyChanged(nameof(PlotModel));
        OnPropertyChanged(nameof(PlotView));
    }



    public void OnClosing()
    {
        _autoRefreshTimer.Stop();
        foreach (var overlay in PluginManager.ChartOverlays)
            overlay.RequestRedraw -= OnOverlayRequestRedraw;
        WeakReferenceMessenger.Default.Unregister<BarometerGraphChangedMessage>(this);
        SaveSessionSettings();
    }

    /// <summary>
    /// The dashboard barometer graph shows another figure or interval. Only the barometer line depends
    /// on that: its Toggle key holds the dashboard choice, so the normal redraw of the display options
    /// replaces just that line and leaves everything else as it is. Skipped while the chart is loading;
    /// that load draws the line with the new choice anyway.
    /// </summary>
    private void OnBarometerGraphChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (Symbol == null || Interval == null || IsCalculating || !ShowBarometerNow)
                return;
            DisplayOptionsChanged(this, null!);
        });
    }

    // Fired (on a background thread) when an overlay has new data; RequestRefresh marshals
    // the redraw onto the UI thread itself.
    private void OnOverlayRequestRedraw() => RequestRefresh();


    // Candles of context drawn on each side of the position's lifetime when opening from a position.
    // Public so the emulator's "Fetch candles" step (MainWindowViewModel.FetchCandlesAsync) can fetch
    // enough history per interval up front for the chart to ever need — see WindowCalcWarmupCandles.
    public const int WindowMarginCandles = 200;

    // Extra candles loaded BEFORE the visible window purely to warm up the indicators. The longest
    // lookback we draw is SMA(200), so the windowed candle list starts this many candles before
    // MinDate; every indicator value at MinDate is then fully warmed up, identical to computing over
    // the whole history — but without paying for the whole history.
    // Public for the same reason as WindowMarginCandles above.
    public const int WindowCalcWarmupCandles = 300;

    /// <summary>
    /// The single windowed candle list every drawer computes AND renders from. Built once per refresh
    /// (BuildWindowCandleList) from [MinDate - warmup .. MaxDate]; ascending by OpenTime. This is the
    /// fix for the chart being unusable on huge histories: indicators (EMA/ATR/BB/SMA/MACD/...) used to
    /// run over the FULL CryptoSymbolInterval.CandleList (tens of thousands of candles) per drawer.
    /// Now they run over this bounded slice instead. NEVER mutate the candles — they are shared with
    /// the live scanner / emulator engine; this list only references them.
    /// </summary>
    private List<CryptoCandle> WindowCandleList { get; } = [];

    /// <summary>
    /// Emulator review only (<see cref="WindowStart"/> set): this window's own copy of the candles it
    /// needs, loaded straight from candles.db by <see cref="LoadWindowCandlesFromDb"/>. Kept separate
    /// from the live/replay-shared <see cref="CryptoSymbolInterval.CandleList"/> - an actively running
    /// emulation prunes that shared list on its OWN simulated clock (CandleTools.CleanCandleDataAsync),
    /// so a review chart reading an older, finished run's window from it saw candles and the crosshair
    /// readout change or vanish mid-view while another run executed. See <see cref="TryGetWindowCandle"/>.
    /// </summary>
    private readonly CryptoCandleList ReviewCandleCache = [];

    /// <summary>
    /// The candle list the drawers that need a whole list read from, with the same choice as
    /// <see cref="TryGetWindowCandle"/>.
    /// </summary>
    private CryptoCandleList WindowCandleSource => WindowStart.HasValue
        ? ReviewCandleCache
        : Symbol.GetSymbolInterval(Interval.IntervalPeriod).CandleList;

    /// <summary>
    /// Emulator review only: the pivots from this window's own candles. Built from scratch every time,
    /// because scrolling back adds candles BEFORE the ones already fed and the ZigZag only accepts them
    /// in order. The layers that depend on the extended window are dropped, so they are drawn again.
    /// </summary>
    private void CalculateReviewPivots()
    {
        ResetZigZagIndicators();
        ZoneDlz.CalculatePivotsForWindow(ReviewCandleCache, Interval, Session.MinDate, Session.MaxDate, TrendZigZagIndicatorList);

        foreach (string group in new[] { "maintrend.title", "candles.zigzag", "fib.indicator", "fib.trendlines",
            "dtb", "nwe.notrepainting", "nwe.repainting", "lux" })
        {
            RemoveFromChart(PlotView.Model, group);
            optionsInChart[group] = "";
        }
    }

    /// <summary>
    /// The one place every candle-by-time lookup in this view model goes through: the review cache
    /// while <see cref="WindowStart"/> is set (emulator), the live/replay-shared list otherwise (the
    /// live scanner, unchanged). See <see cref="ReviewCandleCache"/> for why the two must not mix.
    /// </summary>
    private bool TryGetWindowCandle(CryptoSymbolInterval? symbolInterval, CandleTime time, out CryptoCandle candle)
    {
        if (WindowStart.HasValue)
            return ReviewCandleCache.TryGetValue(time, out candle);
        candle = default;
        return symbolInterval != null && symbolInterval.CandleList.TryGetValue(time, out candle);
    }

    /// <summary>
    /// <see cref="WindowCandleList"/> plus the candle(s) of the interval that is still running, built
    /// from the 1m candles the same way the candle series draws them (CandleTools.BuildRunningCandles).
    /// For the volume bars and the barometer line, which the Photino chart also carries up to the
    /// right edge. The indicators keep running on finished candles only.
    /// </summary>
    private List<CryptoCandle> WindowCandleListWithRunning()
    {
        if (WindowCandleList.Count == 0 || Symbol == null || Interval == null)
            return WindowCandleList;

        List<CryptoCandle> result = [.. WindowCandleList];
        CandleTime lastOpen = WindowCandleList[^1].OpenTime;
        foreach (CryptoCandle candle in CandleTools.BuildRunningCandles(Symbol, Interval, lastOpen, Session.MinDate, Session.MaxDate))
        {
            if (candle.OpenTime > lastOpen)
                result.Add(candle);
        }
        return result;
    }

    /// <summary>
    /// Optional explicit window for the chart. Null (live scanner) → the chart follows the clock.
    /// Set (emulator, opening the chart from a position) → the chart shows WindowStart..WindowEnd (the
    /// position's CreateTime..CloseTime) plus a fixed candle margin on each side, instead of the whole
    /// multi-month run. WindowEnd null (still-open position) falls back to WindowStart.
    /// </summary>
    //public DateTime? WindowStart { get; set; }
    //public DateTime? WindowEnd { get; set; }
    // With change notification since 06-11-2026: the window banner above the chart follows them.
    public DateTime? WindowStart
    {
        get => _windowStart;
        set
        {
            _windowStart = value;
            OnPropertyChanged(nameof(HasWindow));
            OnPropertyChanged(nameof(HasPositionNavigation));
            OnPropertyChanged(nameof(WindowBannerText));
        }
    }
    private DateTime? _windowStart;

    public DateTime? WindowEnd
    {
        get => _windowEnd;
        set
        {
            _windowEnd = value;
            OnPropertyChanged(nameof(WindowBannerText));
        }
    }
    private DateTime? _windowEnd;

    /// <summary>Whether the chart sits on a position window instead of the live market.</summary>
    public bool HasWindow => WindowStart != null;

    /// <summary>Caption of the window banner, the same text as the Photino chart.</summary>
    public string WindowBannerText
    {
        get
        {
            if (WindowStart == null)
                return "";

            DateTime start = WindowStart.Value.ToLocalTime();
            if (WindowEnd == null)
                return $"Position from {start:dd-MM HH:mm} (still open)";

            DateTime end = WindowEnd.Value.ToLocalTime();

            // Same day: the date once is enough, the rest is just the two times
            return end.Date == start.Date
                ? $"Position {start:dd-MM HH:mm} → {end:HH:mm}"
                : $"Position {start:dd-MM HH:mm} → {end:dd-MM HH:mm}";
        }
    }

    public string WindowBannerTooltip =>
        "The chart is showing this position instead of the live market. Candles come straight from "
        + "candles.db, so history older than the scanner keeps in memory is drawn too. "
        + "Click × to go back to now.";

    /// <summary>
    /// The "back to now" button next to the window banner. In the emulator the run stays selected,
    /// so its signals and positions remain on the chart.
    /// </summary>
    /// <summary>
    /// Steps to the previous (-1) or next (+1) position of the list the chart was opened from (the
    /// emulator's position grid), which then opens that position in this chart. Null when the chart
    /// was not opened from such a list.
    /// </summary>
    public Action<int>? PositionNavigator
    {
        get => _positionNavigator;
        set
        {
            _positionNavigator = value;
            OnPropertyChanged(nameof(HasPositionNavigation));
        }
    }
    private Action<int>? _positionNavigator;

    /// <summary>Whether the window banner shows the previous/next position buttons.</summary>
    public bool HasPositionNavigation => HasWindow && _positionNavigator != null;

    [RelayCommand]
    private void PreviousPosition() => PositionNavigator?.Invoke(-1);

    [RelayCommand]
    private void NextPosition() => PositionNavigator?.Invoke(1);

    [RelayCommand]
    private void LeaveWindow()
    {
        PositionNavigator = null;
        WindowStart = null;
        WindowEnd = null;
        if (!GlobalData.IsEmulatorMode)
            WindowEmulatorRunId = null;
        RequestRefresh();
    }

    /// <summary>
    /// Which run's signals/positions to show. Set (emulator, opening the chart from a run's position
    /// grid) → only that EmulatorRun's signals/positions. Null (live scanner) → only live ones
    /// (EmulatorRunId IS NULL). Without this the chart loaded every run's positions for the symbol at
    /// once, which was unreadable. See ExtraData.LoadSignalsForSymbol / LoadPositionsForSymbol.
    /// </summary>
    public int? WindowEmulatorRunId { get; set; }

    /// <summary>
    /// The signal the chart was opened from, drawn as a vertical line. Null when it was opened from
    /// anything else; dropped as soon as the chart moves to another symbol.
    /// </summary>
    public ChartSignalMarker? SignalMarker { get; set; }


    private async Task<(bool succes, string reason)> PrepareSessionDataAsync()
    {
        string reason = "";

        var exchange = GlobalData.ActiveExchange;
        if (exchange == null)
        {
            reason = "Exchange not found";
            ScannerLog.Logger.Info($"{reason}");
            return (false, reason);
        }

        if (!exchange.TryGetSymbolByPair(Session.SymbolBase + Session.SymbolQuote, out CryptoSymbol? symbol))
        {
            reason = "Symbol not found";
            ScannerLog.Logger.Info($"{reason}");
            return (false, reason);
        }

        var interval = GlobalData.IntervalList.Find(x => x.Name.Equals(Session.IntervalName));
        if (interval == null)
        {
            reason = "Interval not supported";
            ScannerLog.Logger.Info($"{reason}");
            return (false, reason);
        }

        // Reset dates if symbol/interval changed
        string displayedSymbol = optionsInChart["symbol"];
        string displayedInterval = optionsInChart["interval"];
        bool windowChanged = _previousWindowStart != WindowStart || _previousWindowEnd != WindowEnd || _previousWindowEmulatorRunId != WindowEmulatorRunId;

        if (displayedSymbol != symbol.Name || displayedInterval != interval.Name || Session.ForceCalculation || windowChanged)
        {
            ClearOptions(symbol.Name, interval.Name);
            Symbol = symbol;
            Interval = interval;
            SymbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
            lastLoadedSignalsAndPositions = CandleTime.MinValue;

            // ReviewCandleCache is keyed on CandleTime only, not per symbol (unlike the shared
            // CandleList, one instance per symbol+interval) - a new symbol/interval/position must not
            // see the previous one's candles under matching OpenTimes.
            ReviewCandleCache.Clear();

            // The marked signal belongs to one symbol; another interval of that symbol keeps it
            if (SignalMarker != null && (SignalMarker.SymbolBase != symbol.Base || SignalMarker.SymbolQuote != symbol.Quote))
                SignalMarker = null;

            Session.IntervalName = Interval.Name;
            Session.ActiveInterval = Interval.IntervalPeriod;

            // Load candles from disk. The live scanner (WindowStart null) reads the full interval
            // history so the chart can show it. The emulator (WindowStart set) does NOT read the whole
            // interval here — only the intervals its run needs are materialised in memory, and pulling
            // the entire history of an extra interval (e.g. a 3m position) on every open is exactly the
            // lag we want to avoid. Instead the visible window is loaded from candles.db further below
            // (LoadWindowCandlesFromDb), bounded to [MinDate - warmup .. MaxDate].
            if (!WindowStart.HasValue)
                await ZoneCandleEngine.ReadCandlesFromDiskAsync(symbol, interval);


            // Clear all series and and all annotations except the crosshairs
            var chart = PlotView.Model;
            chart.Series.Clear();
            foreach (var annotation in chart.Annotations.ToList())
            {
                if (annotation.Tag?.ToString() != "crosshair")
                    chart.Annotations.Remove(annotation);
            }

            UpdateAxisTicks(chart.Axes[0]);
            lastCandleTime = CandleTime.MinValue;

            // Another symbol, interval or window: fit the chart on the candles again, and forget any
            // backward scroll into the previous position's history.
            _zoomToLastPending = true;
            _backfillMinDate = null;
        }

        // Reset the min and maxdate so the refresh draws the new candles and attributes.
        // WindowStart/End (emulator, opening the chart from a position) → the position's lifetime
        // (CreateTime..CloseTime) plus WindowMarginCandles of context on each side. This bounds the
        // drawn candles so a multi-month run's tens of thousands aren't all drawn at once (unusable).
        // Live (WindowStart null) → the normal clock window.
        if (WindowStart.HasValue)
        {
            CandleTime start = CandleTime.AlignFromDateTime(WindowStart.Value, interval.Duration);
            //CandleTime end = CandleTime.AlignFromDateTime(WindowEnd ?? WindowStart.Value, interval.Duration);
            // A position that is still open runs up to now in the scanner, as in the Photino chart. The
            // emulator keeps the start: its clock is the replay, not the moment of looking.
            DateTime windowEnd = WindowEnd ?? (GlobalData.IsEmulatorMode ? WindowStart.Value : GlobalData.Clock.UtcNow);
            CandleTime end = CandleTime.AlignFromDateTime(windowEnd, interval.Duration);
            CandleTime marginMinDate = start - WindowMarginCandles * interval.Duration;
            // The user may have scrolled further back than the position's own margin
            // (ExtendWindowBackwardIfNeeded) — keep whichever reaches further back.
            Session.MinDate = _backfillMinDate.HasValue && _backfillMinDate.Value < marginMinDate
                ? _backfillMinDate.Value
                : marginMinDate;
            Session.MaxDate = end + WindowMarginCandles * interval.Duration;
        }
        else
        {
            int candleFetchCount = CandleTools.CandleCountFetch;
            Session.MaxDate = CandleTime.AlignFromDateTime(GlobalData.Clock.UtcNow, interval.Duration);
            Session.MinDate = Session.MaxDate - candleFetchCount * Interval.Duration;
        }
        //Session.MaxDate += 1 * Interval.Duration; // Allow room for extra candles (we draw the 1m candles there)

        // Emulator: the chart's interval is usually not pre-loaded into memory (only the intervals the
        // run needs are materialised). Load exactly the visible window — including the indicator warmup
        // prefix — from candles.db now that MinDate/MaxDate are known, so candles, pivots and indicators
        // all have data without materialising the whole interval history. Must run before CalculatePivots
        // (in SymbolOrIntervalChangedAsync) so the pivots see these candles too. The live scanner already
        // holds the full history in memory (read above), so this is emulator-only.
        if (WindowStart.HasValue)
            LoadWindowCandlesFromDb(symbol, interval);

        // Load or refresh signals each minute
        var currentTime = CandleTime.AlignFromDateTime(GlobalData.Clock.UtcNow, 1);
        if (lastLoadedSignalsAndPositions.Minutes != currentTime)
        {
            lastLoadedSignalsAndPositions = Session.MaxDate;
            //ExtraData.LoadSignalsForSymbol(symbol, Session.MinDate, Session.MaxDate, WindowEmulatorRunId, SignalList);
            // Up to the end of the RUNNING candle, the same bound as the positions below
            ExtraData.LoadSignalsForSymbol(symbol, Session.MinDate, Session.MaxDate + Interval.Duration, WindowEmulatorRunId, SignalList);
            optionsInChart.TryAdd("signals", "");
            optionsInChart["signals"] = "";
            // Read again, so drawn again: the old layer goes first, or the new one lands on top of it
            RemoveFromChart(PlotView.Model, "signals");
            // Up to the end of the RUNNING candle. MaxDate is the start of the current interval, so a
            // 15m position opened during the current hour fell after it on the 1h chart and was not
            // drawn until the hour closed.
            ExtraData.LoadPositionsForSymbol(symbol, Session.MinDate, Session.MaxDate + Interval.Duration, WindowEmulatorRunId, PositionList);
            optionsInChart.TryAdd("positions", "");
            optionsInChart["positions"] = "";
            RemoveFromChart(PlotView.Model, "positions");
        }

        _previousWindowStart = WindowStart;
        _previousWindowEnd = WindowEnd;
        _previousWindowEmulatorRunId = WindowEmulatorRunId;

        return (true, "");
    }

    /// <summary>
    /// Rebuild <see cref="WindowCandleList"/> for the current symbol/interval window. Collects the
    /// candles in [MinDate - warmup .. MaxDate] (warmup = WindowCalcWarmupCandles, so SMA(200) and all
    /// shorter indicators are fully warmed up at MinDate). CandleList is a SortedList keyed by OpenTime,
    /// so iteration is ascending and we can stop once we pass MaxDate. Called once per full refresh,
    /// before the drawers run; toggles reuse the list built by the last refresh.
    /// </summary>
    private void BuildWindowCandleList()
    {
        WindowCandleList.Clear();
        if (SymbolInterval == null || Interval == null)
            return;

        uint duration = Interval.Duration;
        CandleTime minDate = Session.MinDate - WindowCalcWarmupCandles * duration;

        // Walk the key range and look each candle up by its OpenTime instead of enumerating the whole
        // CandleList. TryGetValue takes the CryptoCandleList read lock, so this is safe against concurrent
        // writes from the live feed — enumerating .Values is NOT, and threw "collection was modified",
        // which aborted the refresh and left the chart blank (no axes / no candles). It also avoids
        // scanning the full ~50k-candle history just to pick out the few hundred window candles.
        // MinDate (and therefore minDate) is aligned to the interval grid, as are the stored candle
        // OpenTimes, so stepping by Duration hits the exact keys; gaps (missing candles) are skipped.
        for (CandleTime time = minDate; time <= Session.MaxDate; time += duration)
        {
            if (TryGetWindowCandle(SymbolInterval, time, out CryptoCandle candle))
                WindowCandleList.Add(candle);
        }
    }

    /// <summary>
    /// Emulator-only: materialise the chart's visible window for the current symbol/interval straight
    /// from candles.db into <see cref="ReviewCandleCache"/> - this window's OWN copy, never the shared
    /// live/replay <see cref="CryptoSymbolInterval.CandleList"/> (see <see cref="ReviewCandleCache"/>
    /// for why). The emulator only loads the intervals its run needs, so the chart's interval (e.g. a
    /// 3m position) is usually absent from that shared list; this fills exactly
    /// [MinDate - warmup .. MaxDate] without materialising the whole interval history.
    /// </summary>
    private void LoadWindowCandlesFromDb(CryptoSymbol symbol, CryptoInterval interval)
    {
        try
        {
            CandleTime fromDate = Session.MinDate - WindowCalcWarmupCandles * interval.Duration;
            CandleTime toDate = Session.MaxDate;

            using var db = new CandleDatabase(symbol.Exchange);
            db.Open();
            var candles = CandleDatabase.LoadCandlesInRange(db.Connection, symbol, interval, fromDate.Minutes, toDate.Minutes);
            if (candles.Count == 0)
                return;

            foreach (CryptoCandle candle in candles)
                ReviewCandleCache[candle.OpenTime] = candle;
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, $"chart window candle load failed for {symbol.Name} {interval.Name}");
            GlobalData.AddTextToLogTab($"chart window candle load failed for {symbol.Name} {interval.Name}: {error.Message}");
        }
    }

    /// <summary>
    /// Watches the x-axis of a position chart (<see cref="WindowStart"/> set). Panning/zooming used to
    /// just show empty space once the user went past <see cref="Session.MinDate"/>, because that edge
    /// was only ever computed once, from the position's own lifetime (see PrepareSessionDataAsync).
    /// Once the visible range comes within <see cref="WindowMarginCandles"/> candles of the loaded left
    /// edge, this records how far back the window now needs to reach and asks for a refresh — which
    /// recomputes Session.MinDate (honouring <see cref="_backfillMinDate"/>), reloads that range via
    /// <see cref="LoadWindowCandlesFromDb"/> and redraws, all without resetting the zoom/pan the user
    /// set (RequestRefresh leaves <see cref="_zoomToLastPending"/> alone).
    /// </summary>
    private void ExtendWindowBackwardIfNeeded(Axis axis)
    {
        if (!WindowStart.HasValue || Interval == null || Symbol == null)
            return;

        double visibleMin = double.IsNaN(axis.ActualMinimum) ? axis.Minimum : axis.ActualMinimum;
        if (double.IsNaN(visibleMin) || visibleMin < 0)
            return;

        uint duration = Interval.Duration;
        uint minutes = (uint)visibleMin;
        CandleTime visible = new CandleTime(minutes - minutes % duration);

        uint marginMinutes = WindowMarginCandles * duration;
        CandleTime needed = visible.Minutes > marginMinutes ? visible - marginMinutes : CandleTime.MinValue;

        if (needed >= Session.MinDate)
            return; // the loaded window already reaches far enough back
        if (_backfillMinDate.HasValue && needed >= _backfillMinDate.Value)
            return; // already requested at least this far back

        _backfillMinDate = needed;
        RequestRefresh();
    }

    public void HideAnnototionCursor()
    {
        // Hide the crosshair cursor
        if (CrossHairX != null && CrossHairY != null)
        {
            CrossHairX.LineStyle = LineStyle.None;
            CrossHairY.LineStyle = LineStyle.None;
        }
        if (CrossHairXStoch != null)
            CrossHairXStoch.LineStyle = LineStyle.None;
        if (CrossHairXMacd != null)
            CrossHairXMacd.LineStyle = LineStyle.None;
        if (CrossHairXVolume != null)
            CrossHairXVolume.LineStyle = LineStyle.None;
        if (CrossHairXBarometer != null)
            CrossHairXBarometer.LineStyle = LineStyle.None;
    }

    // Set by SymbolOrIntervalChangedAsync: which zone kinds are brought up to date once the chart is drawn
    private bool calculateDlzAfterDraw;
    private bool calculateFvgAfterDraw;

    /// <summary>
    /// Brings the DLZ/FVG zones up to date after the chart has been drawn, and redraws only those
    /// zones. Waiting for it before the first paint made opening a chart slow: for a symbol the scanner
    /// does not calculate (no enabled strategy reads the zones) the first pass is a full historical scan.
    /// </summary>
    private async Task CalculateZonesAfterDrawAsync(CryptoSymbol symbol, bool dlz, bool fvg)
    {
        try
        {
            await Task.Run(() => ZoneThreadCalculate.CalculateZonesForChartAsync(symbol, dlz, fvg, false));

            // Back on the UI thread. Another symbol may have been picked in the meantime.
            if (Symbol != symbol)
                return;

            var model = PlotModel;
            if (dlz)
            {
                RemoveFromChart(model, "dlz.zones");
                optionsInChart["dlz.zones"] = "";
            }
            if (fvg)
            {
                RemoveFromChart(model, "fvg.zones");
                optionsInChart["fvg.zones"] = "";
            }
            DisplayOptionsChanged(null, null!);
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "Chart zone calculation error");
            GlobalData.AddErrorToLogTab($"ERROR chart zones {error}");
        }
    }

    private async Task SymbolOrIntervalChangedAsync(bool forceCalculation)
    {
        if (IsCalculating)
            return;
        IsCalculating = true;

        try
        {
            PickupUserInput();
            SaveSessionSettings();

            Session.ForceCalculation = forceCalculation;
            var (succes, reason) = await PrepareSessionDataAsync();
            if (!succes)
            {
                WindowTitle = $"{GlobalData.ActiveExchange!.Name}.{Session.SymbolBase}{Session.SymbolQuote} {Session.IntervalName} Error {reason}";
                return;
            }
            WindowTitle = $"{Symbol.Exchange.Name}.{Session.SymbolBase}{Session.SymbolQuote} {Session.IntervalName} Calculating...";


            HideAnnototionCursor();

            ZoneCandleWindows loadedCandlesInMemory = new();

            await Symbol.Data.ZoneLock.WaitAsync();
            try
            {
                // Load and (re)calculate the zones
                // Scope to the viewed run (null = live) so the chart only shows that run's zones.
                ZoneDlz.LoadZonesForSymbol(Symbol, WindowEmulatorRunId);

                // Calculate the required zigzag points to draw the FIB and/or Main trend.
                // Skip the exchange fetch when viewing a historical position (WindowStart set): the candles
                // are already loaded and pulling recent candles for an old trade is pointless and slow
                // (it was a network call on every open). The live scanner (WindowStart null) still fetches.
                // CalculatePivots is bounded to [MinDate, MaxDate] (the window), so it stays cheap.
                if (!WindowStart.HasValue)
                    await ZoneDlz.LoadHistoricCandles(Symbol, Interval, loadedCandlesInMemory);
                // A historical position has its candles in ReviewCandleCache, not in the shared list
                if (WindowStart.HasValue)
                    CalculateReviewPivots();
                else
                    await ZoneDlz.CalculatePivots(Symbol, Interval, Session.MinDate, Session.MaxDate, TrendZigZagIndicatorList);

                // Force DLZ and FVG zones to be calculated (they are calculated on other intervals).
                // Skipped when viewing a historical position — recomputing zones over the whole history is
                // expensive and not needed just to look at an old trade.
                // Without the "Calculate" button the zones are still brought up to date when they are
                // shown on a live chart: the scanner skips a zone kind that no enabled strategy reads
                // (SignalPrepare), and the chart would otherwise only show whatever the database held.
                // This uses the incremental cursors, so it is a full scan only the first time. Also on a
                // chart opened from a position: it shows the live zones, and those should be current.
                // Not for a chart of an emulator run, whose zones belong to that run and are complete.
                // Only the "Calculate" button waits for it here; the routine update runs after the chart
                // is drawn (CalculateZonesAfterDrawAsync), the first one for a symbol can take a while.
                bool forced = Session.ForceCalculation && !WindowStart.HasValue;
                bool liveScope = !WindowEmulatorRunId.HasValue;
                bool calculateDlz = forced;
                bool calculateFvg = forced;
                calculateDlzAfterDraw = !forced && liveScope && Session.ShowDlzZones;
                calculateFvgAfterDraw = !forced && liveScope && Session.ShowFvgZones;
                if (calculateDlz || calculateFvg)
                {
                    // The "Calculate" button means a genuine forced recalculation (e.g. after tweaking
                    // zone-detection settings) — reset the incremental cursors so the calls below do a
                    // full historical rescan instead of only picking up candles since the last run.
                    if (forced)
                        Symbol.Data.ResetZoneCalculationCursors();

                    // Calculate the DLZ zones for the configured intervals
                    if (calculateDlz)
                    {
                        foreach (var intervalName in GlobalData.Settings.Signal.ZonesDlz.IntervalList)
                        {
                            if (GlobalData.IntervalListPeriodName.TryGetValue(intervalName, out var intervalX))
                            {
                                await ZoneDlz.CalculateZonesAsync(ShowProgress, Symbol, intervalX, loadedCandlesInMemory);
                            }
                        }
                    }

                    // Calculate the FVG zones for the configured intervals
                    if (calculateFvg)
                    {
                        foreach (var intervalName in GlobalData.Settings.Signal.ZonesFvg.IntervalList)
                        {
                            if (GlobalData.IntervalListPeriodName.TryGetValue(intervalName, out var intervalX))
                            {
                                await ZoneFvg.CalculateZonesAsync(ShowProgress, Symbol, intervalX, loadedCandlesInMemory, evenWithoutStrategy: true);
                            }
                        }
                    }

                    // Refresh the Distance column for this symbol in the symbol grid.
                    GlobalData.SendMvvmMessage(new ZonesCalculatedForSymbolMessage(Symbol));
                }

                // Build the bounded candle slice the drawers compute + render from (see WindowCandleList).
                // Must run AFTER all candle loading above so the window reflects the final CandleList.
                BuildWindowCandleList();

                // Explain an empty chart instead of leaving a blank plot (as the Photino chart does)
                (CandleTime DrawFrom, CandleTime DrawTo)? positionWindow = WindowStart.HasValue
                    ? (Session.MinDate, Session.MaxDate)
                    : null;
                (EmptyReason, EmptyWindow) = ChartEmptyReason.Explain(Symbol!, Interval!, WindowCandleList.Count, positionWindow);

                // Draw the indicator layers and candles
                DisplayOptionsChanged(null, null!, zoneLockAlreadyHeld: true);
                FibSettingsChanged(null, null!);
                TrendSettingsChanged(null, null!);

                // Set the zoom (axis range) BEFORE the first paint. The draws above only flag the plot
                // dirty; the first actual render happens on the next UI yield — the await in the finally
                // below. If ZoomLast ran after that (as it used to), the chart painted once at full
                // auto-scaled range and then a second time zoomed — a visible double build. Running it
                // here, while still synchronous, means that single first paint already has the zoomed range.
                //ZoomLast();
                // Only after another symbol, interval or window, as the Photino chart does
                // (ChartWidget.resetView). Every refresh used to zoom back, and the auto refresh runs
                // every 15 seconds while the running candle moves, so a zoom never lasted.
                if (_zoomToLastPending)
                {
                    _zoomToLastPending = false;
                    ZoomLast();
                }
            }
            finally
            {
                await ZoneCandleEngine.SaveCandleDataToDiskAsync(Symbol, loadedCandlesInMemory);
                if (!GlobalData.IsEmulatorMode)
                    await ZoneCandleEngine.CleanLoadedCandlesAsync(Symbol);
                Symbol.Data.ZoneLock.Release();
            }

            // No extra InvalidatePlot here: ZoomLast already flagged the plot dirty (with the zoomed
            // axis), so the next UI yield paints it exactly once. A second invalidate would just repaint
            // the identical content.

            // TEMP diagnostic (shows in the emulator Log tab): is the data actually there and drawn?
            // candles=0 → CandleList not loaded; series=0 → nothing drawn; range tells the window used.
            GlobalData.AddTextToLogTab(
                $"Chart {Symbol?.Name} {Interval?.Name}: full={(WindowStart.HasValue ? ReviewCandleCache.Count : SymbolInterval?.CandleList.Count ?? 0)}, " +
                $"window={WindowCandleList.Count}, " +
                $"series={PlotModel?.Series.Count ?? 0}, " +
                $"range {Session.MinDate.ToDateTime():yyyy-MM-dd HH:mm}..{Session.MaxDate.ToDateTime():yyyy-MM-dd HH:mm}");

            WindowTitle = $"{Symbol?.Exchange.Name}.{Session.SymbolBase}{Session.SymbolQuote} {Session.IntervalName}";

            if (calculateDlzAfterDraw || calculateFvgAfterDraw)
                _ = CalculateZonesAfterDrawAsync(Symbol!, calculateDlzAfterDraw, calculateFvgAfterDraw);
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Error: {error.Message}");
            ScannerLog.Logger.Error(error, "Calculate error");
            WindowTitle = $"{Symbol.Exchange.Name}.{Session.SymbolBase}{Session.SymbolQuote} {Session.IntervalName} Error {error.Message}";
        }
        finally
        {
            IsCalculating = false;

            // If the user changed symbol/interval while we were busy, process it now.
            if (_pendingRefresh)
            {
                _pendingRefresh = false;
                _ = RefreshCommand.ExecuteAsync(null);
            }
        }
    }



}