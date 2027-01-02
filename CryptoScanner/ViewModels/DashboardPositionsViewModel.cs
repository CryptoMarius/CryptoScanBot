using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Messages;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Dapper;

using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;

using System.Collections.ObjectModel;
using System.Text;

using Const = CryptoScanner.Chart.ViewModels.Chart.Const;

namespace CryptoScanner.ViewModels;

public partial class DashboardPositionsViewModel : ObservableObject
{
    public class QueryPositionData
    {
        public DateTime? CloseTime { get; set; } = null;
        public string Quote { get; set; } = "";
        //public CryptoOrderStatus Status { get; set; }

        public int Positions { get; set; }
        public decimal Invested { get; set; }
        public decimal Returned { get; set; }
        public decimal Commission { get; set; }
        public decimal TotalProfit { get; set; }

        // The closed positions with status Expired (their maximum duration ran out), part of Positions and TotalProfit
        public int Expired { get; set; }
        public decimal ExpiredProfit { get; set; }

        public decimal MinMin { get; set; }
        public decimal AvgMin { get; set; }
        public decimal MaxMin { get; set; }

        public decimal MinPerc { get; set; }
        public decimal AvgPerc { get; set; }
        public decimal MaxPerc { get; set; }

        // The smallest and largest profit (in money) of a single closed position that day,
        // used as the wicks of the candle in CreateChartProfitsPerDay.
        public decimal MinProfit { get; set; }
        public decimal MaxProfit { get; set; }

        // Formatted properties voor display
        public string InvestedFormatted => Invested.ToString("N2");
        public string ReturnedFormatted => Returned.ToString("N2");
        public string CommissionFormatted => Commission.ToString("N2");
        public string TotalProfitFormatted => TotalProfit.ToString("N2");

        // Average profit per position (simple division)
        public decimal AverageProfit => Positions > 0 ? TotalProfit / Positions : 0m;

        // Decimal-aligned display: the whole part is right-aligned up to the decimal separator,
        // the fraction part (including the separator) is left-aligned after it. This way a plain
        // count (no fraction) lines up with the values on the comma.
        public string PositionsWhole => Positions.ToString("N0");
        public string InvestedWhole => SplitNumber(Invested, "N2").Whole;
        public string InvestedFraction => SplitNumber(Invested, "N2").Fraction;
        public string ReturnedWhole => SplitNumber(Returned, "N2").Whole;
        public string ReturnedFraction => SplitNumber(Returned, "N2").Fraction;
        public string CommissionWhole => SplitNumber(Commission, "N2").Whole;
        public string CommissionFraction => SplitNumber(Commission, "N2").Fraction;
        public string TotalProfitWhole => SplitNumber(TotalProfit, "N2").Whole;
        public string TotalProfitFraction => SplitNumber(TotalProfit, "N2").Fraction;
        public string AverageProfitWhole => SplitNumber(AverageProfit, "N2").Whole;
        public string AverageProfitFraction => SplitNumber(AverageProfit, "N2").Fraction;
        public string ExpiredWhole => Expired.ToString("N0");
        public string ExpiredProfitWhole => SplitNumber(ExpiredProfit, "N2").Whole;
        public string ExpiredProfitFraction => SplitNumber(ExpiredProfit, "N2").Fraction;

        //private double offset = 0.4; // unused, kept as a note of the intended bar offset

        // Splits a formatted number into a whole part and a fraction part (including the separator).
        public static (string Whole, string Fraction) SplitNumber(decimal value, string format)
        {
            string text = value.ToString(format);
            string separator = System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
            int index = text.IndexOf(separator, StringComparison.Ordinal);
            return index < 0 ? (text, "") : (text[..index], text[index..]);
        }
    }

    public class QueryTradeData
    {
        public DateTime TradeTime { get; set; }
        public CryptoOrderSide Side { get; set; }
        public string Quote { get; set; } = "";
        public decimal Value { get; set; }
    }

    /// <summary>
    /// One point of the realized capital line, see <see cref="RealizedCapitalList"/>.
    /// </summary>
    public class RealizedCapitalPoint
    {
        /// <summary>When the position closed (UTC), or the start or end of the line.</summary>
        public DateTime Date { get; set; }

        /// <summary>The symbol of the position; empty for the start and end point.</summary>
        public string Symbol { get; set; } = "";

        /// <summary>The profit of that position.</summary>
        public decimal Profit { get; set; }

        /// <summary>The capital after that position: the start value plus every profit up to and including this one.</summary>
        public decimal Value { get; set; }
    }

    [ObservableProperty]
    private ObservableCollection<string> _quoteOptions = [];

    [ObservableProperty]
    private string _selectedQuote = "";

    [ObservableProperty]
    private CryptoQuoteData? _quoteData;

    [ObservableProperty]
    private QueryPositionData _openData = new();

    [ObservableProperty]
    private QueryPositionData _closedData = new();

    [ObservableProperty]
    private QueryPositionData _totalData = new();

    [ObservableProperty]
    private string _nettoPnlWhole = "0";

    [ObservableProperty]
    private string _nettoPnlFraction = "";

    [ObservableProperty]
    private string _currentValueWhole = "0";

    [ObservableProperty]
    private string _currentValueFraction = "";

    [ObservableProperty]
    private string _virtualProfitWhole = "0";

    [ObservableProperty]
    private string _virtualProfitFraction = "";

    [ObservableProperty]
    private string _virtualProfitPercentageWhole = "0";

    [ObservableProperty]
    private string _virtualProfitPercentageFraction = "";

    [ObservableProperty]
    private string _closedProfitPercentageWhole = "";

    [ObservableProperty]
    private string _closedProfitPercentageFraction = "";

    [ObservableProperty]
    private string _totalProfitPercentageWhole = "";

    [ObservableProperty]
    private string _totalProfitPercentageFraction = "";

    // The sign behind the green/red color of the PnL values (the same groups as in the Photino dashboard):
    // positive gives green, negative red, zero the neutral text color (BarometerColorConverter).
    [ObservableProperty]
    private decimal _nettoPnlSign;

