using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Dapper;

using System.Text;

namespace CryptoScanner.UI.Services;

public class DashboardPositionService
{
    public PositionStats OpenData { get; private set; } = new();
    public PositionStats ClosedData { get; private set; } = new();
    public PositionStats TotalData { get; private set; } = new();

    public string NettoPnl { get; private set; } = "0";
    public string CurrentValue { get; private set; } = "0";
    public string VirtualProfit { get; private set; } = "0";
    public string VirtualProfitPercentage { get; private set; } = "0";
    public string ClosedProfitPercentage { get; private set; } = "";
    public string TotalProfitPercentage { get; private set; } = "";

    public string NettoPnlClass { get; private set; } = "";
    public string VirtualProfitClass { get; private set; } = "";
    public string ClosedProfitClass { get; private set; } = "";
    public string ExpiredProfitClass => ColorClassForValue(ClosedData.ExpiredProfit);
    public string TotalProfitClass { get; private set; } = "";

    // Account level (AccountReturn): the PnL measured against the start capital, the usual "return".
    // ClosedProfitPercentage and TotalProfitPercentage above are the average per trade.
    public string StartCapital { get; private set; } = "-";
    public string Equity { get; private set; } = "-";
    public string ClosedReturnOnCapital { get; private set; } = "-";
    public string TotalReturnOnCapital { get; private set; } = "-";
    public string MaxDrawdown { get; private set; } = "-";
    public string MaxDrawdownPercentage { get; private set; } = "-";
    public string UlcerIndex { get; private set; } = "-";
    public string RecoveryFactor { get; private set; } = "-";

    public List<DailyPositionData> DailyData { get; private set; } = [];

    /// <summary>
    /// The capital per day, from the AssetSnapshot table. Unlike everything else on this dashboard
    /// this is not derived from the positions but read from the balances as they were on that day,
    /// so it also contains what is still sitting in open positions.
    /// </summary>
    /// <remarks>
    /// Deliberately filled on first use instead of by a field initialiser. An initialiser runs in
    /// the constructor, and the jit resolves every type a method mentions before it executes a line
    /// of it - so a CryptoScanner.Core without AssetSnapshotDay makes the CONSTRUCTOR throw a
    /// TypeLoadException. Dependency injection then never builds this service, the Dashboard
    /// component never comes into being, and the renderer is left with a half-built subtree: every
    /// StateHasChanged() after that throws in RenderTreeDiffBuilder. On HyperLiquid Perpetual in the
    /// night of 30/31-08-2026 that was 2811 exceptions in nine hours, roughly one every twelve
    /// seconds, while the scanner itself kept running and the ErrorBoundary in MainLayout never saw
    /// any of it - it catches what a child component throws, not a renderer that is already broken.
    /// Keeping the type out of the constructor moves that failure into <see cref="LoadGrowthData"/>,
    /// where the caller can catch it.
    /// </remarks>
    public List<AssetSnapshotTools.AssetSnapshotDay> GrowthData => growthData ??= [];
    private List<AssetSnapshotTools.AssetSnapshotDay>? growthData;

    /// <summary>Set once the snapshots could not be read, so the log gets one line and not one per refresh.</summary>
    private bool growthDataFailed;

    /// <summary>
    /// The capital as the closed positions built it up: the first day of <see cref="GrowthData"/>,
    /// then one point per position closed since, each one the previous plus the profit of that
    /// position, and a last point where <see cref="GrowthData"/> ends.
    /// <para>
    /// The snapshots value the open positions at the price of that moment, so with many positions
    /// open the line of <see cref="GrowthData"/> follows the market more than the trading - on
    /// Binance Perpetual 24-10-2026 it stood 276 below what the closed positions had made, the
    /// virtual loss of the 39 that were still open. This line has only the realized part, so it rises
    /// by exactly the bars of "Profits per day". On a day without open positions both are equal (21-10:
    /// 100.107,32 against 100.107,33).
    /// </para>
    /// Empty when the positions could not be read; the chart then leaves this line out.
    /// </summary>
    public List<RealizedCapitalPoint> RealizedData { get; private set; } = [];


