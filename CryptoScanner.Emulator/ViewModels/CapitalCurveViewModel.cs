using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using CryptoScanner.Chart.ViewModels.Chart;
using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Dapper;

using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;

using System.Globalization;
using System.Text.Json;

namespace CryptoScanner.Emulator.ViewModels;

/// <summary>
/// The capital per day of the run selected in the Results grid, or of the last finished run until
/// a row is selected (open point 53): one point on the start day with
/// the start capital, one per replayed day, and a last point with the end result, read from the
/// AssetSnapshot rows the run wrote. Shows whether a run grew steadily or lost it all in one day,
/// which the single result figure in the grid cannot tell.
/// </summary>
public partial class CapitalCurveViewModel : ObservableObject
{
    [ObservableProperty]
    private PlotModel? _model;

    [ObservableProperty]
    private string _caption = "";

    // The run last chosen in the Results grid; null until a row is selected. Refresh shows this run
    // again, also after the main window jumped to the latest run when a run finished.
    private int? _selectedRunId;

    // The run whose curve is on screen (also when it came from ShowLatest), the starting point of
    // the Previous / Next buttons.
    private int? _shownRunId;
    private string _shownLabel = "";

    /// <summary>The figures the strip under the capital line can show (07-12-2026).</summary>
    public IReadOnlyList<CapitalLowerFigure> Figures => CapitalLowerStrip.Figures;

    /// <summary>The barometer intervals the emulator measures.</summary>
    public IReadOnlyList<string> Intervals => CapitalLowerStrip.Intervals;

    [ObservableProperty]
    private CapitalLowerFigure _selectedFigure = CapitalLowerStrip.Figures[0];

    [ObservableProperty]
    private string _selectedInterval = "4h";

    // The interval only means something for a barometer figure, as on the dashboards
    [ObservableProperty]
    private bool _intervalEnabled;


    partial void OnSelectedFigureChanged(CapitalLowerFigure value)
    {
        IntervalEnabled = value.UsesInterval;
        Redraw();
    }


    partial void OnSelectedIntervalChanged(string value) => Redraw();


    // The three check boxes above the chart: which lines of the strip under the capital are drawn
    // (07-12-2026). A switch only hides or shows the series of the chart on screen, nothing is loaded again.
    // Line and EMA 24 start off since 13-12-2026: with all four on the chart had too many lines at once
    [ObservableProperty]
    //private bool _showStripLine = true;
    private bool _showStripLine = false;

    [ObservableProperty]
    //private bool _showStripEma24 = true;
    private bool _showStripEma24 = false;

    [ObservableProperty]
    private bool _showStripEma72 = true;

    // The BTC price over the capital line, on its own axis on the right (07-12-2026)
    [ObservableProperty]
    private bool _showBtcPrice = true;

    private const string BtcPriceTag = "btc.price";
    private const string BtcAxisKey = "btc";

    private const string StripLineTag = "strip.line";
    private const string StripEma24Tag = "strip.ema24";
    private const string StripEma72Tag = "strip.ema72";


    partial void OnShowStripLineChanged(bool value) => ApplyStripVisibility();
    partial void OnShowStripEma24Changed(bool value) => ApplyStripVisibility();
    partial void OnShowStripEma72Changed(bool value) => ApplyStripVisibility();
    partial void OnShowBtcPriceChanged(bool value) => ApplyStripVisibility();


    //private (bool Line, bool Ema24, bool Ema72) StripVisibility => (ShowStripLine, ShowStripEma24, ShowStripEma72);
    private (bool Line, bool Ema24, bool Ema72, bool Btc) StripVisibility => (ShowStripLine, ShowStripEma24, ShowStripEma72, ShowBtcPrice);


    private void ApplyStripVisibility()
    {
        if (Model == null)
            return;
        SetStripVisibility(Model, StripVisibility);
        Model.InvalidatePlot(false);
    }