    [ObservableProperty]
    private decimal _virtualProfitSign;

    [ObservableProperty]
    private decimal _closedProfitSign;

    [ObservableProperty]
    private decimal _totalProfitSign;

    // Account level (AccountReturn): the PnL measured against the start capital, the usual "return".
    // ClosedProfitPercentage and TotalProfitPercentage above are the average per trade.
    [ObservableProperty]
    private string _startCapitalWhole = "-";

    [ObservableProperty]
    private string _startCapitalFraction = "";

    [ObservableProperty]
    private string _equityWhole = "-";

    [ObservableProperty]
    private string _equityFraction = "";

    [ObservableProperty]
    private string _closedReturnOnCapitalWhole = "-";

    [ObservableProperty]
    private string _closedReturnOnCapitalFraction = "";

    [ObservableProperty]
    private string _totalReturnOnCapitalWhole = "-";

    [ObservableProperty]
    private string _totalReturnOnCapitalFraction = "";

    [ObservableProperty]
    private string _maxDrawdownWhole = "-";

    [ObservableProperty]
    private string _maxDrawdownFraction = "";

    [ObservableProperty]
    private string _maxDrawdownPercentageWhole = "-";

    [ObservableProperty]
    private string _maxDrawdownPercentageFraction = "";

    [ObservableProperty]
    private string _ulcerIndexWhole = "-";

    [ObservableProperty]
    private string _ulcerIndexFraction = "";

    [ObservableProperty]
    private string _recoveryFactorWhole = "-";

    [ObservableProperty]
    private string _recoveryFactorFraction = "";

    [ObservableProperty]
    private PlotModel? _chartCapitalPerDay;

    [ObservableProperty]
    private PlotModel? _chartPositionsPerDay;

    [ObservableProperty]
    private PlotModel? _chartProfitsPerDay;

    [ObservableProperty]
    private PlotModel? _chartProfitPercentagePerDay;

    [ObservableProperty]
    private PlotModel? _chartInvestedReturnedPerDay;

    [ObservableProperty]
    private PlotModel? _chartDoorlooptijden;

    private List<QueryPositionData> QueryPositionDataList = [];

    // The capital per day, from the AssetSnapshot table. Unlike everything else on this dashboard
    // this is not derived from the positions but read from the balances as they were on that day,
    // so it also contains what is still sitting in open positions.
    //
    // Filled on first use instead of by a field initialiser. An initialiser runs in the constructor,
    // and the jit resolves every type a method mentions before it executes a line of it, so a
    // CryptoScanner.Core without AssetSnapshotDay would make the CONSTRUCTOR of this view model
    // throw a TypeLoadException - and a view model that cannot be built takes the whole tab with it.
    // The Photino side hit exactly that on 30/31-08-2026; see the remarks on
    // DashboardPositionService.GrowthData. RefreshInformationAsync already catches what the refresh
    // itself throws, so keeping the type out of the constructor is all that was missing here.
    private List<AssetSnapshotTools.AssetSnapshotDay>? assetSnapshotDayList;
    private List<AssetSnapshotTools.AssetSnapshotDay> AssetSnapshotDayList
    {
        get => assetSnapshotDayList ??= [];
        set => assetSnapshotDayList = value;
    }

    // The capital as the closed positions built it up: the first day of AssetSnapshotDayList, then
    // one point per position closed since, each one the previous plus the profit of that position,
    // and a last point where AssetSnapshotDayList ends.
    //
    // The snapshots value the open positions at the price of that moment, so with many positions open
    // that line follows the market more than the trading - on Binance Perpetual 24-10-2026 it stood
    // 276 below what the closed positions had made, the virtual loss of the 39 that were still open.
    // This line has only the realized part, so it rises by exactly the bars of "Profits per day". On a
    // day without open positions both are equal (21-10: 100.107,32 against 100.107,33).
    // Empty when the positions could not be read; the chart then leaves this line out.
    private List<RealizedCapitalPoint> RealizedCapitalList = [];

    public DashboardPositionsViewModel()
    {
        RefreshCommand = new AsyncRelayCommand(RefreshInformationAsync);

        InitializeQuoteOptions();

        WeakReferenceMessenger.Default.Register<SymbolsHaveChangedMessage>(this, OnSymbolsHaveChanged);
        WeakReferenceMessenger.Default.Register<ExchangeSwitchedMessage>(this, OnExchangeSwitched);
    }

    public void Dispose()
    {
        WeakReferenceMessenger.Default.Unregister<SymbolsHaveChangedMessage>(this);
        WeakReferenceMessenger.Default.Unregister<ExchangeSwitchedMessage>(this);
    }

    private void OnSymbolsHaveChanged(object recipient, SymbolsHaveChangedMessage message)
    {
        // Refresh quote options after GetSymbolsAsync() or exchange switch
        InitializeQuoteOptions();
    }

    private void OnExchangeSwitched(object recipient, ExchangeSwitchedMessage message)
    {
        // Reinitialize quote options for the new exchange
        InitializeQuoteOptions();

        // Switch to the default quote of the new exchange if it is available
        string? defaultQuote = ExchangeBase.ExchangeOptions.DefaultQuote;
        if (!string.IsNullOrEmpty(defaultQuote) && QuoteOptions.Contains(defaultQuote))
            SelectedQuote = defaultQuote;

        // Clear stale statistics from the previous exchange
        ResetDashboard();
    }