    public List<string> QuoteOptions { get; private set; } = ["USDT"];

    public event Action? DataChanged;

    public void RefreshQuoteOptions()
    {
        List<string> quotes = [];
        foreach (CryptoQuoteData cryptoQuoteData in GlobalData.Settings.QuoteCoins.Values)
        {
            if (cryptoQuoteData.FetchCandles && cryptoQuoteData.SymbolList.Count > 0)
                quotes.Add(cryptoQuoteData.Name);
        }
        if (quotes.Count == 0)
            quotes.Add("USDT");
        QuoteOptions = quotes;
    }

    public void Refresh(string quote)
    {
        if (GlobalData.ApplicationStatus != CryptoApplicationStatus.Running)
            return;

        if (!GlobalData.Settings.QuoteCoins.TryGetValue(quote, out var quoteData))
            return;

        string displayFormat = quoteData.DisplayFormat ?? "N2";

        QueryPositionData(quote, out var openData, out var closedData, out var dailyData);

        OpenData = openData;
        ClosedData = closedData;
        DailyData = dailyData;

        // Live snapshots, so without a run id. The value is in AssetSnapshotTools.ReferenceCoin and
        // therefore does not follow the quote selector above.
        //
        // The try/catch sits HERE and not inside LoadGrowthData on purpose: a type the jit cannot
        // resolve throws at the CALL, before the body of that method runs, so a catch inside it
        // would never fire. Everything else on this dashboard comes from the positions and is
        // unaffected, so a snapshot table that cannot be read costs the growth chart and nothing
        // more.
        try
        {
            LoadGrowthData();
        }
        catch (Exception error)
        {
            if (!growthDataFailed)
            {
                growthDataFailed = true;
                ScannerLog.Logger.Error(error, "DashboardPositionService.LoadGrowthData");
                // Not "stays empty": a load that fails after an earlier one succeeded leaves the
                // previous day list standing, and only the very first failure gives an empty chart.
                GlobalData.AddTextToLogTab("Dashboard: the capital per day could not be read, the growth chart is not updated");
            }
        }

        decimal investedInTrades = openData.Invested - openData.Returned;
        NettoPnl = investedInTrades.ToString(displayFormat);
        NettoPnlClass = ColorClassForValue(investedInTrades);

        decimal currentValue = 0;
        if (GlobalData.ActiveExchange?.Data.PositionList != null)
        {
            foreach (var position in GlobalData.ActiveExchange.Data.PositionList.Values)
            {
                if (position.Symbol.Quote.Equals(quoteData.Name))
                    currentValue += position.CurrentValue();
            }
        }
        CurrentValue = currentValue.ToString(displayFormat);

        decimal virtualProfit = currentValue - investedInTrades;
        VirtualProfit = virtualProfit.ToString(displayFormat);
        VirtualProfitClass = ColorClassForValue(virtualProfit);

        if (investedInTrades > 0)
            VirtualProfitPercentage = ((100 * (currentValue / investedInTrades)) - 100).ToString("N2") + "%";
        else
            VirtualProfitPercentage = "0";

        if (closedData.Invested > 0)
        {
            decimal closedPct = 100 * (closedData.TotalProfit / closedData.Invested);
            ClosedProfitPercentage = closedPct.ToString("N2") + "%";
            ClosedProfitClass = ColorClassForValue(closedPct);
        }
        else
        {
            ClosedProfitPercentage = "";
            ClosedProfitClass = "";
        }

        decimal openVirtualProfit = currentValue - investedInTrades;
        var totalData = new PositionStats
        {
            Positions = openData.Positions + closedData.Positions,
            Invested = openData.Invested + closedData.Invested,
            Returned = openData.Returned + closedData.Returned,
            Commission = openData.Commission + closedData.Commission,
            TotalProfit = closedData.TotalProfit + openVirtualProfit,
        };
        TotalData = totalData;

        if (totalData.Invested > 0)
        {
            decimal totalPct = 100 * (totalData.TotalProfit / totalData.Invested);
            TotalProfitPercentage = totalPct.ToString("N2") + "%";
            TotalProfitClass = ColorClassForValue(totalPct);
        }
        else
        {
            TotalProfitPercentage = "";
            TotalProfitClass = "";
        }

        // Against the start capital of the account, the usual way to show a return
        decimal? startCapital = AccountReturn.LoadStartCapital(GlobalData.ActiveExchange, quote);
        if (startCapital > 0)
        {
            decimal capital = startCapital.Value;
            StartCapital = capital.ToString(displayFormat);
            Equity = (capital + totalData.TotalProfit).ToString(displayFormat);
            ClosedReturnOnCapital = (100 * closedData.TotalProfit / capital).ToString("N2") + "%";
            TotalReturnOnCapital = (100 * totalData.TotalProfit / capital).ToString("N2") + "%";
            var (drawdown, drawdownPercentage, ulcerIndex) = AccountReturn.LoadMaxDrawdown(capital, quote, openVirtualProfit);
            MaxDrawdown = drawdown.ToString(displayFormat);
            MaxDrawdownPercentage = drawdownPercentage.ToString("N2") + "%";
            UlcerIndex = ulcerIndex.ToString("N2");
            decimal? recoveryFactor = AccountReturn.RecoveryFactor(totalData.TotalProfit, drawdown);
            RecoveryFactor = recoveryFactor.HasValue ? recoveryFactor.Value.ToString("N2") : "-";
        }
        else
        {
            StartCapital = "-";
            Equity = "-";
            ClosedReturnOnCapital = "-";
            TotalReturnOnCapital = "-";
            MaxDrawdown = "-";
            MaxDrawdownPercentage = "-";
            UlcerIndex = "-";
            RecoveryFactor = "-";
        }

        DataChanged?.Invoke();
    }