    //private static void SetStripVisibility(PlotModel model, (bool Line, bool Ema24, bool Ema72) visible)
    private static void SetStripVisibility(PlotModel model, (bool Line, bool Ema24, bool Ema72, bool Btc) visible)
    {
        // The BTC axis goes with its line, or an empty scale stays on the right
        foreach (Axis axis in model.Axes)
        {
            if (axis.Key == BtcAxisKey)
                axis.IsAxisVisible = visible.Btc;
        }

        foreach (Series series in model.Series)
        {
            if (series.Tag is not string tag)
                continue;
            series.IsVisible = tag switch
            {
                StripLineTag => visible.Line,
                StripEma24Tag => visible.Ema24,
                StripEma72Tag => visible.Ema72,
                BtcPriceTag => visible.Btc,
                _ => series.IsVisible,
            };
        }
    }


    /// <summary>The run on screen again, with the figure now chosen for the strip.</summary>
    private void Redraw()
    {
        if (_shownRunId is not int runId)
            return;
        try
        {
            Show(runId, _shownLabel);
        }
        catch (Exception ex)
        {
            Caption = $"Failed to load the capital curve of run #{runId}: {ex.Message}";
            Model = null;
        }
    }

    /// <summary>
    /// Raised by the Previous / Next buttons and the arrow keys with the run on screen and the step
    /// (-1 or +1). The Results grid picks the neighbouring row in the order it shows and selects it,
    /// so the grid and this tab stay on the same run.
    /// </summary>
    public event Action<int, int>? StepRequested;

    /// <summary>
    /// The * key (09-12-2026): selects the run with this Id in the Results grid, which then shows it
    /// here. Returns null when done, or why not. Set by the main window.
    /// </summary>
    public Func<int, string?>? GoToRun { get; set; }


    /// <summary>The Previous button and the left arrow key: the run above in the Results grid.</summary>
    [RelayCommand]
    public void PreviousRun() => Step(-1);


    /// <summary>The Next button and the right arrow key: the run below in the Results grid.</summary>
    [RelayCommand]
    public void NextRun() => Step(+1);


    private void Step(int step)
    {
        int? current = _selectedRunId ?? _shownRunId;
        if (current is int runId)
            StepRequested?.Invoke(runId, step);
    }


    /// <summary>
    /// The Refresh button: the run selected in the Results grid, or the latest finished run when none
    /// is selected yet. It was bound to <see cref="ShowLatest"/> until 31-10-2026 and so jumped away
    /// from the selected run.
    /// </summary>
    [RelayCommand]
    public void Refresh()
    {
        if (_selectedRunId is int runId)
            ShowRun(runId);
        else
            ShowLatest();
    }


    /// <summary>Load the curve of the most recently started run that has finished.</summary>
    [RelayCommand]
    public void ShowLatest()
    {
        try
        {
            using var database = new CryptoDatabase();
            database.Open();
            var run = database.Connection.QueryFirstOrDefault<(int Id, string? Label)>(
                "select Id, Label from EmulatorRun where FinishedAt is not null order by StartedAt desc limit 1");
            if (run.Id == 0)
            {
                Caption = "No finished run yet.";
                Model = null;
                return;
            }
            Show(run.Id, run.Label ?? "");
        }
        catch (Exception ex)
        {
            Caption = $"Failed to load the capital curve: {ex.Message}";
            Model = null;
        }
    }


    /// <summary>Load the curve of the run selected in the Results grid.</summary>
    public void ShowRun(int runId)
    {
        _selectedRunId = runId;
        try
        {
            using var database = new CryptoDatabase();
            database.Open();
            string? label = database.Connection.QueryFirstOrDefault<string?>(
                "select Label from EmulatorRun where Id = @runId", new { runId });
            Show(runId, label ?? "");
        }
        catch (Exception ex)
        {
            Caption = $"Failed to load the capital curve of run #{runId}: {ex.Message}";
            Model = null;
        }
    }