    private void ResetDashboard()
    {
        // Clear position data (a new list, not Clear: a chart may still be drawing from the old one)
        QueryPositionDataList = [];
        OpenData = new QueryPositionData();
        ClosedData = new QueryPositionData();
        TotalData = new QueryPositionData();
        QuoteData = null;

        // Reset summary labels
        NettoPnlWhole = "0";
        NettoPnlFraction = "";
        CurrentValueWhole = "0";
        CurrentValueFraction = "";
        VirtualProfitWhole = "0";
        VirtualProfitFraction = "";
        VirtualProfitPercentageWhole = "0";
        VirtualProfitPercentageFraction = "";
        ClosedProfitPercentageWhole = "";
        ClosedProfitPercentageFraction = "";
        TotalProfitPercentageWhole = "";
        TotalProfitPercentageFraction = "";
        NettoPnlSign = 0;
        VirtualProfitSign = 0;
        ClosedProfitSign = 0;
        TotalProfitSign = 0;
        StartCapitalWhole = "-";
        StartCapitalFraction = "";
        EquityWhole = "-";
        EquityFraction = "";
        ClosedReturnOnCapitalWhole = "-";
        ClosedReturnOnCapitalFraction = "";
        TotalReturnOnCapitalWhole = "-";
        TotalReturnOnCapitalFraction = "";
        MaxDrawdownWhole = "-";
        MaxDrawdownFraction = "";
        MaxDrawdownPercentageWhole = "-";
        MaxDrawdownPercentageFraction = "";
        UlcerIndexWhole = "-";
        UlcerIndexFraction = "";
        RecoveryFactorWhole = "-";
        RecoveryFactorFraction = "";

        // Clear charts
        AssetSnapshotDayList.Clear();
        RealizedCapitalList = [];
        ChartCapitalPerDay = null;
        ChartPositionsPerDay = null;
        ChartProfitsPerDay = null;
        ChartProfitPercentagePerDay = null;
        ChartInvestedReturnedPerDay = null;
        ChartDoorlooptijden = null;
    }

    private void InitializeQuoteOptions()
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
        QuoteOptions = new ObservableCollection<string>(quotes);