    /// <summary>
    /// Read the capital per day into <see cref="GrowthData"/>.
    /// </summary>
    /// <remarks>
    /// A method of its own so that AssetSnapshotDay is mentioned nowhere in <see cref="Refresh"/>.
    /// The jit resolves the type when this method is first called, which makes the failure land at
    /// the call site - inside the try/catch there - instead of taking Refresh down with it.
    /// </remarks>
    private void LoadGrowthData()
    {
        // The last point is the capital of right now, not the snapshot of 00:00 today.
        growthData = AssetSnapshotTools.LoadDailyTotalsWithNow(GlobalData.ActiveExchange);

        // The same capital built from the closed positions only, from the same starting point to the
        // same end. In the coin the snapshots are valued in, so the profits of a second quote coin
        // are left out instead of being added to a value in another coin.
        if (growthData.Count > 0)
            RealizedData = QueryRealizedData(growthData[0].Date, growthData[0].Value, growthData[^1].Date, AssetSnapshotTools.ReferenceCoin);
        else
            RealizedData = [];
    }

    /// <summary>
    /// The points of <see cref="RealizedData"/>: <paramref name="startValue"/> on <paramref name="start"/>,
    /// plus the profit of every position of <paramref name="quote"/> that closed after it.
    /// </summary>
    /// <remarks>
    /// A snapshot only stores its day, not the moment it was taken, so a position that closed on the
    /// first day before that moment is counted twice: once in the start value and once here. A series
    /// normally starts when the scanner starts (or right after "Delete all positions"), when nothing
    /// can have closed yet that day.
    /// </remarks>
    private static List<RealizedCapitalPoint> QueryRealizedData(DateTime start, decimal startValue, DateTime end, string quote)
    {
        List<RealizedCapitalPoint> points = [new RealizedCapitalPoint { Date = start, Value = startValue }];

        try
        {
            // Same selection as the daily figures in QueryPositionData, per position instead of per day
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

            using CryptoDatabase database = new();
            database.Open();

            decimal value = startValue;
            foreach (var point in database.Connection.Query<RealizedCapitalPoint>(builder.ToString(), new { start, quote }))
            {
                value += point.Profit;
                point.Value = value;
                points.Add(point);
            }
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "DashboardPositionService.QueryRealizedData");
            return [];
        }

