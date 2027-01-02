using CommunityToolkit.Mvvm.ComponentModel;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;

using Dapper;

using System.Collections.ObjectModel;

namespace CryptoScanner.Emulator.ViewModels;

/// <summary>
/// One signal row in the run-signals grid, with the position it produced (if any) joined in so the
/// operator can correlate "signal fired here → position created there → this was the result". The
/// position columns are null when the signal never became a position (filtered out / invalid).
/// </summary>
public class SignalRow
{
    public DateTime SignalTime { get; set; }      // Signal.OpenDate (candle that triggered it)
    public DateTime SignalCloseTime { get; set; } // Signal.CloseDate, the chart derives the signal candle from it
    public string? Symbol { get; set; }
    public string? Interval { get; set; }
    // The interval the chart opens on: the zone interval of the signal when it has one (fvgladder)
    public string? ChartInterval { get; set; }
    public int Side { get; set; }
    public string? Strategy { get; set; }
    public decimal SignalPrice { get; set; }
    public decimal? SlPercentage { get; set; }
    public int IsInvalid { get; set; }
    public string? EventText { get; set; }

    // Correlated position (LEFT JOIN on symbol + SignalEventTime). Null when no position followed.
    public int? PositionId { get; set; }
    public DateTime? PositionCreateTime { get; set; }
    public int? PositionStatus { get; set; }
    public decimal? Profit { get; set; }
    public decimal? Percentage { get; set; }

    public string QuoteDisplayFormat { get; set; } = "N8";

    public string SignalLocal => DateTime.SpecifyKind(SignalTime, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string SideText => ((CryptoTradeSide)Side).ToString();
    public string StrategyText => Strategy ?? "?";
    public string SignalPriceText => SignalPrice.ToString(QuoteDisplayFormat);
    public string SlPercentageText => SlPercentage.HasValue ? SlPercentage.Value.ToString("N2") : "—";
    public string ValidText => IsInvalid != 0 ? "invalid" : "ok";

    public string PositionText => PositionId.HasValue ? $"#{PositionId.Value}" : "—";
    public string PositionCreatedLocal => PositionCreateTime.HasValue
        ? DateTime.SpecifyKind(PositionCreateTime.Value, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : "—";
    public string PositionStatusText => PositionStatus.HasValue ? ((CryptoPositionStatus)PositionStatus.Value).ToString() : "—";
    public string ProfitText => Profit.HasValue ? Profit.Value.ToString(QuoteDisplayFormat) : "—";
    public string PercentageText => Percentage.HasValue ? Percentage.Value.ToString("N2") : "—";
}


/// <summary>
/// Backs <c>RunSignalsWindow</c>. Lists every signal of one run and LEFT JOINs the position it
/// produced (matched on symbol + the triggering candle's close time = Position.SignalEventTime), so
/// the operator can see the moment a signal was made, whether/when it became a position, and the
/// realised result — to correlate against the chart.
/// </summary>
public partial class RunSignalsViewModel : ObservableObject
{
    [ObservableProperty]
    private string _header = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private ObservableCollection<SignalRow> _signals = [];

    /// <summary>The run these signals belong to — passed to the chart so it shows only this run's data.</summary>
    public int RunId { get; }


    public RunSignalsViewModel(RunRow run)
    {
        RunId = run.Id;
        // Local time like the Started column of the results grid (StartedAt is stored in UTC), since 31-10-2026
        //Header = $"Signals for run #{run.Id}  ({run.Label}, started {run.StartedAt:yyyy-MM-dd HH:mm})";
        Header = $"Signals for run #{run.Id}  ({run.Description}, started {run.StartedLocal})";
        //Load(run.Id);
        Load(run.Id, run.SignalCount);
    }


    // signalCount: the number of signals stored on the run row, to tell a run without signals from one
    // whose signals were cleared (31-10-2026).
    private void Load(int runId, int signalCount)
    {
        try
        {
            using var database = new CryptoDatabase();
            database.Open();

            var rows = database.Connection.Query<SignalRow>(
                "SELECT s.OpenDate as SignalTime, s.CloseDate as SignalCloseTime, sym.Name as Symbol, i.Name as Interval, coalesce(zi.Name, i.Name) as ChartInterval, " +
                "       s.Side, s.Strategy, s.SignalPrice, s.SlPercentage, s.IsInvalid, s.EventText, " +
                "       p.Id as PositionId, p.CreateTime as PositionCreateTime, p.Status as PositionStatus, " +
                //"       p.Profit, p.Percentage " +
                // Only a closed position has a result: an open one stores its cash flow so far (an open
                // short read about 200%, an open long about 0%), and an entry that never filled has no
                // percentage on the 100 = break-even scale (23-11-2026, same rule as the Positions window)
                "       case when p.CloseTime is null then null else p.Profit end as Profit, " +
                "       case when p.CloseTime is null or CAST(p.Invested as REAL) <= 0 then null else p.Percentage end as Percentage " +
                "FROM Signal s " +
                "inner JOIN Symbol sym ON sym.Id = s.SymbolId " +
                "inner JOIN Interval i ON i.Id = s.IntervalId " +
                "left JOIN Interval zi ON zi.Id = s.ZoneIntervalId " +
                "left JOIN position p ON p.SignalId = s.Id " +
                //"LEFT JOIN Position p ON p.SignalEventTime = s.CloseDate and P.IntervalId=s.IntervalId " +
                //"       AND p.SymbolId = s.SymbolId AND p.EmulatorRunId = s.EmulatorRunId " +
                "WHERE s.EmulatorRunId = @runId " +
                "ORDER BY s.OpenDate",
                new { runId });

            // Attach the quote currency's display format per row so prices/profit show the quote's decimals.
            var exchange = GlobalData.ActiveExchange;
            foreach (var row in rows)
            {
                if (exchange != null && row.Symbol != null
                    && exchange.TryGetSymbolByPair(row.Symbol, out var symbol) && symbol.QuoteData != null)
                {
                    row.QuoteDisplayFormat = symbol.QuoteData.DisplayFormat;
                }
                Signals.Add(row);
            }

            int withPosition = 0;
            foreach (var r in Signals)
                if (r.PositionId.HasValue)
                    withPosition++;

            //Status = Signals.Count == 0
            //    ? "This run produced no signals."
            //    : $"{Signals.Count} signal(s), {withPosition} became a position.";
            // The Signal table only holds the signals of the latest run: it is emptied at the start of
            // every run (EmulatorDb.PurgeBeforeRun), on purpose, to keep the database the size of one
            // run. An older run with a SignalCount did have signals; they are no longer stored.
            if (Signals.Count > 0)
                Status = $"{Signals.Count} signal(s), {withPosition} became a position.";
            else if (signalCount > 0)
                Status = $"This run had {signalCount} signal(s), but they are no longer stored: the signals of a run are cleared when a later run starts. Only the latest run keeps its signals.";
            else
                Status = "This run produced no signals.";
        }
        catch (Exception ex)
        {
            Status = $"Failed to load signals: {ex.Message}";
        }
    }
}