        // Keep the selected quote if it is still valid, otherwise fall back to the first option
        if (!quotes.Contains(SelectedQuote))
            SelectedQuote = quotes[0];
    }

    partial void OnSelectedQuoteChanged(string value)
    {
        _ = RefreshInformationAsync();
    }

    public IAsyncRelayCommand RefreshCommand { get; }

    private async Task RefreshInformationAsync()
    {
        if (GlobalData.ApplicationStatus != CryptoApplicationStatus.Running)
            return;

        try
        {
            await Task.Run(() =>
            {
                GetQueryQuoteData();

                if (!GlobalData.Settings.QuoteCoins.TryGetValue(SelectedQuote, out var quoteData))
                    return;

                QuoteData = quoteData;
                GetQueryTradeData();
                // Live snapshots, so without a run id. The value is in
                // AssetSnapshotTools.ReferenceCoin and therefore does not follow the quote above.
                // The last point is the capital of right now, not the snapshot of 00:00 today.
                AssetSnapshotDayList = AssetSnapshotTools.LoadDailyTotalsWithNow(GlobalData.ActiveExchange);
                // The same capital built from the closed positions only, from the same starting point
                // to the same end. In the coin the snapshots are valued in, so the profits of a second
                // quote coin are left out instead of being added to a value in another coin.
                if (AssetSnapshotDayList.Count > 0)
                    RealizedCapitalList = GetQueryRealizedData(AssetSnapshotDayList[0].Date, AssetSnapshotDayList[0].Value,
                        AssetSnapshotDayList[^1].Date, AssetSnapshotTools.ReferenceCoin);
                else
                    RealizedCapitalList = [];
                DoAllCharts();
                DoAdditionalData();
            });
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "Dashboard refresh error");
            GlobalData.AddTextToLogTab(error.ToString());
        }
    }

    private void GetQueryQuoteData()
    {
        StringBuilder builder = new();
        builder.AppendLine("select symbol.quote, count(symbol.quote)");
        builder.AppendLine("from PositionStep");
        builder.AppendLine("inner join position on Position.Id = positionStep.PositionId");
        builder.AppendLine("inner join symbol on Position.symbolid = symbol.id");
        builder.AppendLine("where PositionStep.status in (1, 2)");
        builder.AppendLine("and CAST(position.Invested as REAL) > 0");
        builder.AppendLine("and position.Status in (0,1,2,3,7)");
        builder.AppendLine("group by symbol.quote");
        builder.AppendLine("order by count(symbol.quote) desc");

        using CryptoDatabase databaseThread = new();
        databaseThread.Open();

        foreach (QueryTradeData data in databaseThread.Connection.Query<QueryTradeData>(builder.ToString()))
        {
            if (!QuoteOptions.Contains(data.Quote))
                QuoteOptions.Add(data.Quote);
        }
        if (QuoteOptions.Count == 0)
            QuoteOptions.Add("USDT");
    }

    private void GetQueryTradeData()
    {
        // Query voor positie data
        StringBuilder builder = new();
        builder.AppendLine("select date(position.CloseTime,'localtime') as CloseTime,");
        builder.AppendLine("symbol.quote, count(position.id) as Positions,");
        builder.AppendLine("round(MIN(ROUND((JULIANDAY(position.CloseTime) - JULIANDAY(position.CreateTime)) * 86400 / 3600)), 2) AS MinMin,");
        builder.AppendLine("round(AVG(ROUND((JULIANDAY(position.CloseTime) - JULIANDAY(position.CreateTime)) * 86400 / 3600)), 2) AS AvgMin,");
        builder.AppendLine("round(MAX(ROUND((JULIANDAY(position.CloseTime) - JULIANDAY(position.CreateTime)) * 86400 / 3600)), 2) AS MaxMin,");
        builder.AppendLine("sum(position.Invested) as Invested,");
        builder.AppendLine("sum(position.Returned) as Returned,");
        builder.AppendLine("sum(position.Commission) as Commission,");
        builder.AppendLine("sum(position.Profit) as TotalProfit,");
        // Closed because the maximum duration ran out (status 7 Expired): counted apart as well
        builder.AppendLine("sum(case when position.Status = 7 then 1 else 0 end) as Expired,");
        //builder.AppendLine("sum(case when position.Status = 7 then CAST(position.Profit as REAL) else 0 end) as ExpiredProfit,");
        // "else 0.0" and not "else 0": on a day without an expired position "else 0" makes the sum an INTEGER,
        // on other days it is a REAL. Dapper builds its reader from the type of the first row, so a later row
        // of the other type throws an InvalidCastException and the whole dashboard stayed at zero (11-12-2026).
        builder.AppendLine("sum(case when position.Status = 7 then CAST(position.Profit as REAL) else 0.0 end) as ExpiredProfit,");
        builder.AppendLine("min(position.Percentage) as MinPerc,");
        builder.AppendLine("avg(position.Percentage) as AvgPerc,");
        builder.AppendLine("max(position.Percentage) as MaxPerc,");
        // Profit is stored as TEXT (see the Invested comment above), so min/max need the same CAST.
        builder.AppendLine("min(CAST(position.Profit as REAL)) as MinProfit,");
        builder.AppendLine("max(CAST(position.Profit as REAL)) as MaxProfit");
        builder.AppendLine("from Position");
        builder.AppendLine("inner join symbol on Position.symbolid = symbol.id");
        // The decimals are stored as TEXT, so a plain "Invested > 0" compares strings and '0.0' > '0'
        // holds: a timeout whose entry never filled was counted as a closed position.
        builder.AppendLine("where CAST(position.Invested as REAL) > 0");
        builder.AppendLine("and position.Status in (0,1,2,3,7)");
        builder.AppendLine($"and symbol.quote = '{QuoteData!.Name}'");
        builder.AppendLine("group by date(position.CloseTime,'localtime'), symbol.quote");
        builder.AppendLine("order by date(position.CloseTime,'localtime'), position.Status, symbol.quote");

        using CryptoDatabase databaseThread = new();
        databaseThread.Open();

        // Built aside and swapped in as a whole. Two refreshes can overlap (the timer and a user action,
        // each on its own Task.Run), and clearing the list in place while the other one is drawing a
        // chart from it threw "Collection was modified" (HyperLiquid Perpetual, 25-09-2026 09:31). A
        // foreach that started on the previous list keeps enumerating that list, so nothing breaks.
        List<QueryPositionData> positionDataList = [];
        var openData = new QueryPositionData();
        var closedData = new QueryPositionData();

        foreach (QueryPositionData data in databaseThread.Connection.Query<QueryPositionData>(builder.ToString()))
        {
            if (data.CloseTime.HasValue)
            {
                positionDataList.Add(data);
                closedData.Positions += data.Positions;
                closedData.Invested += data.Invested;
                closedData.Returned += data.Returned;
                closedData.Commission += data.Commission;
                closedData.TotalProfit += data.TotalProfit;
                closedData.Expired += data.Expired;
                closedData.ExpiredProfit += data.ExpiredProfit;
                // etc..
            }
            else
            {
                openData = data; // what remains
                // verschil vanwege meerdere quotes
                //openData.Positions += data.Positions;
                //openData.Invested += data.Invested;
                //openData.Returned += data.Returned;
                //openData.Commission += data.Commission;
            }
        }

        QueryPositionDataList = positionDataList;
        OpenData = openData;
        ClosedData = closedData;
    }

    private void DoAllCharts()
    {
        ChartCapitalPerDay = CreateChartCapitalPerDay();
        ChartPositionsPerDay = CreateChartPositionsPerDay();
        ChartProfitPercentagePerDay = CreateChartProfitPercentagePerDay();
        ChartProfitsPerDay = CreateChartProfitsPerDay();
        ChartInvestedReturnedPerDay = CreateChartInvestedReturnedPerDay();
        ChartDoorlooptijden = CreateChartDoorlooptijden();
    }

    private PlotModel CreateChartCapitalPerDay()
    {
        var model = new PlotModel
        {
            Title = $"Capital per day ({AssetSnapshotTools.ReferenceCoin})",
            TextColor = Const.ChartTextColor,
            Background = Const.ChartSurfaceColor
        };

        model.Axes.Add(new DateTimeAxis
        {
            Position = AxisPosition.Bottom,
            StringFormat = "dd",
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(80, 255, 255, 255),
            MinorGridlineStyle = LineStyle.Dot,
            MinorGridlineColor = OxyColor.FromArgb(40, 255, 255, 255),
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
        });

        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            // Not starting at zero: the interesting part is the movement on top of the start
            // capital, and a scale from zero flattens that into a straight line.
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(80, 255, 255, 255),
            AxislineColor = OxyColors.White,
            TextColor = Const.ChartTextColor,
            AxislineStyle = LineStyle.Solid,
            StringFormat = "N2",
        });

        var series = new LineSeries
        {
            // The balances with the open positions at the price of that moment
            Title = "Incl. open positions",
            Color = OxyColors.DodgerBlue,
            StrokeThickness = 2,
            MarkerType = MarkerType.Circle,
            MarkerSize = 3,
            MarkerFill = OxyColors.DodgerBlue,
            TrackerFormatString = "{0}\n{2:ddd dd-MM-yyyy HH:mm}\n{4:N2}",
        };

        // In local time, like the per day charts and the realized line below. The snapshots are
        // stored in UTC, so this puts a snapshot of 00:00 on the moment it was really taken.
        foreach (AssetSnapshotTools.AssetSnapshotDay day in AssetSnapshotDayList)
            series.Points.Add(new DataPoint(DateTimeAxis.ToDouble(ToLocal(day.Date)), (double)day.Value));

        model.Series.Add(series);

        // The same line with everything the user booked in or out by hand taken out of it, so a
        // deposit does not read as a very good day. Only drawn when there is something to correct -
        // otherwise it lies exactly on top of the line above and only adds a legend entry.
        if (AssetSnapshotDayList.Any(d => d.Adjustment != 0))
        {
            var withoutAdjustments = new LineSeries
            {
                Title = "Without corrections",
                Color = OxyColors.Orange,
                StrokeThickness = 2,
                LineStyle = LineStyle.Dash,
                TrackerFormatString = "{0}\n{2:ddd dd-MM-yyyy HH:mm}\n{4:N2}",
            };

            foreach (AssetSnapshotTools.AssetSnapshotDay day in AssetSnapshotDayList)
                withoutAdjustments.Points.Add(new DataPoint(DateTimeAxis.ToDouble(ToLocal(day.Date)), (double)day.ValueWithoutAdjustments));

            model.Series.Add(withoutAdjustments);
        }

        // The capital as the closed positions built it up (see RealizedCapitalList). Steps, because
        // the balance changes at the moment a position closes and stays put until the next one. Added
        // last so it is drawn on top: this is the line that follows the profit bars.
        if (RealizedCapitalList.Count > 0)
        {
            var realized = new StairStepSeries
            {
                Title = "Realized",
                Color = OxyColors.LimeGreen,
                StrokeThickness = 2,
                ItemsSource = RealizedCapitalList,
                Mapping = item =>
                {
                    var point = (RealizedCapitalPoint)item;
                    return new DataPoint(DateTimeAxis.ToDouble(ToLocal(point.Date)), (double)point.Value);
                },
                // {Symbol} and {Profit} are read from the RealizedCapitalPoint under the cursor
                TrackerFormatString = "{0}\n{2:ddd dd-MM-yyyy HH:mm} {Symbol}\n{Profit:N2} = {4:N2}",
            };
            model.Series.Add(realized);
        }

        if (model.Series.Count > 1)
        {
            model.Legends.Add(new Legend
            {
                LegendPosition = LegendPosition.RightTop
            });
        }

        // The line the run started on, so a glance says whether the capital is above or below it
        if (AssetSnapshotDayList.Count > 0)
        {
            model.Annotations.Add(new LineAnnotation
            {
                Type = LineAnnotationType.Horizontal,
                Y = (double)AssetSnapshotDayList[0].Value,
                Color = OxyColors.White,
                StrokeThickness = 1,
                LineStyle = LineStyle.Dash,
            });
        }

        return model;
    }

    /// <summary>
    /// The snapshots and the positions are stored in UTC; the charts on this dashboard group per local day.
    /// </summary>
    private static DateTime ToLocal(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();

    /// <summary>
    /// The points of <see cref="RealizedCapitalList"/>: <paramref name="startValue"/> on <paramref name="start"/>,
    /// plus the profit of every position of <paramref name="quote"/> that closed after it.
    /// </summary>
    /// <remarks>
    /// A snapshot only stores its day, not the moment it was taken, so a position that closed on the
    /// first day before that moment is counted twice: once in the start value and once here. A series
    /// normally starts when the scanner starts (or right after "Delete all positions"), when nothing
    /// can have closed yet that day.
    /// </remarks>
    private static List<RealizedCapitalPoint> GetQueryRealizedData(DateTime start, decimal startValue, DateTime end, string quote)
    {
        List<RealizedCapitalPoint> points = [new RealizedCapitalPoint { Date = start, Value = startValue }];

        try
        {
            // Same selection as the daily figures in GetQueryTradeData, per position instead of per day
            StringBuilder builder = new();
            builder.AppendLine("select position.CloseTime as Date, symbol.Name as Symbol, position.Profit as Profit");
            builder.AppendLine("from Position");
            builder.AppendLine("inner join symbol on Position.symbolid = symbol.id");
            builder.AppendLine("where CAST(position.Invested as REAL) > 0");
            builder.AppendLine("and position.Status in (0,1,2,3,7)");
            builder.AppendLine("and position.CloseTime is not null");
            builder.AppendLine("and position.CloseTime >= @start");
            builder.AppendLine("and symbol.quote = @quote");
            builder.AppendLine("order by position.CloseTime");

            using CryptoDatabase databaseThread = new();
            databaseThread.Open();

            decimal value = startValue;
            foreach (RealizedCapitalPoint point in databaseThread.Connection.Query<RealizedCapitalPoint>(builder.ToString(), new { start, quote }))
            {
                value += point.Profit;
                point.Value = value;
                points.Add(point);
            }
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "DashboardPositionsViewModel.GetQueryRealizedData");
            return [];
        }

        // Carried on to where the capital line ends (normally right now), so both lines stop together
        if (end > points[^1].Date)
            points.Add(new RealizedCapitalPoint { Date = end, Value = points[^1].Value });

        return points;
    }

    private PlotModel CreateChartPositionsPerDay()
    {
        var model = new PlotModel
        {
            Title = "Positions per day",
            TextColor = Const.ChartTextColor,
            Background = Const.ChartSurfaceColor
        };

        model.Axes.Add(new DateTimeAxis
        {
            Position = AxisPosition.Bottom,
            StringFormat = "dd",
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(80, 255, 255, 255),
            MinorGridlineStyle = LineStyle.Dot,
            MinorGridlineColor = OxyColor.FromArgb(40, 255, 255, 255),
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
        });

        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            //Title = "Count",
            Minimum = 0,
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(80, 255, 255, 255),
            AxislineColor = OxyColors.White,
            TextColor = Const.ChartTextColor,
            AxislineStyle = LineStyle.Solid,
            StringFormat = "N0"
        });

        // OxyPlot 2.x: RectangleBarSeries uses explicit left/right bounds in data-space (OADate days),
        // so each bar is exactly 80% of one day wide regardless of zoom or chart size.
        // LinearBarSeries.BarWidth is in pixels, which made bars appear only 2 pixels wide.
        var series = new RectangleBarSeries
        {
            Title = "number of positions",
            FillColor = OxyColors.Green,
            StrokeColor = OxyColors.DarkGreen,
            StrokeThickness = 1,
            // {0}=series title  {2}=date (X midpoint, OADate double)  {Y1}=bar top value (RectangleBarItem property)
            TrackerFormatString = "{0}\n{2:ddd dd-MM-yyyy}\n{Y1:N0}",
        };

        foreach (QueryPositionData data in QueryPositionDataList)
        {
            double x = DateTimeAxis.ToDouble(data.CloseTime!.Value);
            // Bar runs from x+0.1 to x+0.9 so it stays fully inside this day's axis space.
            series.Items.Add(new RectangleBarItem(x + 0.1, 0, x + 0.9, data.Positions));
        }

        model.Series.Add(series);

        //model.Legends.Add(new Legend
        //{
        //    LegendPosition = LegendPosition.RightTop
        //});

        return model;
    }

    private PlotModel CreateChartProfitsPerDay()
    {
        var model = new PlotModel
        {
            Title = "Profits per day",
            TextColor = Const.ChartTextColor,
            Background = Const.ChartSurfaceColor
        };

        model.Axes.Add(new DateTimeAxis
        {
            Position = AxisPosition.Bottom,
            StringFormat = "dd",
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(80, 255, 255, 255),
            MinorGridlineStyle = LineStyle.Dot,
            MinorGridlineColor = OxyColor.FromArgb(40, 255, 255, 255),
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
        });

        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            //Title = "Value",
            //Minimum = 0,
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = OxyColor.FromArgb(80, 255, 255, 255),
            AxislineColor = OxyColors.White,
            TextColor = Const.ChartTextColor,
            AxislineStyle = LineStyle.Solid,
            StringFormat = QuoteData!.DisplayFormat,
        });

        // One candle per day: the body is open (0) to close (that day's net profit, the same number
        // the old bar showed), colored green/red the same way. The wicks add what the body alone
        // hides: the best and the worst single closed position of that day, so a netto-winning day
        // that still contained a loser (or the other way round) shows it.
        var series = new CandleStickSeries
        {
            Title = "Profit per day",
            IncreasingColor = OxyColors.Green,
            DecreasingColor = OxyColors.Red,
            Color = OxyColors.White,
            // Same text content as the Photino/Blazor popup (Dashboard.razor's chart-bar-wrapper title): day+date, netto, beste+slechtste.
            TrackerFormatString = "{2:ddd dd-MM-yyyy}\nnetto {6:" + QuoteData!.DisplayFormat + "}\nbeste {3:" + QuoteData!.DisplayFormat + "}, slechtste {4:" + QuoteData!.DisplayFormat + "}",
        };

        foreach (QueryPositionData data in QueryPositionDataList)
        {
            double x = DateTimeAxis.ToDouble(data.CloseTime!.Value);
            double open = 0;
            double close = (double)data.TotalProfit;
            // The wick always reaches at least the body (open/close): a day's best or worst position
            // never shrinks the candle, it only ever extends it.
            double high = Math.Max((double)data.MaxProfit, Math.Max(open, close));
            double low = Math.Min((double)data.MinProfit, Math.Min(open, close));
            series.Items.Add(new HighLowItem(x + 0.5, high, low, open, close));
        }

        model.Series.Add(series);

        // Thick horizontal zero line to clearly separate profit from loss.
        model.Annotations.Add(new LineAnnotation
        {
            Type = LineAnnotationType.Horizontal,
            Y = 0,
            Color = OxyColors.White,
            StrokeThickness = 2,
            LineStyle = LineStyle.Solid,
        });

        return model;
    }

    private PlotModel CreateChartProfitPercentagePerDay()
    {
        var model = new PlotModel { Title = "Min, max en gemiddelde winst per dag", TextColor = Const.ChartTextColor, Background = Const.ChartSurfaceColor };

        model.Axes.Add(new DateTimeAxis
        {
            Position = AxisPosition.Bottom,
            StringFormat = "dd",
            MajorGridlineStyle = LineStyle.Solid,
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
        });

        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            Title = "Percentage",
            MajorGridlineStyle = LineStyle.Solid,
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
            StringFormat = "N2"
        });

        var minSeries = new LineSeries { Title = "Min %", Color = OxyColors.Red, MarkerType = MarkerType.Circle, MarkerSize = 3 };
        var avgSeries = new LineSeries { Title = "Avg %", Color = OxyColors.Orange, MarkerType = MarkerType.Circle, MarkerSize = 3 };
        var maxSeries = new LineSeries { Title = "Max %", Color = OxyColors.Green, MarkerType = MarkerType.Circle, MarkerSize = 3 };

        foreach (var data in QueryPositionDataList)
        {
            var dateValue = DateTimeAxis.ToDouble(data.CloseTime!.Value);
            minSeries.Points.Add(new DataPoint(dateValue, (double)data.MinPerc));
            avgSeries.Points.Add(new DataPoint(dateValue, (double)data.AvgPerc));
            maxSeries.Points.Add(new DataPoint(dateValue, (double)data.MaxPerc));
        }

        model.Series.Add(minSeries);
        model.Series.Add(avgSeries);
        model.Series.Add(maxSeries);

        model.Legends.Add(new Legend
        {
            LegendPosition = LegendPosition.RightTop
        });

        return model;
    }

    private PlotModel CreateChartInvestedReturnedPerDay()
    {
        var model = new PlotModel { Title = "Invested and returned per day", TextColor = Const.ChartTextColor, Background = Const.ChartSurfaceColor };

        model.Axes.Add(new DateTimeAxis
        {
            Position = AxisPosition.Bottom,
            StringFormat = "dd-MM",
            MajorGridlineStyle = LineStyle.Solid,
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
        });

        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            Title = QuoteData?.Name ?? "Value",
            MajorGridlineStyle = LineStyle.Solid,
            AxislineColor = OxyColors.Gray,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
        });

        var investedData = GetQueryInvestedData();
        var returnedData = GetQueryReturnedData();

        var investedSeries = new LineSeries { Title = "Invested", Color = OxyColors.Red, MarkerType = MarkerType.Circle, MarkerSize = 3 };
        var returnedSeries = new LineSeries { Title = "Returned", Color = OxyColors.Green, MarkerType = MarkerType.Circle, MarkerSize = 3 };

        // Aggregate invested and returned per day
        var combinedData = new Dictionary<DateTime, (decimal Invested, decimal Returned)>();

        foreach (var data in investedData)
        {
            var day = data.CloseTime!.Value;
            if (!combinedData.ContainsKey(day))
                combinedData[day] = (0, 0);

            var current = combinedData[day];
            combinedData[day] = (current.Invested + data.Invested, current.Returned);
        }

        foreach (var data in returnedData)
        {
            var day = data.CloseTime!.Value;
            if (!combinedData.ContainsKey(day))
                combinedData[day] = (0, 0);

            var current = combinedData[day];
            combinedData[day] = (current.Invested, current.Returned + data.Returned);
        }

        foreach (var kvp in combinedData.OrderBy(x => x.Key))
        {
            var dateValue = DateTimeAxis.ToDouble(kvp.Key.Date);
            investedSeries.Points.Add(new DataPoint(dateValue, (double)kvp.Value.Invested));
            returnedSeries.Points.Add(new DataPoint(dateValue, (double)kvp.Value.Returned));
        }

        model.Series.Add(investedSeries);
        model.Series.Add(returnedSeries);

        model.Legends.Add(new Legend
        {
            LegendPosition = LegendPosition.RightTop
        });

        return model;
    }

    private PlotModel CreateChartDoorlooptijden()
    {
        var model = new PlotModel { Title = "Minimale, maximale en gemiddelde doorlooptijden in uren", TextColor = Const.ChartTextColor, Background = Const.ChartSurfaceColor };

        model.Axes.Add(new DateTimeAxis
        {
            Position = AxisPosition.Bottom,
            StringFormat = "dd-MM",
            MajorGridlineStyle = LineStyle.Solid,
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
        });

        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            Title = "Uren",
            MajorGridlineStyle = LineStyle.Solid,
            AxislineColor = OxyColors.White,
            AxislineStyle = LineStyle.Solid,
            TextColor = Const.ChartTextColor,
            StringFormat = "N1"
        });

        var minSeries = new LineSeries { Title = "Minimal", Color = OxyColors.Green, MarkerType = MarkerType.Circle, MarkerSize = 3 };
        var avgSeries = new LineSeries { Title = "Average", Color = OxyColors.Orange, MarkerType = MarkerType.Circle, MarkerSize = 3 };
        var maxSeries = new LineSeries { Title = "Maximal", Color = OxyColors.Red, MarkerType = MarkerType.Circle, MarkerSize = 3 };

        foreach (var data in QueryPositionDataList)
        {
            var dateValue = DateTimeAxis.ToDouble(data.CloseTime!.Value);
            minSeries.Points.Add(new DataPoint(dateValue, (double)data.MinMin));
            avgSeries.Points.Add(new DataPoint(dateValue, (double)data.AvgMin));
            maxSeries.Points.Add(new DataPoint(dateValue, (double)data.MaxMin));
        }

        model.Series.Add(minSeries);
        model.Series.Add(avgSeries);
        model.Series.Add(maxSeries);

        model.Legends.Add(new Legend
        {
            LegendPosition = LegendPosition.RightTop
        });

        return model;
    }

    private List<QueryPositionData> GetQueryInvestedData()
    {
        StringBuilder builder = new();
        builder.AppendLine("select date(positionStep.CloseTime,'localtime') as CloseTime,");
        builder.AppendLine("symbol.quote, sum(positionStep.QuoteQuantityFilled) as Invested");
        builder.AppendLine("from PositionStep");
        builder.AppendLine("inner join position on Position.Id = positionStep.PositionId");
        builder.AppendLine("inner join symbol on Position.symbolid = symbol.id");
        builder.AppendLine("where PositionStep.status in (1, 2) and PositionStep.Side = 0");
        builder.AppendLine("and CAST(position.Invested as REAL) > 0");
        builder.AppendLine("and position.Status in (1,2,7)");
        builder.AppendLine($"and symbol.quote = '{QuoteData!.Name}'");
        builder.AppendLine("group by date(PositionStep.CloseTime,'localtime'), PositionStep.Status, symbol.quote");
        builder.AppendLine("order by date(PositionStep.CloseTime,'localtime') desc, PositionStep.Status, symbol.quote");

        using CryptoDatabase databaseThread = new();
        databaseThread.Open();

        List<QueryPositionData> list = new();
        foreach (QueryPositionData data in databaseThread.Connection.Query<QueryPositionData>(builder.ToString()))
        {
            if (data.CloseTime.HasValue)
                list.Add(data);
        }
        return list;
    }

    private List<QueryPositionData> GetQueryReturnedData()
    {
        StringBuilder builder = new();
        builder.AppendLine("select date(positionStep.CloseTime,'localtime') as CloseTime,");
        builder.AppendLine("symbol.quote, sum(positionStep.QuoteQuantityFilled) as Returned");
        builder.AppendLine("from PositionStep");
        builder.AppendLine("inner join position on Position.Id = positionStep.PositionId");
        builder.AppendLine("inner join symbol on Position.symbolid = symbol.id");
        builder.AppendLine("where PositionStep.status in (1, 2) and PositionStep.Side = 1");
        builder.AppendLine("and CAST(position.Invested as REAL) > 0");
        builder.AppendLine("and position.Status in (1,2,7)");
        builder.AppendLine($"and symbol.quote = '{QuoteData!.Name}'");
        builder.AppendLine("group by date(PositionStep.CloseTime,'localtime'), PositionStep.Status, symbol.quote");
        builder.AppendLine("order by date(PositionStep.CloseTime,'localtime') desc, PositionStep.Status, symbol.quote");

        using CryptoDatabase databaseThread = new();
        databaseThread.Open();

        List<QueryPositionData> list = new();
        foreach (QueryPositionData data in databaseThread.Connection.Query<QueryPositionData>(builder.ToString()))
        {
            if (data.CloseTime.HasValue)
                list.Add(data);
        }
        return list;
    }

    private void DoAdditionalData()
    {
        string quoteDataDisplayString = QuoteData?.DisplayFormat ?? "N2";

        // Berekeningen voor open posities
        decimal investedInTrades = OpenData.Invested - OpenData.Returned;
        (NettoPnlWhole, NettoPnlFraction) = QueryPositionData.SplitNumber(investedInTrades, quoteDataDisplayString);
        NettoPnlSign = investedInTrades;

        // Huidige waarde van open posities
        decimal currentValue = 0;
        if (GlobalData.ActiveExchange?.Data.PositionList != null)
        {
            foreach (var position in GlobalData.ActiveExchange.Data.PositionList.Values)
            {
                if (position.Symbol.Quote.Equals(QuoteData?.Name))
                    currentValue += position.CurrentValue();
            }
        }

        (CurrentValueWhole, CurrentValueFraction) = QueryPositionData.SplitNumber(currentValue, quoteDataDisplayString);
        (VirtualProfitWhole, VirtualProfitFraction) = QueryPositionData.SplitNumber(currentValue - investedInTrades, quoteDataDisplayString);
        VirtualProfitSign = currentValue - investedInTrades;

        if (investedInTrades > 0)
            (VirtualProfitPercentageWhole, VirtualProfitPercentageFraction) = QueryPositionData.SplitNumber((100 * (currentValue / investedInTrades)) - 100, "N2");
        else
        {
            VirtualProfitPercentageWhole = "0";
            VirtualProfitPercentageFraction = "";
        }

        // Gesloten posities percentage
        if (ClosedData.Invested > 0)
        {
            var (whole, fraction) = QueryPositionData.SplitNumber(100 * (ClosedData.TotalProfit / ClosedData.Invested), "N2");
            ClosedProfitPercentageWhole = whole;
            ClosedProfitPercentageFraction = fraction;
            ClosedProfitSign = ClosedData.TotalProfit;
        }
        else
        {
            ClosedProfitPercentageWhole = "";
            ClosedProfitPercentageFraction = "";
            ClosedProfitSign = 0;
        }

        // Totaal (openstaand + gesloten samengeteld).
        // For the profit we use the realized profit of the closed positions plus the
        // virtual (unrealized) profit of the still-open positions (currentValue - investedInTrades).
        // The DB field position.Profit of an open position is not a realistic realized return,
        // so summing it would heavily overstate the total profit.
        decimal openVirtualProfit = currentValue - investedInTrades;
        var totalData = new QueryPositionData
        {
            Positions = OpenData.Positions + ClosedData.Positions,
            Invested = OpenData.Invested + ClosedData.Invested,
            Returned = OpenData.Returned + ClosedData.Returned,
            Commission = OpenData.Commission + ClosedData.Commission,
            TotalProfit = ClosedData.TotalProfit + openVirtualProfit,
        };
        TotalData = totalData;

        // Totaal percentage
        if (totalData.Invested > 0)
        {
            var (whole, fraction) = QueryPositionData.SplitNumber(100 * (totalData.TotalProfit / totalData.Invested), "N2");
            TotalProfitPercentageWhole = whole;
            TotalProfitPercentageFraction = fraction;
            TotalProfitSign = totalData.TotalProfit;
        }
        else
        {
            TotalProfitPercentageWhole = "";
            TotalProfitPercentageFraction = "";
            TotalProfitSign = 0;
        }

        // Against the start capital of the account, the usual way to show a return
        decimal? startCapital = QuoteData == null ? null : AccountReturn.LoadStartCapital(GlobalData.ActiveExchange, QuoteData.Name);
        if (startCapital > 0)
        {
            decimal capital = startCapital.Value;
            (StartCapitalWhole, StartCapitalFraction) = QueryPositionData.SplitNumber(capital, quoteDataDisplayString);
            (EquityWhole, EquityFraction) = QueryPositionData.SplitNumber(capital + totalData.TotalProfit, quoteDataDisplayString);
            (ClosedReturnOnCapitalWhole, ClosedReturnOnCapitalFraction) = QueryPositionData.SplitNumber(100 * ClosedData.TotalProfit / capital, "N2");
            (TotalReturnOnCapitalWhole, TotalReturnOnCapitalFraction) = QueryPositionData.SplitNumber(100 * totalData.TotalProfit / capital, "N2");
            var (drawdown, drawdownPercentage, ulcerIndex) = AccountReturn.LoadMaxDrawdown(capital, QuoteData!.Name, openVirtualProfit);
            (MaxDrawdownWhole, MaxDrawdownFraction) = QueryPositionData.SplitNumber(drawdown, quoteDataDisplayString);
            (MaxDrawdownPercentageWhole, MaxDrawdownPercentageFraction) = QueryPositionData.SplitNumber(drawdownPercentage, "N2");
            (UlcerIndexWhole, UlcerIndexFraction) = QueryPositionData.SplitNumber(ulcerIndex, "N2");
            decimal? recoveryFactor = AccountReturn.RecoveryFactor(totalData.TotalProfit, drawdown);
            if (recoveryFactor.HasValue)
                (RecoveryFactorWhole, RecoveryFactorFraction) = QueryPositionData.SplitNumber(recoveryFactor.Value, "N2");
            else
            {
                RecoveryFactorWhole = "-";
                RecoveryFactorFraction = "";
            }
        }
        else
        {
            StartCapitalWhole = "-";
            StartCapitalFraction = "";
            EquityWhole = "-";
            EquityFraction = "";
            ClosedReturnOnCapitalWhole = "-";
            ClosedReturnOnCapitalFraction = "";
            TotalReturnOnCapitalWhole = "-";
            TotalReturnOnCapitalFraction = "";
            MaxDrawdownWhole = "-";
            MaxDrawdownFraction = "";
            MaxDrawdownPercentageWhole = "-";
            MaxDrawdownPercentageFraction = "";
            UlcerIndexWhole = "-";
            UlcerIndexFraction = "";
            RecoveryFactorWhole = "-";
            RecoveryFactorFraction = "";
        }

        // Trigger property changed voor formatted values
        OnPropertyChanged(nameof(OpenData));
        OnPropertyChanged(nameof(ClosedData));
        OnPropertyChanged(nameof(TotalData));
    }
}