        // Carried on to where the capital line ends (normally right now), so both lines stop together
        if (end > points[^1].Date)
            points.Add(new RealizedCapitalPoint { Date = end, Value = points[^1].Value });

        return points;
    }

    private static void QueryPositionData(string quote, out PositionStats openData, out PositionStats closedData, out List<DailyPositionData> dailyData)
    {
        openData = new PositionStats();
        closedData = new PositionStats();
        dailyData = [];

        try
        {
            StringBuilder builder = new();
            builder.AppendLine("select date(position.CloseTime,'localtime') as CloseTime,");
            builder.AppendLine("symbol.quote, count(position.id) as Positions,");
            // Duration (hours) and profit percentage per day, needed for the duration and
            // percentage charts the Avalonia dashboard shows.
            builder.AppendLine("round(MIN(ROUND((JULIANDAY(position.CloseTime) - JULIANDAY(position.CreateTime)) * 86400 / 3600)), 2) AS MinDuration,");
            builder.AppendLine("round(AVG(ROUND((JULIANDAY(position.CloseTime) - JULIANDAY(position.CreateTime)) * 86400 / 3600)), 2) AS AvgDuration,");
            builder.AppendLine("round(MAX(ROUND((JULIANDAY(position.CloseTime) - JULIANDAY(position.CreateTime)) * 86400 / 3600)), 2) AS MaxDuration,");
            builder.AppendLine("min(position.Percentage) as MinPercentage,");
            builder.AppendLine("avg(position.Percentage) as AvgPercentage,");
            builder.AppendLine("max(position.Percentage) as MaxPercentage,");
            // Profit is stored as TEXT (see the Invested comment above), so min/max need the same CAST.
            builder.AppendLine("min(CAST(position.Profit as REAL)) as MinProfit,");
            builder.AppendLine("max(CAST(position.Profit as REAL)) as MaxProfit,");
            builder.AppendLine("sum(position.Invested) as Invested,");
            builder.AppendLine("sum(position.Returned) as Returned,");
            builder.AppendLine("sum(position.Commission) as Commission,");
            // Closed because the maximum duration ran out (status 7 Expired): counted apart as well
            builder.AppendLine("sum(case when position.Status = 7 then 1 else 0 end) as Expired,");
            //builder.AppendLine("sum(case when position.Status = 7 then CAST(position.Profit as REAL) else 0 end) as ExpiredProfit,");
            // "else 0.0" and not "else 0": on a day without an expired position "else 0" makes the sum an INTEGER,
            // on other days it is a REAL. Dapper builds its reader from the type of the first row, so a later row
            // of the other type throws an InvalidCastException and the whole dashboard stayed at zero (11-12-2026).
            builder.AppendLine("sum(case when position.Status = 7 then CAST(position.Profit as REAL) else 0.0 end) as ExpiredProfit,");
            builder.AppendLine("sum(position.Profit) as TotalProfit");
            builder.AppendLine("from Position");
            builder.AppendLine("inner join symbol on Position.symbolid = symbol.id");
            // The decimals are stored as TEXT, so a plain "Invested > 0" compares strings and '0.0' > '0'
            // holds: a timeout whose entry never filled was counted as a closed position.
            builder.AppendLine("where CAST(position.Invested as REAL) > 0");
            builder.AppendLine("and position.Status in (0,1,2,3,7)");
            builder.AppendLine($"and symbol.quote = @quote");
            builder.AppendLine("group by date(position.CloseTime,'localtime'), symbol.quote");
            builder.AppendLine("order by date(position.CloseTime,'localtime'), position.Status, symbol.quote");

            using CryptoDatabase database = new();
            database.Open();

            foreach (var row in database.Connection.Query<QueryRow>(builder.ToString(), new { quote }))
            {
                if (row.CloseTime.HasValue)
                {
                    dailyData.Add(new DailyPositionData
                    {
                        Date = row.CloseTime.Value,
                        Positions = row.Positions,
                        TotalProfit = row.TotalProfit,
                        Invested = row.Invested,
                        Returned = row.Returned,
                        MinPercentage = row.MinPercentage,
                        AvgPercentage = row.AvgPercentage,
                        MaxPercentage = row.MaxPercentage,
                        MinProfit = row.MinProfit,
                        MaxProfit = row.MaxProfit,
                        MinDuration = row.MinDuration,
                        AvgDuration = row.AvgDuration,
                        MaxDuration = row.MaxDuration,
                    });
                    closedData.Positions += row.Positions;
                    closedData.Invested += row.Invested;
                    closedData.Returned += row.Returned;
                    closedData.Commission += row.Commission;
                    closedData.TotalProfit += row.TotalProfit;
                    closedData.Expired += row.Expired;
                    closedData.ExpiredProfit += row.ExpiredProfit;
                }
                else
                {
                    openData.Positions = row.Positions;
                    openData.Invested = row.Invested;
                    openData.Returned = row.Returned;
                    openData.Commission = row.Commission;
                }
            }
        }
        catch
        {
        }
    }

    private static string ColorClassForValue(decimal value)
    {
        if (value > 0) return "text-green";
        if (value < 0) return "text-red";
        return "";
    }

    private class QueryRow
    {
        public DateTime? CloseTime { get; set; }
        public string Quote { get; set; } = "";
        public int Positions { get; set; }
        public decimal Invested { get; set; }
        public decimal Returned { get; set; }
        public decimal Commission { get; set; }
        public decimal TotalProfit { get; set; }
        public int Expired { get; set; }
        public decimal ExpiredProfit { get; set; }
        public decimal MinPercentage { get; set; }
        public decimal AvgPercentage { get; set; }
        public decimal MaxPercentage { get; set; }
        public decimal MinProfit { get; set; }
        public decimal MaxProfit { get; set; }
        public double MinDuration { get; set; }
        public double AvgDuration { get; set; }
        public double MaxDuration { get; set; }
    }
}

