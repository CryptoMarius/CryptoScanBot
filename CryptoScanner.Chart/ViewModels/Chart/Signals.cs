using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using CryptoScanner.Analyzers.Chart;

using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Series;

namespace CryptoScanner.Chart.ViewModels.Chart;

public class Signals
{
    internal static void Draw(PlotModel chart, List<CryptoSignal> signalList, CandleTime minDate, CandleTime maxDate, string group)
    {
        var seriesShort = new ScatterSeries
        {
            Title = "s high",
            MarkerSize = 2,
            //MarkerFill = OxyColors.Red,
            // Colour from Settings / Chart styles, the same as the Photino chart
            MarkerFill = ChartStyleOxy.ColorFor("signalShort", OxyColors.Red),
            MarkerType = MarkerType.Diamond,
            YAxisKey = "price",
            Tag = group
        };

        var seriesLong = new ScatterSeries
        {
            Title = "s low",
            MarkerSize = 2,
            //MarkerFill = OxyColors.Yellow,
            MarkerFill = ChartStyleOxy.ColorFor("signalLong", OxyColors.Yellow),
            MarkerType = MarkerType.Diamond,
            YAxisKey = "price",
            Tag = group
        };

        foreach (var signal in signalList)
        {
            CandleTime closeDate = CandleTime.FromDateTime(signal.CloseDate);
            if (closeDate >= minDate && closeDate <= maxDate)
            {
                decimal y;
                ScatterSeries? series;
                if (signal.Side == CryptoTradeSide.Long)
                {
                    series = seriesLong;
                    y = 0.99m * signal.SignalPrice;
                }
                else
                {
                    series = seriesShort;
                    y = 1.01m * signal.SignalPrice;
                }

                series?.Points.Add(new ScatterPoint(closeDate.Minutes, (double)y));
            }
        }

        chart.Series.Add(seriesLong);
        chart.Series.Add(seriesShort);
    }

    /// <summary>
    /// The vertical line of the signal the chart was opened from: the same marker as the open of a
    /// position (Positions.Draw), in the colour of the signal. The Photino chart draws the same
    /// (ChartDataService.AddSignalMarker).
    /// </summary>
    internal static void DrawMarker(PlotModel chart, ChartSignalMarker marker, CandleTime openTime,
        (decimal Top, decimal Above, decimal Below, decimal Bottom) bounds, string group, IReadOnlyList<string> subPanelAxisKeys)
    {
        bool isLong = marker.Side == CryptoTradeSide.Long;
        OxyColor color = ChartStyleOxy.ColorFor(isLong ? "signalLong" : "signalShort", isLong ? OxyColors.Yellow : OxyColors.Red);
        string lineKey = isLong ? "positionOpenLong" : "positionOpenShort";
        LineStyle lineStyle = ChartStyleOxy.LineStyleFor(lineKey, LineStyle.Dot);
        double x = openTime.Minutes;

        void AddPiece(decimal priceFrom, decimal priceTo)
        {
            var series = new LineSeries
            {
                Color = color,
                LineStyle = lineStyle,
                StrokeThickness = ChartStyleOxy.ThicknessFor(lineKey, 2.0),
                Font = Const.OxyFontName,
                YAxisKey = "price",
                Tag = group
            };
            series.Points.Add(new DataPoint(x, (double)priceFrom));
            series.Points.Add(new DataPoint(x, (double)priceTo));
            chart.Series.Add(series);
        }

        AddPiece(bounds.Top, bounds.Above);
        AddPiece(bounds.Bottom, bounds.Below);

        // The same moment through the sub-panels, the full height of each
        foreach (string axisKey in subPanelAxisKeys)
        {
            chart.Annotations.Add(new LineAnnotation
            {
                Type = LineAnnotationType.Vertical,
                X = x,
                Color = color,
                StrokeThickness = 1,
                LineStyle = lineStyle,
                YAxisKey = axisKey,
                Tag = group,
            });
        }
    }


}
