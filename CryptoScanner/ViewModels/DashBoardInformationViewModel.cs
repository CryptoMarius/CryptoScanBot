using Avalonia;
using Avalonia.Collections;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;

using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Messages;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Services;
using CryptoScanner.Core.Signal;
using CryptoScanner.Helpers;
using CryptoScanner.Services;

using SkiaSharp;

using System.Collections.ObjectModel;

namespace CryptoScanner.ViewModels;

public partial class DashBoardInformationViewModel : ObservableObject
{
    private readonly DispatcherTimer _barometerTimer;

    #region Traffic Light Status

    [ObservableProperty]
    private IBrush _scannerStatusBrush = Brushes.Gray;

    [ObservableProperty]
    private IBrush _traderStatusBrush = Brushes.Gray;

    [ObservableProperty]
    private IBrush _rulezStatusBrush = Brushes.Gray;

    [ObservableProperty]
    private IBrush _soundStatusBrush = Brushes.Gray;

    #endregion

    #region Barometer

    // Could extract barometer code to its own userControl and service..

    [ObservableProperty]
    private ObservableCollection<string> _quotes = ["USDT", "BTC", "EUR"];

    [ObservableProperty]
    private string _selectedQuote = "";

    [ObservableProperty]
    private ObservableCollection<string> _intervals = ["15m", "30m", "1h", "4h", "1d"];

    [ObservableProperty]
    private string _selectedInterval = "1h";

    [ObservableProperty]
    private WriteableBitmap? _chartImage;

    [ObservableProperty]
    private decimal _barometer1h = 0;

    [ObservableProperty]
    private decimal _barometer4h = 0;

    [ObservableProperty]
    private decimal _barometer1d = 0;

    // The remaining figures - market breadth, median, spread, coin count, skipped outliers - have no
    // room of their own in this panel, so they live in the tooltip of each barometer row. The
    // breadth had a column of its own until it turned out to read as part of the chart next to it.
    [ObservableProperty]
    private string _barometer1hTooltip = string.Empty;

    [ObservableProperty]
    private string _barometer4hTooltip = string.Empty;

    [ObservableProperty]
    private string _barometer1dTooltip = string.Empty;

    // Which figure the graph draws, and the choices for it.
    [ObservableProperty]
    private ObservableCollection<string> _graphValues = [];

    [ObservableProperty]
    private string _selectedGraphValue = BarometerCandleFields.GetName(BarometerGraphValue.Average);

    /// <summary>
    /// Whether the interval selection has anything to choose. A market trend belongs to the quote
    /// coin and carries the same value in every interval, so while one of those is shown the
    /// selection is switched off rather than left to suggest a choice that changes nothing. See
    /// BarometerCandleFields.UsesInterval.
    /// </summary>
    [ObservableProperty]
    private bool _intervalSelectionEnabled = true;

    [ObservableProperty]
    private string _barometerTime = string.Empty;
    private string _barometerCalculated = string.Empty;

    [ObservableProperty]
    private string _applicationStatus = "";

    #endregion


    #region Crypto Symbols

    // De collection voor binding in de UI
    [ObservableProperty]
    private AvaloniaList<DashboardSymbolViewModel> _tvSymbols = [];

    // The "Crypto Prices" grid in DashBoardInformationView binds TopSymbols[0]..TopSymbols[4] by
    // index (five fixed rows). An index binding on a shorter list makes Avalonia log an "Index was
    // out of range" binding error per binding - 35 warnings at every start and every exchange
    // switch, because the list is only filled once the symbols have been read. Starting from (and
    // padding to) RowCount empty rows keeps every one of those bindings valid; a placeholder row
    // renders as blank text.
    public const int TopSymbolRowCount = 5;

    [ObservableProperty]
    private AvaloniaList<DashboardSymbolViewModel> _topSymbols = [.. CreateEmptyTopSymbols()];

    private static List<DashboardSymbolViewModel> CreateEmptyTopSymbols()
    {
        List<DashboardSymbolViewModel> list = [];
        PadTopSymbols(list);
        return list;
    }

    private static void PadTopSymbols(List<DashboardSymbolViewModel> list)
    {
        while (list.Count < TopSymbolRowCount)
            list.Add(new(IndicatorType.Exchange, "", ""));
    }

    /// True once at least one real symbol was placed in the grid. Callers used to test
    /// <c>TopSymbols.Count == 0</c> for this, which no longer works now that the list is padded.
    private bool HasTopSymbols => TopSymbols.Any(x => !string.IsNullOrEmpty(x.Name));


    #endregion


    [ObservableProperty]
    private int _klineTickerCount = 0;
    [ObservableProperty]
    private int _scannerExecuteCount = 0;
    [ObservableProperty]
    private int _scannerSignalCount = 0;
    [ObservableProperty]
    private string _scannerPositionCount = "";

    [ObservableProperty]
    private string _candleProgressText = "";



    private readonly ApplicationStateService _applicationStateService;
    private readonly ITradingViewService _tradingViewService;

