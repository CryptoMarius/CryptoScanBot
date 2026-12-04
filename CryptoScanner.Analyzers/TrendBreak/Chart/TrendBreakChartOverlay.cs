using CryptoScanner.Analyzers.Chart;
using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Model;

using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Series;

namespace CryptoScanner.Analyzers.TrendBreak.Chart;

/// <summary>
/// The trend EMA, the breakout levels (highest high and lowest low of the previous candles) and a
/// label on every candle where the strategy gives a signal. The values come from a replay of
/// <see cref="TrendBreakCalculator"/> over the candles of the chart, the same class the signal reads.
/// The replay starts at the first candle of the chart, so near the left edge the EMA, the step
/// filter and the trade the strategy follows can differ from what the scanner had.
/// </summary>
public class TrendBreakChartOverlay : IChartOverlay
{
    public string Label => "Trend breakout";
    public string GroupKey => "trendbreak";
#pragma warning disable CS0067 // Required by IChartOverlay; raised externally when needed
    public event Action? RequestRedraw;
#pragma warning restore CS0067

    public const string KeyEma = "trendbreakEma";
    public const string KeyUpper = "trendbreakUpper";
    public const string KeyLower = "trendbreakLower";

    public IReadOnlyList<ChartOverlayStyleDefinition> StyleDefinitions { get; } =
    [
        new() { Key = KeyEma, Label = "Trend EMA", Color = "#FFFFB300", LineWidth = 2 },
        new() { Key = KeyUpper, Label = "Highest high", Color = "#FF43A047", LineWidth = 1 },
        new() { Key = KeyLower, Label = "Lowest low", Color = "#FFE53935", LineWidth = 1 },
    ];

    private static readonly OxyColor EmaColor = OxyColor.FromArgb(255, 255, 179, 0);     // amber
    private static readonly OxyColor UpperColor = OxyColor.FromArgb(255, 67, 160, 71);   // green
    private static readonly OxyColor LowerColor = OxyColor.FromArgb(255, 229, 57, 53);   // red

    public void Draw(object plotModel, CryptoSymbol symbol, CryptoInterval interval,
                     List<CryptoCandle> candles, CandleTime minDate, CandleTime maxDate, string group)
    {
        var chart = (PlotModel)plotModel;
        if (candles.Count == 0)
            return;

        var values = TrendBreakCalculator.Compute(candles, TrendBreakPlugin.Settings);

        LineSeries MakeLine(string title, string key, OxyColor fallback, double thickness) => new()
        {
            Title = title,
            Color = ChartStyleOxy.ColorFor(key, fallback),
            StrokeThickness = ChartStyleOxy.ThicknessFor(key, thickness),
            LineStyle = ChartStyleOxy.LineStyleFor(key, LineStyle.Solid),
            YAxisKey = "price",
            Tag = group,
        };
        var emaLine = MakeLine("trendbreak.ema", KeyEma, EmaColor, 2);
        var upperLine = MakeLine("trendbreak.upper", KeyUpper, UpperColor, 1);
        var lowerLine = MakeLine("trendbreak.lower", KeyLower, LowerColor, 1);

        for (int i = 0; i < candles.Count; i++)
        {
            var candle = candles[i];
            CandleTime openTime = CandleTime.AlignFromDateTime(candle.Date, interval.Duration);
            if (openTime < minDate || openTime > maxDate)
                continue;
            if (!values[i].HasValue)
                continue;

            double x = openTime.Minutes;
            emaLine.Points.Add(new DataPoint(x, values[i].Ema));
            upperLine.Points.Add(new DataPoint(x, values[i].Upper));
            lowerLine.Points.Add(new DataPoint(x, values[i].Lower));

            if (values[i].Signal == -1)
                AddLabel(chart, x, (double)candle.High, "short", VerticalAlignment.Bottom, group);
            if (values[i].Signal == 1)
                AddLabel(chart, x, (double)candle.Low, "long", VerticalAlignment.Top, group);
        }

        chart.Series.Add(emaLine);
        chart.Series.Add(upperLine);
        chart.Series.Add(lowerLine);
    }

    public IReadOnlyList<ChartOverlaySeries> GetSeries(CryptoSymbol symbol, CryptoInterval interval, List<CryptoCandle> candles)
    {
        if (candles.Count == 0)
            return [];

        var values = TrendBreakCalculator.Compute(candles, TrendBreakPlugin.Settings);

        var ema = ((IChartOverlay)this).SeriesFor(KeyEma);
        var upper = ((IChartOverlay)this).SeriesFor(KeyUpper);
        var lower = ((IChartOverlay)this).SeriesFor(KeyLower);

        for (int i = 0; i < candles.Count; i++)
        {
            if (!values[i].HasValue)
                continue;

            long time = CandleTime.AlignFromDateTime(candles[i].Date, interval.Duration).ToUnixSeconds();
            ema.Points.Add(new ChartOverlayPoint { Time = time, Value = values[i].Ema });
            upper.Points.Add(new ChartOverlayPoint { Time = time, Value = values[i].Upper });
            lower.Points.Add(new ChartOverlayPoint { Time = time, Value = values[i].Lower });
        }

        return [ema, upper, lower];
    }

    public IReadOnlyList<ChartOverlayLabel> GetLabels(CryptoSymbol symbol, CryptoInterval interval, List<CryptoCandle> candles)
    {
        if (candles.Count == 0)
            return [];

        // Same replay as Draw, so the web chart shows the labels at the very same candles.
        var values = TrendBreakCalculator.Compute(candles, TrendBreakPlugin.Settings);
        var labels = new List<ChartOverlayLabel>();
        for (int i = 0; i < candles.Count; i++)
        {
            if (values[i].Signal == 0)
                continue;

            long time = CandleTime.AlignFromDateTime(candles[i].Date, interval.Duration).ToUnixSeconds();
            if (values[i].Signal == -1)
                labels.Add(new ChartOverlayLabel { Time = time, Above = true, Price = (double)candles[i].High, Text = "short" });
            else
                labels.Add(new ChartOverlayLabel { Time = time, Above = false, Price = (double)candles[i].Low, Text = "long" });
        }
        return labels;
    }

    private static void AddLabel(PlotModel chart, double x, double y, string text, VerticalAlignment vAlign, string group)
    {
        const double gapPixels = 20;
        double offsetY = vAlign == VerticalAlignment.Bottom ? -gapPixels : gapPixels;

        chart.Annotations.Add(new TextAnnotation
        {
            Text = text,
            TextPosition = new DataPoint(x, y),
            Offset = new ScreenVector(0, offsetY),
            TextHorizontalAlignment = HorizontalAlignment.Center,
            TextVerticalAlignment = vAlign,
            TextColor = OxyColors.White,
            Background = OxyColors.Undefined,
            Stroke = OxyColors.Transparent,
            StrokeThickness = 0,
            FontSize = 9,
            YAxisKey = "price",
            Tag = group,
        });
    }
}
