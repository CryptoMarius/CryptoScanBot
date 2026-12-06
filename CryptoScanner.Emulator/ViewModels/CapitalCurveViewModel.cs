using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using CryptoScanner.Chart.ViewModels.Chart;
using CryptoScanner.Core.Context;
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
        string? json = database.Connection.QueryFirstOrDefault<string?>(
            "select EquityCurveJson from EmulatorRun where Id = @runId", new { runId });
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
        string? json = PositionDigest.Unpack(database.Connection.QueryFirstOrDefault<string?>(
            "select PositionDigestJson from EmulatorRun where Id = @runId", new { runId }));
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
        string? json = PositionDigest.Unpack(database.Connection.QueryFirstOrDefault<string?>(
            "select MarketStateJson from EmulatorRun where Id = @runId", new { runId }));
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


    private void Show(int runId, string label)
    {
        List<AssetSnapshotTools.AssetSnapshotDay> days = LoadDays(runId);
        if (days.Count == 0)
        {
            Caption = $"Run #{runId} {label}: no capital snapshots (a run from before 30-08-2026, or without asset management).";
            Model = null;
            return;
        }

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
        MarketStateSeries? marketState = LoadMarketState(runId);

        // Larger fonts than the OxyPlot default: this is read at a glance from across the desk.
        var model = new PlotModel
        {
            TextColor = Const.ChartTextColor,
            Background = Const.ChartSurfaceColor,
            DefaultFontSize = 14,
            TitleFontSize = 16,
            //Title = "Capital per day",
            Title = marketState != null ? "Capital, and the market state per hour" : "Capital",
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
            StartPosition = marketState != null ? 0.30 : 0.0,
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

        if (marketState != null)
            AddMarketState(model, marketState);

        Model = model;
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
}