    public DashBoardInformationViewModel(
        ApplicationStateService applicationStateService,
        ITradingViewService tradingViewService)
    {
        _applicationStateService = applicationStateService;
        _tradingViewService = tradingViewService;


        // Subscribe to market indicator events
        //_tradingViewService.MarketCapTotalChanged += (s, v) => MarketCapTotal.Update(v, null);
        //_tradingViewService.DollarIndexChanged += (s, v) => DollarIndex.Update(v, null);
        //_tradingViewService.Spx500Changed += (s, v) => Spx500.Update(v, null);
        //_tradingViewService.BitcoinDominanceChanged += (s, v) => BitcoinDominance.Update(v, null);
        //_tradingViewService.FearAndGreedIndexChanged += (s, v) => FearAndGreedIndex.Update(v, null);

        System.Diagnostics.Debug.WriteLine("DashBoardInformationViewModel constructor called");

        WeakReferenceMessenger.Default.Register<StatusesHaveChangedMessage>(this, OnStatusesHaveChanged);
        WeakReferenceMessenger.Default.Register<SymbolsHaveChangedMessage>(this, OnSymbolsHaveChanged);
        WeakReferenceMessenger.Default.Register<ExchangeSwitchedMessage>(this, OnExchangeSwitched);

        InitializeBarometer();

        _barometerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _barometerTimer.Tick += OnBarometerTimer;
        _barometerTimer.Start();

        RegisterExchangeSymbols(); // The symbols are probably not read at this point
        RegisterTradingViewSymbols();
        StatusesHaveChanged(); // -- event is not set properly?
    }

    public void Dispose()
    {
        _barometerTimer.Stop();
        _barometerTimer.Tick -= OnBarometerTimer;

        WeakReferenceMessenger.Default.Unregister<StatusesHaveChangedMessage>(this);
        WeakReferenceMessenger.Default.Unregister<SymbolsHaveChangedMessage>(this);
        WeakReferenceMessenger.Default.Unregister<ExchangeSwitchedMessage>(this);
    }


    private void OnStatusesHaveChanged(object recipient, StatusesHaveChangedMessage message)
    {
        StatusesHaveChanged();
    }

    private void OnSymbolsHaveChanged(object recipient, SymbolsHaveChangedMessage message)
    {
        // Refresh quotes and symbols after GetSymbolsAsync() or exchange switch
        InitializeBarometer();
        RegisterExchangeSymbols();
    }

    private void OnExchangeSwitched(object recipient, ExchangeSwitchedMessage message)
    {
        ChartImage = null;
        GlobalData.CreatedSignalCount = 0;
        SignalExecute.ResetAnalyseCount();
        ExchangeBase.KLineTicker?.Reset();

        // Reinitialize barometer with the quotes of the new exchange
        InitializeBarometer();
        RegisterExchangeSymbols();

        // Switch to the default quote of the new exchange if it is available
        string? defaultQuote = ExchangeBase.ExchangeOptions.DefaultQuote;
        if (!string.IsNullOrEmpty(defaultQuote) && Quotes.Contains(defaultQuote))
            SelectedQuote = defaultQuote;
    }

    private void StatusesHaveChanged()
    {
        if (GlobalData.ApplicationStatus == CryptoApplicationStatus.Running)
            ApplicationStatus = DateTime.Now.ToString("HH:mm");
        else
            ApplicationStatus = GlobalData.ApplicationStatus.ToString();

        if (GlobalData.Settings.Trading.Active && GlobalData.ApplicationStatus == CryptoApplicationStatus.Running)
            TraderStatusBrush = App.GetBrushResource("PriceUpBrush");
        else
            TraderStatusBrush = App.GetBrushResource("PriceDownBrush");

        if (GlobalData.Settings.Signal.Active && GlobalData.ApplicationStatus == CryptoApplicationStatus.Running)
            ScannerStatusBrush = App.GetBrushResource("PriceUpBrush");
        else
            ScannerStatusBrush = App.GetBrushResource("PriceDownBrush");

        if (GlobalData.ActiveExchange != null)
        {
            // Red while either side is paused (per side since 04-12-2026)
            if (GlobalData.ActiveExchange.Data.IsPausedByTradingRules(DateTime.UtcNow))
                RulezStatusBrush = App.GetBrushResource("PriceDownBrush");
            else
                RulezStatusBrush = App.GetBrushResource("PriceUpBrush");
        }
        else RulezStatusBrush = App.GetBrushResource("PriceNeutralBrush");

        if (GlobalData.Settings.Signal.SoundsActive && GlobalData.ApplicationStatus == CryptoApplicationStatus.Running)
            SoundStatusBrush = App.GetBrushResource("PriceUpBrush");
        else
            SoundStatusBrush = App.GetBrushResource("PriceDownBrush");
    }


    // Click handlers for the dashboard status icons — mirror the menu checkboxes.
    // Each one flips the underlying setting and broadcasts StatusesHaveChangedMessage so
    // both the dashboard brushes and the menu checkbox stay in sync.
    public void ToggleScanner()
    {
        GlobalData.Settings.Signal.Active = !GlobalData.Settings.Signal.Active;
        GlobalData.SaveConfigurationAfterSwitch();
        GlobalData.SendMvvmMessage(new StatusesHaveChangedMessage());
    }

    public void ToggleTrader()
    {
        GlobalData.Settings.Trading.Active = !GlobalData.Settings.Trading.Active;
        GlobalData.SaveConfigurationAfterSwitch();
        GlobalData.SendMvvmMessage(new StatusesHaveChangedMessage());
    }