public class PositionStats
{
    public int Positions { get; set; }
    public decimal Invested { get; set; }
    public decimal Returned { get; set; }
    public decimal Commission { get; set; }
    public decimal TotalProfit { get; set; }

    // The closed positions with status Expired (their maximum duration ran out), part of Positions and TotalProfit
    public int Expired { get; set; }
    public decimal ExpiredProfit { get; set; }

    public decimal AverageProfit => Positions > 0 ? TotalProfit / Positions : 0m;

    public string Format(decimal value, string format = "N2") => value.ToString(format);
}

public class DailyPositionData
{
    public DateTime Date { get; set; }
    public int Positions { get; set; }
    public decimal TotalProfit { get; set; }
    public decimal Invested { get; set; }
    public decimal Returned { get; set; }
    public decimal MinPercentage { get; set; }
    public decimal AvgPercentage { get; set; }
    public decimal MaxPercentage { get; set; }

    // The smallest and largest profit (in money) of a single closed position that day,
    // used as the wicks of the candle the dashboard draws for this day.
    public decimal MinProfit { get; set; }
    public decimal MaxProfit { get; set; }
    public double MinDuration { get; set; }
    public double AvgDuration { get; set; }
    public double MaxDuration { get; set; }
}

/// <summary>
/// One point of the realized capital line, see <see cref="DashboardPositionService.RealizedData"/>.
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