    /// <summary>
    /// The capital per day of a run. The AssetSnapshot rows only exist for the run that is busy or
    /// finished last (the next run clears them), so an older run falls back to the copy of the same
    /// series it stored in EmulatorRun.EquityCurveJson when it finished.
    /// </summary>
    private static List<AssetSnapshotTools.AssetSnapshotDay> LoadDays(int runId)
    {
        List<AssetSnapshotTools.AssetSnapshotDay> days = AssetSnapshotTools.LoadDailyTotals(runId);
        if (days.Count > 0)
            return days;

        using var database = new CryptoDatabase();
        database.Open();
        string? json = CryptoScanner.Emulator.Engine.EmulatorDb.QueryRun<string?>(database, "select EquityCurveJson", runId);
        if (string.IsNullOrEmpty(json))
            return days;

        // {"v":1,"cols":["date","value"],"rows":[["2026-01-01",100000],...]} (EmulatorDb.EquityCurveJson)
        using JsonDocument document = JsonDocument.Parse(json);
        foreach (JsonElement row in document.RootElement.GetProperty("rows").EnumerateArray())
        {
            days.Add(new AssetSnapshotTools.AssetSnapshotDay
            {
                Date = DateTime.ParseExact(row[0].GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Value = row[1].GetDecimal(),
            });
        }
        return days;
    }


    /// <summary>
    /// The realised profit of every closed position of the run at its close time, in close order,
    /// from the position digest. Positions still open at the end have no close time and are left out:
    /// their value is in the daily line.
    /// </summary>
    private static List<(DateTime Time, decimal Profit)> LoadClosedPositions(int runId)
    {
        List<(DateTime Time, decimal Profit)> result = [];
        using var database = new CryptoDatabase();
        database.Open();
        string? json = PositionDigest.Unpack(CryptoScanner.Emulator.Engine.EmulatorDb.QueryRun<string?>(database, "select PositionDigestJson", runId));
        if (string.IsNullOrEmpty(json))
            return result;

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        List<string> columns = root.GetProperty("cols").EnumerateArray().Select(c => c.GetString() ?? "").ToList();
        int close = columns.IndexOf("close"), profit = columns.IndexOf("profit");
        if (close < 0 || profit < 0)
            return result;

        foreach (JsonElement row in root.GetProperty("rows").EnumerateArray())
        {
            if (row.GetArrayLength() <= Math.Max(close, profit) || row[close].ValueKind == JsonValueKind.Null
                || row[profit].ValueKind == JsonValueKind.Null)
                continue;
            result.Add((CandleTime.Epoch.AddMinutes(row[close].GetInt64()), row[profit].GetDecimal()));
        }
        result.Sort((a, b) => a.Time.CompareTo(b.Time));
        return result;
    }


    /// <summary>The market state per hour the run stored (MarketStateJson); null for a run from before 05-12-2026.</summary>
    private sealed class MarketStateSeries
    {
        public string Interval = "";
        public decimal[]? Long;
        public decimal[]? Short;
        public List<(DateTime Time, double Score)> Points = [];
    }


    private static MarketStateSeries? LoadMarketState(int runId)
    {
        using var database = new CryptoDatabase();
        database.Open();
        string? json = PositionDigest.Unpack(CryptoScanner.Emulator.Engine.EmulatorDb.QueryRun<string?>(database, "select MarketStateJson", runId));
        if (string.IsNullOrEmpty(json))
            return null;

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        static decimal[]? Band(JsonElement root, string name) =>
            root.TryGetProperty(name, out JsonElement band) && band.ValueKind == JsonValueKind.Array && band.GetArrayLength() == 2
                ? [band[0].GetDecimal(), band[1].GetDecimal()] : null;

        MarketStateSeries series = new()
        {
            Interval = root.TryGetProperty("interval", out JsonElement interval) ? interval.GetString() ?? "" : "",
            Long = Band(root, "long"),
            Short = Band(root, "short"),
        };
        List<string> columns = root.GetProperty("cols").EnumerateArray().Select(c => c.GetString() ?? "").ToList();
        int time = columns.IndexOf("time"), score = columns.IndexOf("score");
        if (time < 0 || score < 0)
            return null;
        foreach (JsonElement row in root.GetProperty("rows").EnumerateArray())
            series.Points.Add((CandleTime.Epoch.AddMinutes(row[time].GetInt64()), row[score].GetDouble()));
        return series.Points.Count > 0 ? series : null;
    }


    // Counts the loads, so a slow load that finishes after a newer one was asked for is dropped
    private int _loadVersion;


    /// <summary>
    /// Loads the curve of a run on a background thread and puts it on screen when it is ready
    /// (07-12-2026). It ran on the UI thread before and froze the window for up to 40 seconds,
    /// without a word, while an emulator run kept the machine busy.
    /// </summary>
    private void Show(int runId, string label)
    {
        _shownRunId = runId;
        _shownLabel = label;
        int version = ++_loadVersion;
        CapitalLowerFigure figure = SelectedFigure;
        string interval = SelectedInterval;
        Caption = $"Run #{runId} {label}: loading the capital curve...";

        Task.Run(() => Build(runId, label, figure, interval)).ContinueWith(task =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (version != _loadVersion)
                    return;
                if (task.IsFaulted)
                {
                    Caption = $"Failed to load the capital curve of run #{runId}: {task.Exception?.GetBaseException().Message}";
                    Model = null;
                    return;
                }
                Caption = task.Result.Caption;
                // The check boxes as they are now, also when they changed during the load
                if (task.Result.Model != null)
                    SetStripVisibility(task.Result.Model, StripVisibility);
                Model = task.Result.Model;
            });
        });
    }


    /// <summary>The caption and the chart of a run; the chart is null when there is nothing to draw.</summary>
    private static (string Caption, PlotModel? Model) Build(int runId, string label, CapitalLowerFigure figure, string intervalName)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string Caption;
        List<AssetSnapshotTools.AssetSnapshotDay> days = LoadDays(runId);
        if (days.Count == 0)
        {
            Caption = $"Run #{runId} {label}: no capital snapshots (a run from before 30-08-2026, or without asset management).";
            return (Caption, null);
        }
        long msDays = stopwatch.ElapsedMilliseconds;

        decimal start = days[0].Value;
        decimal end = days[^1].Value;
        decimal change = start != 0 ? 100m * (end - start) / start : 0m;
        //Caption = $"Run #{runId} {label}: {start:N2} to {end:N2} ({change:+0.00;-0.00}%) over {days.Count} day(s)";
        // Says what the change is since 31-10-2026: the capital line values the open positions at the
        // price of the day, so end - start is the Total PnL column of the grid, and the percentage is
        // NOT the Return % column (realised profit only, and only with asset management on).
        Caption = $"Run #{runId} {label}: {start:N2} to {end:N2} over {days.Count} day(s): Total PnL {end - start:+#,##0.00;-#,##0.00}, " +
            $"{change:+0.00;-0.00}% of the start, open positions included";

        // The realised line: the start capital plus the profit of every closed position at its close
        // time (05-12-2026). The daily points value the open positions as well, so where the two lines
        // part, positions were open under water (or in profit) on that day.
        List<(DateTime Time, decimal Profit)> closed = LoadClosedPositions(runId);
        //MarketStateSeries? marketState = LoadMarketState(runId);
        // The strip under the capital: the market state as before, or the figure chosen above the chart
        long msClosed = stopwatch.ElapsedMilliseconds;
        CapitalLowerStrip lowerStrip = CapitalLowerStrip.Load(runId, figure, intervalName);
        CapitalLowerStrip? lower = lowerStrip.Points.Count > 0 ? lowerStrip : null;
        if (lowerStrip.Note != null)
            Caption += $"\n{lowerStrip.Note}";
        long msStrip = stopwatch.ElapsedMilliseconds;
        (List<(DateTime Time, double Close)> btcPoints, string btcName, string? btcNote) = CapitalLowerStrip.LoadBtcPrice(runId);
        if (btcNote != null)
            Caption += $"\n{btcNote}";
        long msBtc = stopwatch.ElapsedMilliseconds;

        // Larger fonts than the OxyPlot default: this is read at a glance from across the desk.
        var model = new PlotModel
        {
            TextColor = Const.ChartTextColor,
            Background = Const.ChartSurfaceColor,
            DefaultFontSize = 14,
            TitleFontSize = 16,
            //Title = "Capital per day",
            //Title = marketState != null ? "Capital, and the market state per hour" : "Capital",
            Title = lower != null ? $"Capital, and {lower.Title} per hour" : "Capital",
            IsLegendVisible = true,
        };
        model.Legends.Add(new OxyPlot.Legends.Legend
        {
            LegendPosition = OxyPlot.Legends.LegendPosition.TopLeft,
            LegendTextColor = Const.ChartTextColor,
            LegendBackground = OxyColor.FromArgb(160, 0, 0, 0),
        });

        model.Axes.Add(new DateTimeAxis
        {
            Position = AxisPosition.Bottom,
            StringFormat = "dd-MM",
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(80, 255, 255, 255),
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
        });

        // Whole numbers only when the line moves by whole numbers: a run that ends at 2,000.46 has
        // its gridlines a few cents apart, and with N0 every label read "2,000".
        decimal lowest = days.Min(day => day.Value);
        decimal highest = days.Max(day => day.Value);
        // The realised line counts as well, it can run below or above every daily point
        List<DataPoint> realised = [new DataPoint(DateTimeAxis.ToDouble(days[0].Date), (double)start)];
        decimal running = start;
        foreach ((DateTime time, decimal profit) in closed)
        {
            running += profit;
            realised.Add(new DataPoint(DateTimeAxis.ToDouble(time), (double)running));
            if (running < lowest)
                lowest = running;
            if (running > highest)
                highest = running;
        }
        decimal range = highest - lowest;
        string valueFormat = range >= 100m ? "N0" : range >= 10m ? "N1" : "N2";

        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            Key = "capital",
            // The upper part of the chart when the market state gets the strip below it
            //StartPosition = marketState != null ? 0.30 : 0.0,
            StartPosition = lower != null ? 0.30 : 0.0,
            EndPosition = 1.0,
            // Not from zero: the movement on top of the start capital is the interesting part
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(80, 255, 255, 255),
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
            StringFormat = valueFormat,
        });

        if (closed.Count > 0)
        {
            var realisedSeries = new LineSeries
            {
                Title = $"Realised, per closed position ({closed.Count:N0})",
                Color = OxyColors.Orange,
                StrokeThickness = 1.5,
                YAxisKey = "capital",
                TrackerFormatString = "{2:dd-MM-yyyy HH:mm}\n{4:N2}",
            };
            realisedSeries.Points.AddRange(realised);
            model.Series.Add(realisedSeries);
        }

        var series = new LineSeries
        {
            //Title = "Capital",
            Title = "Capital per day, open positions included",
            YAxisKey = "capital",
            Color = OxyColors.DodgerBlue,
            StrokeThickness = 2,
            MarkerType = MarkerType.Circle,
            MarkerSize = 3,
            MarkerFill = OxyColors.DodgerBlue,
            TrackerFormatString = "{2:dd-MM-yyyy}\n{4:N2}",
        };
        foreach (AssetSnapshotTools.AssetSnapshotDay day in days)
            series.Points.Add(new DataPoint(DateTimeAxis.ToDouble(day.Date), (double)day.Value));
        model.Series.Add(series);

        // The start capital as a line, so a glance says whether the run is above or below it
        model.Annotations.Add(new LineAnnotation
        {
            Type = LineAnnotationType.Horizontal,
            Y = (double)start,
            YAxisKey = "capital",
            Color = OxyColors.White,
            StrokeThickness = 1,
            LineStyle = LineStyle.Dash,
        });

        if (btcPoints.Count > 0)
            AddBtcPrice(model, btcPoints, btcName, lower != null ? 0.30 : 0.0);

        //if (marketState != null)
        //    AddMarketState(model, marketState);
        if (lower != null)
            AddLowerStrip(model, lower);

        // Where the time goes, for the next time the tab is slow
        ScannerLog.Logger.Info($"Capital curve run #{runId}: days {msDays} ms, closed positions {msClosed - msDays} ms, "
            + $"{figure.Name} {msStrip - msClosed} ms, BTC price {msBtc - msStrip} ms, chart {stopwatch.ElapsedMilliseconds - msBtc} ms");
        return (Caption, model);
    }


    /// <summary>
    /// The close of BTC per hour over the capital line, on its own scale on the right, so its shape can
    /// be held against the capital: whether the run rose and fell with BTC or went its own way.
    /// </summary>
    private static void AddBtcPrice(PlotModel model, List<(DateTime Time, double Close)> points, string name, double startPosition)
    {
        double low = points.Min(p => p.Close), high = points.Max(p => p.Close);
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Right,
            Key = BtcAxisKey,
            StartPosition = startPosition,
            EndPosition = 1.0,
            Minimum = low - 0.02 * (high - low),
            Maximum = high + 0.02 * (high - low),
            AxislineColor = OxyColors.Goldenrod,
            AxislineStyle = LineStyle.Solid,
            TextColor = OxyColors.Goldenrod,
            TicklineColor = OxyColors.Goldenrod,
            StringFormat = "N0",
        });
        var line = new LineSeries
        {
            Title = $"{name} close per hour (right axis)",
            Tag = BtcPriceTag,
            YAxisKey = BtcAxisKey,
            Color = OxyColor.FromArgb(200, 218, 165, 32),
            StrokeThickness = 1,
            TrackerFormatString = "{2:dd-MM-yyyy HH:mm}\n" + name + " {4:N2}",
        };
        foreach ((DateTime time, double close) in points)
            line.Points.Add(new DataPoint(DateTimeAxis.ToDouble(time), close));
        model.Series.Add(line);
    }


    /// <summary>
    /// The market state per hour in its own strip under the capital, -100..+100, with the band each
    /// side of the run was allowed to trade in (green long, red short). Without a band the market
    /// state did not limit that side in this run; the line is then only there to read along.
    /// </summary>
    private static void AddMarketState(PlotModel model, MarketStateSeries marketState)
    {
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            Key = "state",
            StartPosition = 0.0,
            EndPosition = 0.26,
            Minimum = -100,
            Maximum = 100,
            MajorStep = 50,
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(50, 255, 255, 255),
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
            Title = "Market",
        });

        var line = new LineSeries
        {
            Title = $"Market state ({marketState.Interval} BTC)",
            Color = OxyColors.LightGray,
            StrokeThickness = 1,
            YAxisKey = "state",
            TrackerFormatString = "{2:dd-MM-yyyy HH:mm}\nMarket state {4:N0}",
        };
        foreach ((DateTime time, double score) in marketState.Points)
            line.Points.Add(new DataPoint(DateTimeAxis.ToDouble(time), score));
        model.Series.Add(line);

        void AddBand(decimal[]? band, OxyColor color)
        {
            if (band == null)
                return;
            model.Annotations.Add(new RectangleAnnotation
            {
                YAxisKey = "state",
                MinimumY = (double)band[0],
                MaximumY = (double)band[1],
                Fill = OxyColor.FromAColor(40, color),
                Layer = AnnotationLayer.BelowSeries,
            });
        }
        AddBand(marketState.Long, OxyColors.LimeGreen);
        AddBand(marketState.Short, OxyColors.Red);

        model.Annotations.Add(new LineAnnotation
        {
            Type = LineAnnotationType.Horizontal,
            Y = 0,
            YAxisKey = "state",
            Color = OxyColors.White,
            StrokeThickness = 1,
            LineStyle = LineStyle.Dot,
        });
    }


    /// <summary>
    /// The chosen figure per hour in its own strip under the capital (07-12-2026), with the band each
    /// side of the run was allowed to trade in (green long, red short). Without a band the figure did
    /// not limit that side in this run; the line is then only there to read along.
    /// </summary>
    private static void AddLowerStrip(PlotModel model, CapitalLowerStrip lower)
    {
        var axis = new LinearAxis
        {
            Position = AxisPosition.Left,
            Key = "state",
            StartPosition = 0.0,
            EndPosition = 0.26,
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(50, 255, 255, 255),
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
            Title = lower.AxisTitle,
        };
        if (lower.Minimum.HasValue)
            axis.Minimum = lower.Minimum.Value;
        if (lower.Maximum.HasValue)
            axis.Maximum = lower.Maximum.Value;
        if (lower.Minimum == -100 && lower.Maximum == 100)
            axis.MajorStep = 50;
        model.Axes.Add(axis);

        var line = new LineSeries
        {
            Title = lower.Title,
            Tag = StripLineTag,
            Color = OxyColors.LightGray,
            StrokeThickness = 1,
            YAxisKey = "state",
            TrackerFormatString = "{2:dd-MM-yyyy HH:mm}\n" + lower.Title + " {4:N2}",
        };
        foreach ((DateTime time, double value) in lower.Points)
            line.Points.Add(new DataPoint(DateTimeAxis.ToDouble(time), value));
        model.Series.Add(line);

        // An EMA 6 and an EMA 9 over the hourly figure (07-12-2026): the raw line jumps from hour to
        // hour, the averages show where it is heading. Every figure gets them, each from its own points.
        // EMA 24 and 72 instead of 6 and 9: with one point per hour 6 and 9 hours lay on the raw line
        // (about 4 points per pixel, and a figure measured on 4h only steps every 4 hours). 24 is a day,
        // 72 three days, so the strip reads calmer and the two still cross where the market turns.
        //foreach ((int period, OxyColor color) in new[] { (6, OxyColors.Gold), (9, OxyColors.DeepSkyBlue) })
        foreach ((int period, OxyColor color) in new[] { (24, OxyColors.Gold), (72, OxyColors.DeepSkyBlue) })
        {
            var ema = new LineSeries
            {
                Title = $"EMA {period}",
                Tag = period == 24 ? StripEma24Tag : StripEma72Tag,
                Color = color,
                StrokeThickness = 1.5,
                YAxisKey = "state",
                TrackerFormatString = "{2:dd-MM-yyyy HH:mm}\n" + $"EMA {period} " + "{4:N2}",
            };
            double factor = 2.0 / (period + 1);
            double? average = null;
            foreach ((DateTime time, double value) in lower.Points)
            {
                average = average == null ? value : average + factor * (value - average.Value);
                ema.Points.Add(new DataPoint(DateTimeAxis.ToDouble(time), average.Value));
            }
            model.Series.Add(ema);
        }

        // An open end of a band runs to the edge of the strip. OxyPlot 2.1 does not treat double.MinValue /
        // MaxValue as "to the axis edge" on Y: it turns them into a rectangle of infinite height, and
        // Avalonia's Canvas then stops the whole emulator with "Invalid size returned for Measure"
        // (crash of 07-12-2026, a short band of 4h barometer <= -2.5). So the open end takes the
        // lowest / highest value the strip shows, the band edges included.
        double bottom = lower.Minimum ?? lower.Points.Min(p => p.Value);
        double top = lower.Maximum ?? lower.Points.Max(p => p.Value);
        foreach ((_, double? edgeLow, double? edgeHigh) in lower.Bands)
        {
            bottom = Math.Min(bottom, edgeLow ?? bottom);
            top = Math.Max(top, edgeHigh ?? top);
        }

        foreach ((CryptoScanner.Core.Enums.CryptoTradeSide side, double? low, double? high) in lower.Bands)
        {
            OxyColor color = side == CryptoScanner.Core.Enums.CryptoTradeSide.Long ? OxyColors.LimeGreen : OxyColors.Red;
            model.Annotations.Add(new RectangleAnnotation
            {
                YAxisKey = "state",
                //MinimumY = low ?? double.MinValue,
                //MaximumY = high ?? double.MaxValue,
                MinimumY = low ?? bottom,
                MaximumY = high ?? top,
                Fill = OxyColor.FromAColor(40, color),
                Layer = AnnotationLayer.BelowSeries,
            });
            // The edges themselves, so an open band still shows where it starts
            foreach (double? edge in new[] { low, high })
            {
                if (edge == null)
                    continue;
                model.Annotations.Add(new LineAnnotation
                {
                    Type = LineAnnotationType.Horizontal,
                    Y = edge.Value,
                    YAxisKey = "state",
                    Color = OxyColor.FromAColor(160, color),
                    StrokeThickness = 1,
                    LineStyle = LineStyle.Dash,
                });
            }
        }

        double? reference = lower.ZeroLine ? 0 : lower.ReferenceLine;
        if (reference.HasValue)
        {
            model.Annotations.Add(new LineAnnotation
            {
                Type = LineAnnotationType.Horizontal,
                Y = reference.Value,
                YAxisKey = "state",
                Color = OxyColors.White,
                StrokeThickness = 1,
                LineStyle = LineStyle.Dot,
            });
        }
    }
}