    public void ToggleSounds()
    {
        GlobalData.Settings.Signal.SoundsActive = !GlobalData.Settings.Signal.SoundsActive;
        GlobalData.SaveConfigurationAfterSwitch();
        GlobalData.SendMvvmMessage(new StatusesHaveChangedMessage());
    }



    public void InitializeBarometer()
    {
        // Add the active quotes (default=usdt)
        List<string> quotes = [];
        foreach (CryptoQuoteData cryptoQuoteData in GlobalData.Settings.QuoteCoins.Values)
        {
            if (cryptoQuoteData.FetchCandles && cryptoQuoteData.SymbolList.Count > 0)
                quotes.Add(cryptoQuoteData.Name);
        }
        if (quotes.Count == 0)
            quotes.Add("USDT");
        Quotes = new ObservableCollection<string>(quotes);

        if (string.IsNullOrEmpty(_applicationStateService.BarometerQuote) || !quotes.Contains(_applicationStateService.BarometerQuote))
            SelectedQuote = quotes[0];
        else
            SelectedQuote = _applicationStateService.BarometerQuote;

        // Add all intervals (default=1h)
        List<string> intervals = [];
        intervals.Add("1h");
        intervals.Add("4h");
        intervals.Add("1d");
        Intervals = new ObservableCollection<string>(intervals);

        if (string.IsNullOrEmpty(_applicationStateService.BarometerInterval) || !Intervals.Contains(_applicationStateService.BarometerInterval))
            SelectedInterval = intervals[0];
        else
            SelectedInterval = _applicationStateService.BarometerInterval;

        // Which figure of the measurement the graph draws (default = the average, the barometer as
        // it always was). See BarometerCandleFields for the other five.
        GraphValues = new ObservableCollection<string>(BarometerCandleFields.Names);

        // A label saved before a rename is brought up to date first
        _applicationStateService.BarometerGraphValue = BarometerCandleFields.GetCurrentName(_applicationStateService.BarometerGraphValue);
        if (string.IsNullOrEmpty(_applicationStateService.BarometerGraphValue) || !GraphValues.Contains(_applicationStateService.BarometerGraphValue))
            SelectedGraphValue = GraphValues[0];
        else
            SelectedGraphValue = _applicationStateService.BarometerGraphValue;

        BarometerTime = _barometerCalculated;

        // If nothing changed we need to fill the symbols
        if (!HasTopSymbols)
            RegisterExchangeSymbols(); // The symbols are probably not read at this point
        UpdateSymbolPrices(); // try? Not sure if everything is initialized
    }


    partial void OnSelectedQuoteChanged(string value)
    {
        _applicationStateService.BarometerQuote = value;
        System.Diagnostics.Debug.WriteLine($"Quote changed to: {value}");
        Task.Run(CalculateBarometer);

        if (GlobalData.SignalRService != null)
            GlobalData.SignalRService.SelectedQuote = value;

        RegisterExchangeSymbols();
        UpdateSymbolPrices();
    }


    partial void OnSelectedIntervalChanged(string value)
    {
        _applicationStateService.BarometerInterval = value;
        System.Diagnostics.Debug.WriteLine($"Interval changed to: {value}");
        Task.Run(CalculateBarometer);
        // The barometer line in the chart follows this choice
        WeakReferenceMessenger.Default.Send(new BarometerGraphChangedMessage());

        if (GlobalData.SignalRService != null)
            GlobalData.SignalRService.SelectedInterval = value;
    }


    partial void OnSelectedGraphValueChanged(string value)
    {
        // Not forwarded to SignalR: the hub serves the average to an external consumer and switching
        // the desktop graph should not change what that consumer receives.
        _applicationStateService.BarometerGraphValue = value;
        IntervalSelectionEnabled = BarometerCandleFields.UsesInterval(BarometerCandleFields.Parse(value));
        Task.Run(CalculateBarometer);
        // The barometer line in the chart follows this choice
        WeakReferenceMessenger.Default.Send(new BarometerGraphChangedMessage());
    }


    private void RegisterExchangeSymbols()
    {
        List<DashboardSymbolViewModel> list = [];

        string quote = SelectedQuote;
        if (string.IsNullOrEmpty(quote))
            return;
        var exchange = GlobalData.ActiveExchange;
        if (GlobalData.Settings.QuoteCoins.TryGetValue(quote, out CryptoQuoteData? quoteData) && exchange != null)
        {
            // Might just sort de exchange symbols and take the top 5 based on volume?
            foreach (string baseCoin in GlobalData.Settings.ShowSymbolInformation)
            {
                if (exchange.TryGetSymbolByPair(baseCoin + quoteData.Name, out CryptoSymbol? symbol)
                    || exchange.TryGetSymbolByPair(baseCoin + "USDT", out symbol))
                {
                    list.Add(new(IndicatorType.Exchange, symbol.Name, symbol.Name, symbol.PriceDisplayFormat));
                }
            }
        }

        // Keep the five rows the view binds by index, even when fewer symbols were found
        PadTopSymbols(list);

        // Did something change?
        if (TopSymbols != null && list.Count == TopSymbols.Count)
        {
            bool equal = true;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Type != TopSymbols[i].Type)
                    equal = false;
                if (list[i].Symbol != TopSymbols[i].Symbol)
                    equal = false;
                if (list[i].Name != TopSymbols[i].Name)
                    equal = false;
            }
            if (equal)
                return;
        }

        TopSymbols = [.. list];
    }


    private void RegisterTradingViewSymbols()
    {
        List<DashboardSymbolViewModel> list = [];
        list.Add(new(IndicatorType.TradingView, "CRYPTOCAP:TOTAL3", "Market Cap Total", "N2", true));
        list.Add(new(IndicatorType.TradingView, "TVC:DXY", "US Dollar Index", "N2", true));
        list.Add(new(IndicatorType.TradingView, "SP:SPX", "S&P 500", "N2", true));
        list.Add(new(IndicatorType.TradingView, "CRYPTOCAP:BTC.D", "BTC Dominance", "N2", false));
        list.Add(new(IndicatorType.FearAndGreed, "https://alternative.me/crypto/fear-and-greed-index/", "Fear and Greed index", "N2", false));
        TvSymbols = [.. list];

        _tradingViewService.TvSymbols = TvSymbols; // forward symbols
    }

    private int BarometerLastMinute = -1;
    private void OnBarometerTimer(object? sender, EventArgs e)
    {
        try
        {
            if (!HasTopSymbols)
                RegisterExchangeSymbols(); // Becase symbols are probably read  later then expected

            // Update barometer chart
            if (((DateTime.Now.Second > 10) && (DateTime.Now.Minute != BarometerLastMinute)) || BarometerLastMinute == -1)
            {
                if (CalculateBarometer())
                {
                    BarometerTime = _barometerCalculated;
                    BarometerLastMinute = DateTime.Now.Minute;
                    UpdateSymbolPrices();
                }
            }
        }
        catch (Exception ex)
        {
            ScannerLog.Logger.Error(ex, "Error in OnBarometerTimer");
        }


        if (ExchangeBase.KLineTicker != null)
        {
            int count = ExchangeBase.KLineTicker.Count();
            if (KlineTickerCount != count)
                KlineTickerCount = count;
        }
        if (ScannerExecuteCount != SignalExecute.AnalyseCount)
            ScannerExecuteCount = SignalExecute.AnalyseCount;
        if (ScannerSignalCount != GlobalData.CreatedSignalCount)
            ScannerSignalCount = GlobalData.CreatedSignalCount;

        string text = "";
        if (GlobalData.Settings.Trading.Active)
        {
            int positionCount = 0;
            if (GlobalData.ActiveExchange!.Data.PositionList.Count != 0)
            {
                foreach (var position in GlobalData.ActiveExchange!.Data.PositionList.Values)
                {
                    positionCount++;
                }
            }
            text = $"({GlobalData.Settings.Trading.SlotsMaximalLong}/{GlobalData.Settings.Trading.SlotsMaximalShort}) {positionCount}";
        }
        if (ScannerPositionCount != text)
            ScannerPositionCount = text;

        if (CandleProgressText != GlobalData.CandleProgressText)
            CandleProgressText = GlobalData.CandleProgressText;
    }



    public void UpdateSymbolPrices()
    {
        foreach (var symbolViewModel in TopSymbols)
        {
            if (!string.IsNullOrEmpty(symbolViewModel.Name) &&
                GlobalData.ActiveExchange!.SymbolListName.TryGetValue(symbolViewModel.Name, out CryptoSymbol? symbol))
            {
                decimal price = 0;
                if (symbol.LastPrice.HasValue)
                {
                    price = symbol.LastPrice.Value;
                }
                else
                {
                    var symbolInterval = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
                    try
                    {
                        if (symbolInterval.CandleList.Count > 0)
                        {
                            var candle = symbolInterval.CandleList.Last();
                            price = candle.Value.Close;
                        }
                    }
                    catch
                    {
                        // nothing
                    }
                }
                symbolViewModel.Price = price;
                symbolViewModel.Volume = symbol.Volume;
            }
        }
    }


    /// <summary>
    /// Opacity of the plates behind the labels in the chart, matching the 0.75 the Photino chart
    /// uses. Fully opaque would cut a hole in the grid lines running behind them.
    /// </summary>
    private const byte PlateAlpha = 191;

    /// <summary>
    /// Width of the value scale right of the plot. Holds the longest label the scales produce
    /// ("-12.50", "100") at 9px plus the tick, and must match the Image width in
    /// DashBoardInformationView.axaml (plot 400 + this).
    /// </summary>
    private const int BarometerAxisWidth = 36;

    private static SKColor GetThemeColor(string themeColor)
    {
        var app = Application.Current;
        if (app?.TryGetResource(themeColor, app.ActualThemeVariant, out object? resource) == true)
        {
            if (resource is SolidColorBrush brush)
            {
                var color = brush.Color;
                return new SKColor(color.R, color.G, color.B, color.A);
            }
        }
        return SKColors.White;
    }


    /// <summary>
    /// Colour for the text drawn INTO the chart bitmap: black on the light theme, white on the dark
    /// one, the same way the Photino chart follows --text-primary.
    /// <para>
    /// GetThemeColor() cannot serve this. Its fallback is white, which on the light theme is
    /// invisible against the background - and text that vanishes instead of turning an odd colour is
    /// the failure you do not notice. So the fallback here follows the theme variant instead.
    /// </para>
    /// </summary>
    private static SKColor GetChartTextColor()
    {
        var app = Application.Current;
        if (app?.TryGetResource("SystemControlForegroundBaseHighBrush", app.ActualThemeVariant, out object? resource) == true
            && resource is SolidColorBrush brush)
        {
            var color = brush.Color;
            return new SKColor(color.R, color.G, color.B, color.A);
        }

        return app?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark ? SKColors.White : SKColors.Black;
    }


    private void CreateBarometerBitmap(CryptoSymbolInterval symbolPeriod)
    {
        // Dimensions
        // The plot keeps its 400 pixels; the value scale gets a column of its own to the right of
        // it, so the figures no longer sit on top of the barometer line.
        int plotWidth = 400;
        int axisWidth = BarometerAxisWidth;
        int intWidth = plotWidth + axisWidth;
        // The full height of the 125 pixel dashboard row less the 2 pixel top margin of the image
        // (see DashBoardInformationView), like the Photino chart that runs down to the last row.
        //int intHeight = 100;
        int intHeight = 122;

        // Get theme colors.
        //
        // Invoke and not Post: Post queues the delegate and returns immediately, so both colours were
        // still at their default by the time the bitmap was drawn - bgColor stayed transparent, which
        // is why the plates behind the labels never appeared. This method runs on a worker thread
        // (Task.Run), so reading a themed resource has to hop to the UI thread and wait for it.
        SKColor bgColor = SKColor.Empty;
        SKColor fgColor = SKColors.Gray;
        Dispatcher.UIThread.Invoke(() =>
        {
            bgColor = GetThemeColor("SystemControlBackgroundAltHighBrush");
            fgColor = GetChartTextColor();
        });

        var bitmap = new WriteableBitmap(new PixelSize(intWidth, intHeight), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var frameBuffer = bitmap.Lock(); // unsafe?

        CryptoCandleList candleList = symbolPeriod.CandleList;
        if (candleList.Count == 0)
            return;

        // Which figure of the measurement is drawn, and how it should be scaled: the average and the
        // median swing around zero, breadth runs 0..100, spread and coin count are never negative.
        // The centered branch below is the original code, unchanged.
        BarometerGraphValue graphValue = BarometerCandleFields.Parse(SelectedGraphValue);
        BarometerGraphScale graphScale = BarometerCandleFields.GetScale(graphValue);

        // The slow figures (market trend, market state, market RSI) are drawn over days with a point
        // per hour, everything else over the last hours with a point per minute. See
        // BarometerHourHistory, which the Photino dashboard reads the same way.
        bool drawsDays = BarometerHourHistory.DrawsDays(graphValue);

        // determine range of data
        CandleTime loX = CandleTime.MaxValue;
        CandleTime hiX = CandleTime.MinValue;
        float loY = float.MaxValue;
        float hiY = float.MinValue;
        // Read under the list's own lock and copied, oldest first: the save thread writes into this
        // list while the bitmap is drawn, and enumerating it then throws "Collection was modified
        // after the enumerator was instantiated". Empty when the list has no newest candle (it was
        // just emptied), and there is nothing to draw then.
        List<CryptoCandle> graphCandles = BarometerHourHistory.ReadGraphCandles(candleList, graphValue);
        if (graphCandles.Count == 0)
            return;
        foreach (CryptoCandle candle in graphCandles)
        {
            if (loX > candle.OpenTime)
                loX = candle.OpenTime;
            if (hiX < candle.OpenTime)
                hiX = candle.OpenTime;

            float value = (float)BarometerCandleFields.ReadForGraph(candle, graphValue);

            // Ignore very high barometer values (malfunctions Bybit Perpetual). Only figures with a
            // ceiling drop their outliers, see BarometerGraphScale.IgnoreBeyond.
            if (!graphScale.IgnoreBeyond.HasValue || Math.Abs(value) < (float)graphScale.IgnoreBeyond.Value)
            {
                if (loY > value)
                    loY = value;
                if (hiY < value)
                    hiY = value;
            }
        }
        if (loX == CandleTime.MaxValue)
            return;
        if (loY == float.MaxValue)
            return;


        // ranges symbolViewModel and y
        float screenX = hiX - loX; // unix time

        // Both branches produce the same two numbers, so the drawing below is shared:
        //   y = offsetY + scaleY * value   (scaleY is flipped below, screen y runs downwards)
        // scaleY is still positive here; offsetY is computed with that positive scale.
        float scaleY, offsetY;
        float gridLow, gridHigh, gridStep;
        float? referenceLine;

        if (graphScale.CenteredOnZero)
        {
            float minimumSpan = (float)graphScale.MinimumSpan;
            float screenY = hiY - loY; // barometer, something like -5 .. +5
            if (screenY < minimumSpan)
                screenY = minimumSpan; // from -2 to +2
            if (hiY > 0.5 * screenY)
                screenY = +2 * hiY;
            if (loY < -0.5 * screenY)
                screenY = -2 * loY;

            scaleY = intHeight / screenY;
            offsetY = scaleY * 0.5f * screenY; // center of picture

            // The grid follows the span that ended up in view instead of a fixed 1% per line, so it
            // stays readable at every zoom level. See BarometerCandleFields.GetCenteredGrid.
            (decimal gridLowDec, decimal gridHighDec, decimal gridStepDec) = BarometerCandleFields.GetCenteredGrid((decimal)screenY);
            gridLow = (float)gridLowDec;
            gridHigh = (float)gridHighDec;
            gridStep = (float)gridStepDec;
            referenceLine = 0f;
        }
        else
        {
            float low = (float?)graphScale.Low ?? loY;
            float high = (float?)graphScale.High ?? hiY;
            if (high <= low)
                high = low + 1f; // a completely flat line still needs a range

            scaleY = intHeight / (high - low);
            offsetY = intHeight + scaleY * low; // value == low lands on the bottom edge
            gridLow = low;
            gridHigh = high;
            gridStep = (float?)graphScale.GridStep ?? (high - low) / 4f;
            referenceLine = (float?)graphScale.ReferenceLine;
        }

        // factor to keep points within picture
        float scaleX = plotWidth / screenX;

        // ofset to first point
        float offsetX = 0; // start in the left of the picture

        // flix y (specific for winform - what a crap)
        scaleY = -1 * scaleY;


        // Create SkiaSharp surface
        var info = new SKImageInfo(intWidth, intHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info, frameBuffer.Address, frameBuffer.RowBytes);
        var canvas = surface.Canvas;

        // Clear background
        canvas.Clear(bgColor);

        // Anti-aliasing
        using var paint = new SKPaint
        {
            IsAntialias = true,
            //FilterQuality = SKFilterQuality.High
        };

        // The axis labels: the hours along the bottom and the values along the left edge. One font
        // and one paint for both, declared here because the grid below is the first to use them.
        using var axisFont = new SKFont { Size = 9 };
        using var axisPaint = new SKPaint
        {
            IsAntialias = true,
            Color = fgColor,        // black on the light theme, white on the dark one
            Style = SKPaintStyle.Fill,
        };

        // horizontal lines (a step that fits the span in view, see GetCenteredGrid), coloured red on
        // the reference line
        if (gridStep > 0)
        {
            // Counted instead of accumulated: a float step like 0.2 drifts over the additions and
            // drops the last line, and with a fine grid that is the line carrying the top value.
            int lineCount = (int)MathF.Round((gridHigh - gridLow) / gridStep);
            for (int i = 0; i <= lineCount; i++)
            {
                float y = gridLow + i * gridStep;
                float screenLineY = offsetY + scaleY * y;
                if (screenLineY < 0 || screenLineY > intHeight)
                    continue; // outside the scale

                SKPoint p1 = new(0, screenLineY);
                SKPoint p2 = new(plotWidth, screenLineY);
                // Within half a step rather than exactly equal: y is built up in floats, so the line
                // on zero can miss an exact comparison by an ulp and silently lose its red colour.
                if (referenceLine.HasValue && MathF.Abs(y - referenceLine.Value) < gridStep * 0.5f)
                {
                    paint.Color = SKColors.Red;
                    paint.StrokeWidth = 1;
                    paint.Style = SKPaintStyle.Stroke;
                    canvas.DrawLine(p1, p2, paint);
                }
                else
                {
                    paint.Color = SKColors.Gray;
                    paint.StrokeWidth = 1;
                    paint.Style = SKPaintStyle.Stroke;
                    canvas.DrawLine(p1, p2, paint);
                }

                // What the line is worth. Without it the picture only says that something moved, not
                // whether that is a tenth of a percent or thirty points - and the figures on offer
                // differ by exactly that order of magnitude. Every other line carries a label, so
                // they do not pile up on a fine grid, and the zero line is always one of them
                // because the grid is built in whole steps around it.
                // The labels live in their own column right of the plot, so the hours along the
                // bottom of the plot can no longer collide with them and no line has to be skipped.
                if (i % 2 == 0)
                {
                    string valueText = y.ToString("N" + graphScale.Decimals, System.Globalization.CultureInfo.InvariantCulture);

                    // In the column RIGHT of the plot, the way a price chart carries its scale.
                    // Inside the plot they ran straight through the barometer line. Centred on its
                    // own line (the font is 9px, the baseline sits 3px below the middle), pushed
                    // back inside at the top and bottom edge.
                    float valueY = screenLineY + 3;
                    if (valueY < 9)
                        valueY = 9;
                    if (valueY > intHeight - 2)
                        valueY = intHeight - 2;

                    // A short tick ties the label to its line across the axis.
                    paint.Color = SKColors.Gray;
                    paint.StrokeWidth = 1;
                    paint.Style = SKPaintStyle.Stroke;
                    canvas.DrawLine(plotWidth, screenLineY, plotWidth + 3, screenLineY, paint);
                    canvas.DrawText(valueText, plotWidth + 5, valueY, SKTextAlign.Left, axisFont, axisPaint);
                }
            }
        }

        // The edge between the plot and its value scale.
        paint.Color = SKColors.Gray;
        paint.StrokeWidth = 1;
        paint.Style = SKPaintStyle.Stroke;
        canvas.DrawLine(plotWidth, 0, plotWidth, intHeight, paint);

        // Vertical lines (show the hours, or the days for the slow figures)
        //Pen pen = new Pen(Color.Gray, 0.5F);
        //int intervalTime = 60;
        //CandleTime lastX = hiX - (hiX.Minutes % intervalTime);

        // Every hour line carries its hour as a label at the BOTTOM, where a horizontal axis
        // belongs, in LOCAL time so it matches the timestamp drawn in the top left corner. On the
        // graph of days the lines sit on local midnight and carry the day.
        foreach ((DateTime markUtc, string markText) in BarometerHourHistory.GetAxisMarks(loX.ToDateTime(), hiX.ToDateTime(), drawsDays))
        {
            CandleTime lastX = CandleTime.FromDateTime(markUtc);
            //DateTime ehh = CandleTools.GetUnixDate(lastX);
            //GlobalData.AddTextToLogTab(ehh.ToLocalTime() + " " + lastX.ToString() + " intervaltime=" + intervalTime.ToString());
            SKPoint p1 = new(0, 0) { X = offsetX + scaleX * (float)(lastX - loX) };
            SKPoint p2 = new(0, intHeight) { X = offsetX + scaleX * (float)(lastX - loX) };
            paint.Color = SKColors.Gray;
            paint.StrokeWidth = 1;
            paint.Style = SKPaintStyle.Stroke;
            canvas.DrawLine(p1, p2, paint);

            // The label sits CENTRED under its own line, which is where a reader looks for it - to
            // the right of the line it read as belonging to the space after the hour rather than to
            // the hour itself. Shifted back inside the picture at the edges instead of being left
            // out, so the outermost hour keeps its number. The plate underneath keeps it readable
            // wherever the barometer line happens to run. Bare hour, no minutes and no leading zero.
            string hourText = markText;
            float hourWidth = axisFont.MeasureText(hourText);
            float hourX = p1.X - hourWidth / 2;
            if (hourX < 2)
                hourX = 2;
            if (hourX + hourWidth > plotWidth - 2)
                hourX = plotWidth - 2 - hourWidth;

            paint.Color = bgColor.WithAlpha(PlateAlpha);
            paint.Style = SKPaintStyle.Fill;
            canvas.DrawRect(hourX - 2, intHeight - 12, hourWidth + 4, 11, paint);
            canvas.DrawText(hourText, hourX, intHeight - 3, SKTextAlign.Left, axisFont, axisPaint);
        }


        bool init = false;
        SKPoint point1 = new(0, 0);
        SKPoint point2 = new(0, 0);
        // Same story as higher up: the candles read there are the ones drawn, so there is no reason
        // to walk the list a second time while another thread writes into it.
        foreach (CryptoCandle candle in graphCandles)
        {
            float value = (float)BarometerCandleFields.ReadForGraph(candle!, graphValue);
            point2.X = offsetX + scaleX * (float)(candle!.OpenTime - loX);
            point2.Y = offsetY + scaleY * value;
            //GlobalData.AddTextToLogTab(candle.OhlcText(symbol.DisplayFormat) + " " + point2.X.ToString("N8") + " " + point2.Y.ToString("N8"));

            if (init)
            {
                // Green above the reference line, red below it. Figures without such a line
                // (spread) are never good or bad, so those get one neutral colour. Not grey:
                // that vanished against the grey grid lines on a dark background.
                // WhiteSmoke was that neutral colour, and on the light theme it failed the same
                // way round the other side: near white on a near white background. It now takes
                // the theme text colour, exactly as the Photino chart uses --text-primary.
                if (!referenceLine.HasValue)
                {
                    paint.Color = fgColor;
                    paint.StrokeWidth = 1;
                    paint.Style = SKPaintStyle.Stroke;
                }
                else if (value < referenceLine.Value)
                {
                    //g.DrawLine(Pens.Red, point1, point2, paint);
                    paint.Color = SKColors.Red;
                    paint.StrokeWidth = 1;
                    paint.Style = SKPaintStyle.Stroke;
                }
                else
                {
                    paint.Color = SKColors.Green;
                    paint.StrokeWidth = 1;
                    paint.Style = SKPaintStyle.Stroke;
                    //g.DrawLine(Pens.DarkGreen, point1, point2, paint);
                }
                canvas.DrawLine(point1, point2, paint);
            }

            point1 = point2;
            init = true;
        }

        // Timestamp in the top left corner, opposite the hour labels along the bottom: those form
        // the axis, this is the moment the measurement was taken.
        //
        // It is drawn INTO the bitmap because the Avalonia view has nowhere else to put it - the
        // BarometerTime property has been kept up to date for a long time without a single binding
        // reading it, so the time was simply not on screen. Taken from hiX rather than from that
        // property: this method runs BEFORE the property is refreshed, so binding to it would draw
        // the previous minute. The +1 turns the open time of the last candle into its close time.
        string timeText = (hiX + 1).ToLocalTime().ToString("HH:mm");
        using var timeFont = new SKFont { Size = 11, Embolden = true };
        using var timePaint = new SKPaint
        {
            IsAntialias = true,
            Color = fgColor,        // black on the light theme, white on the dark one
            Style = SKPaintStyle.Fill,
        };
        float timeWidth = timeFont.MeasureText(timeText);
        paint.Color = bgColor.WithAlpha(PlateAlpha);
        paint.Style = SKPaintStyle.Fill;
        // Top-right since the graph selection in the view lies over the top-left corner: the newest
        // point is on the right, so the moment of the measurement sits above it, against the value
        // scale. The plate stops one pixel short of the scale line at plotWidth.
        //canvas.DrawRect(1, 1, timeWidth + 4, 13, paint);
        //canvas.DrawText(timeText, 3, 11, SKTextAlign.Left, timeFont, timePaint);
        canvas.DrawRect(plotWidth - timeWidth - 5, 1, timeWidth + 4, 13, paint);
        canvas.DrawText(timeText, plotWidth - 3, 11, SKTextAlign.Right, timeFont, timePaint);
        //??????? dead code..
        //}
        //else
        //{
        //    // TODO: Een kruis door de bitmap zetten zodat we iets zien (het is nu een lege bitmap)
        //    var info = new SKImageInfo(intWidth, intHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        //    using var surface = SKSurface.Create(info, frameBuffer.Address, frameBuffer.RowBytes);
        //    var canvas = surface.Canvas;

        //    // Clear background
        //    canvas.Clear(bgColor);
        //}
        ChartImage = bitmap;
    }



    private bool CalculateBarometer()
    {
        try
        {
            if (GlobalData.ApplicationStatus != CryptoApplicationStatus.Running)
                return false;
            if (string.IsNullOrEmpty(SelectedQuote))
                return false;
            if (string.IsNullOrEmpty(SelectedInterval))
                return false;

            // Calculate the latest barometer if needed.
            //
            // Without the market trend: this method is called straight from the dashboard timer,
            // which is a DispatcherTimer and therefore runs on the UI thread, and measuring the
            // trend walks every coin of the quote. The scanner session recalculates the same
            // barometer every thirty seconds on a background thread and does measure it there, so
            // the graph gets its value regardless - see BarometerTools.ExecuteAsync.
            BarometerTools barometerTools = new();
            barometerTools.ExecuteAsync(false);


            // Update the barometer graph
            if (GlobalData.ActiveExchange == null)
                return false;

            string quoteName = SelectedQuote;
            if (!GlobalData.Settings.QuoteCoins.TryGetValue(quoteName, out CryptoQuoteData? quoteData))
                return false;

            string intervalName = SelectedInterval;
            if (string.IsNullOrEmpty(intervalName))
                return false;

            if (!GlobalData.IntervalListPeriodName.TryGetValue(intervalName, out CryptoInterval? interval))
                return false;

            // One candle holds five numbers, so the figures are spread over two barometer symbols and
            // the figure picked in the dropdown decides which one the graph reads.
            string barometerSymbolName = BarometerCandleFields.GetSymbolName(BarometerCandleFields.Parse(SelectedGraphValue)) + quoteData.Name;
            if (!GlobalData.ActiveExchange.TryGetSymbolByPair(barometerSymbolName, out CryptoSymbol? symbol))
                return false;

            CryptoSymbolInterval symbolPeriod = symbol.GetSymbolInterval(interval.IntervalPeriod);
            CreateBarometerBitmap(symbolPeriod);


            // Update the barometer Values
            CryptoIntervalPeriod[] list = [CryptoIntervalPeriod.interval1h, CryptoIntervalPeriod.interval4h, CryptoIntervalPeriod.interval1d];
            foreach (CryptoIntervalPeriod intervalPeriod in list)
            {
                CryptoBarometerData? barometerData = GlobalData.ActiveExchange!.Data.GetBarometer(quoteData.Name, intervalPeriod);
                if (barometerData != null)
                {
                    if (barometerData.PriceBarometer != null)
                    {
                        string tooltip = BarometerCandleFields.Describe(barometerData);
                        if (intervalPeriod == CryptoIntervalPeriod.interval1h)
                        {
                            Barometer1h = barometerData.PriceBarometer.Value;
                            Barometer1hTooltip = tooltip;
                        }
                        else if (intervalPeriod == CryptoIntervalPeriod.interval4h)
                        {
                            Barometer4h = barometerData.PriceBarometer.Value;
                            Barometer4hTooltip = tooltip;
                        }
                        else if (intervalPeriod == CryptoIntervalPeriod.interval1d)
                        {
                            Barometer1d = barometerData.PriceBarometer.Value;
                            Barometer1dTooltip = tooltip;
                        }
                    }
                }
            }


            // Update the barometer time
            try
            {
                if (symbolPeriod.CandleList.Count > 0)
                {
                    CryptoCandle candle = symbolPeriod.CandleList.Values.Last();
                    _barometerCalculated = (candle.OpenTime + 1).ToDateTime().ToLocalTime().ToString("HH:mm");
                }
            }
            catch (InvalidOperationException)
            {
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return true;
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "");
            GlobalData.AddTextToLogTab(error.ToString());
            return false;
        }
    }


    internal void OnSymbolTapped(DashboardSymbolViewModel symbolViewModel)
    {
        switch (symbolViewModel.Type)
        {
            case IndicatorType.Exchange:
                CryptoExternalUrlType tradingAppInternExtern = CryptoExternalUrlType.External;
                if (GlobalData.Settings.General.TradingApp == CryptoTradingApp.TradingView || GlobalData.Settings.General.TradingApp == CryptoTradingApp.ExchangeUrl)
                    tradingAppInternExtern = GlobalData.Settings.General.TradingAppInternExtern;
                GlobalData.LoadWebLinkConfiguration(); // refresh links

                if (!string.IsNullOrEmpty(symbolViewModel.Symbol) &&
                    GlobalData.ActiveExchange!.SymbolListName.TryGetValue(symbolViewModel.Symbol, out CryptoSymbol? symbol))
                {
                    var interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval15m];
                    CommandHelper.ActivateTradingApp(GlobalData.Settings.General.TradingApp, symbol, interval, tradingAppInternExtern);
                }
                break;
            case IndicatorType.TradingView:
            case IndicatorType.FearAndGreed:
                App.OpenInInternalBrowser(symbolViewModel.GetUrl(), true);
                break;
        }


    }


}