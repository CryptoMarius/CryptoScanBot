using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Model;

/// <summary>
/// Bookkeeping record for one emulator (backtest) run. Persisted in the EmulatorRun table of
/// the emulator's CryptoScanBot.db (the live DB has the same schema but the table stays empty).
/// Signal.EmulatorRunId and Position.EmulatorRunId reference this row so a run's signals and
/// positions can always be traced back to the exact configuration that produced them.
/// </summary>
[Table("EmulatorRun")]
public class CryptoEmulatorRun
{
    [Key]
    public int Id { get; set; }

    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    // Free-form label copied from the run config at run start, so the Results grid can show it as a
    // column without deserializing ConfigJson per row (that per-row parse was the grid's slow part).
    public string Label { get; set; } = "";

    // The replay window of the run (copied from the run config). Stored on the run itself so the
    // Results grid can show the period — its LENGTH matters when comparing runs.
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }

    // Snapshot of the run configuration (symbols, period, active strategies, settings).
    // Stored as JSON so the schema does not need to evolve every time a knob is added.
    public string ConfigJson { get; set; } = "";

    // Full snapshot of the scanner's settings.json (GlobalData.Settings) at run start, so the
    // exact configuration that produced a run can be inspected and the "best" one restored later.
    // Nullable for rows written before this column existed.
    public string? SettingsJson { get; set; }

    // Build identification (git short SHA, optional).
    // Note 31-10-2026: not taken from the build. The emulator runs "git rev-parse --short HEAD" in the
    // current directory of its process when the run STARTS (null when that is not inside a git working
    // copy, as in a copied bin folder), so it names the commit checked out at that moment: changes
    // that were not committed, and commits made after the build, are not visible in it, and it can
    // name a code state that never ran. BuildStamp is the field that says which binary ran.
    // Note 11-12-2026: now taken from the build after all - the "GitCommit" assembly metadata that
    // Directory.Build.props stamps into every assembly ("972a0555", "-dirty" when the build had
    // uncommitted changes). The git call is only the fallback for a build without that stamp.
    public string? GitSha { get; set; }

    // When the binary that ran this was built, as the write time of its own assembly file.
    // <para>
    // The git SHA answers this question only when the emulator runs from a working copy AND the
    // change was committed - on this machine it is filled for 65 of 1473 runs and for none of the
    // MAC ones. A stamp compiled into a source file would answer it always, but it would change a
    // tracked file on every build. The file date of the executable costs nothing, changes by
    // itself with every build, and is enough to tell "was this run made before or after that
    // repair" - which is the question that actually gets asked.
    // </para>
    public DateTime? BuildStamp { get; set; }

    // "completed", "cancelled", "failed: <reason>" — set when the run ends. Also doubles as the status
    // of a run that is prepared but has not run yet: "draft" (still being put together), "hold"
    // (parked on purpose) or "queued" (released, waiting its turn) - see EmulatorDb.DraftResult and
    // friends. Cleared back to null the moment the row actually starts.
    public string? Result { get; set; }

    // The manual order of a "queued" row: lower goes first. Null once the row has really run, and for
    // every run from before database version 122 (14-12-2026) - it is a place in the waiting list, not
    // a property of a finished run.
    public int? QueuePriority { get; set; }

    public int SignalCount { get; set; }
    public int PositionCount { get; set; }

    // Outcome breakdown, computed at run end. Open = still running (no CloseTime); Won/Lost/Timeout
    // partition the closed positions: Timeout = the entry order never filled (status Timeout), so it
    // never became a real trade and is excluded from Won/Lost; the rest split on their realised profit.
    // Profit is the summed realised result of the closed positions — the number the whole backtest is
    // ultimately about.
    public int PositionsOpen { get; set; }
    public int PositionsWon { get; set; }
    public int PositionsLost { get; set; }
    public int PositionsTimeout { get; set; }
    public int PositionsCancelled { get; set; }
    // Closed at market because the maximum duration ran out (status Expired, database version 119).
    // These traded, so they are part of Won and Lost as well; zero for every older run, which had no such status.
    public int PositionsExpired { get; set; }
    public decimal Profit { get; set; }

    // Summed invested amount of the closed positions (same scope as Profit). Lets the Results grid
    // show the total return as a percentage of the invested capital (100 * Profit / Invested).
    public decimal Invested { get; set; }

    // ---------------------------------------------------------------------------------------
    // Run summary: everything below is DERIVED from the run's positions and stored here so it
    // survives them. Session0 (the merged sessions 1..9) kept only the counters above and threw
    // the positions away, which makes peak capital, the DCA split, the long/short split and the
    // average winner/loser unrecoverable for 6.366 runs - the numbers a run is actually judged on.
    // Computing them once at run end costs one pass and keeps an archived database answerable.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Peak capital: the most money that sat in open positions at the same moment. NOT the summed
    /// <see cref="Invested"/>, which is the same money going round and runs into six figures for a
    /// busy strategy. This is the number that answers "could an account have run this".
    /// </summary>
    public decimal PeakInvested { get; set; }

    /// <summary>Most positions open at the same moment; the practical limit next to the slot count.</summary>
    public int PeakPositions { get; set; }

    /// <summary>
    /// The deepest fall of the run's capital from an earlier high, in percent of that high, read
    /// from the daily AssetSnapshot rows at run end (open point 47). Says more about a strategy
    /// than the end profit alone: two runs with the same result, one of which was down 40% halfway.
    /// Zero for a run that never fell below an earlier high, and for runs from before database
    /// version 100 until they are recalculated.
    /// </summary>
    public decimal MaxDrawdownPercentage { get; set; }

    /// <summary>
    /// The same fall in USDT: how far the account value - open positions valued at the price of the
    /// day - stood below its earlier high at the worst day of the run. Next to the fall of the closed
    /// positions alone this is what was really under water; on run 1860 the two were 74 and about 217.
    /// Null for runs from before database version 103, whose daily values are gone.
    /// </summary>
    public decimal? OpenDrawdown { get; set; }

    /// <summary>The day <see cref="OpenDrawdown"/> was reached.</summary>
    public DateTime? OpenDrawdownDate { get; set; }

    /// <summary>
    /// The Ulcer Index of the daily account values (AccountReturn.UlcerIndex): the square root of the
    /// average squared fall below the earlier high, in percent. Unlike the max drawdown it grows with
    /// how long the account stayed under water. Null for runs without an equity curve (database
    /// version 118 filled it in for the older runs that have one).
    /// </summary>
    public decimal? UlcerIndex { get; set; }

    // The three risk checks of the run report and the result without the ten best trades, worked out from the position digest at run end
    // (see RunRiskMetrics). Plain columns since database version 104, because the digest is stored
    // compressed from then on and a query cannot look inside it. Null when the run had no closed
    // trades or no digest.

    /// <summary>Calendar months of the period in which the trades that closed added up to a profit.</summary>
    public int? MonthsInProfit { get; set; }

    /// <summary>Calendar months the run period touches.</summary>
    public int? MonthsTotal { get; set; }

    /// <summary>The longest a LOSING position was open, in days.</summary>
    public decimal? LongestLoserDays { get; set; }

    /// <summary>The worst single position: its profit as a percentage of its invested amount (0..100 scale).</summary>
    public decimal? WorstPositionPercentage { get; set; }

    /// <summary>The closed profit without the ten best trades: negative means the result rests on a handful of trades.</summary>
    public decimal? ProfitWithoutBestTen { get; set; }

    /// <summary>The System Quality Number of the closed trades (database version 123, see RunRiskMetrics): sqrt(n) * average / standard deviation of the profit per trade.</summary>
    public decimal? SystemQualityNumber { get; set; }

    // How much of the account was at work in trades (see RunCapitalUse), worked out at run end since
    // database version 110. Null for a run without an equity curve or a digest.

    /// <summary>The capital in trades averaged over the run period, each fill counted from the moment it filled until its position closed.</summary>
    public decimal? AvgInvested { get; set; }

    /// <summary>Exposure: <see cref="AvgInvested"/> as a percentage of the average account value (0..100 scale).</summary>
    public decimal? ExposurePercentage { get; set; }

    /// <summary>The part of the run period with at least one position open (0..100 scale).</summary>
    public decimal? TimeInMarketPercentage { get; set; }

    /// <summary>True when the three figures above are an estimate from the position digest (runs from before version 110), which runs high.</summary>
    public bool? CapitalUseEstimated { get; set; }

    /// <summary>
    /// The account value per replayed day, open positions included, so the course of a run can still
    /// be drawn after its AssetSnapshot rows are dropped:
    /// <c>{"v":1,"cols":["date","value"],"rows":[["2026-01-01",20000.0],...]}</c>.
    /// </summary>
    public string? EquityCurveJson { get; set; }

    // Closed positions and their realised profit per side. A short's stop sits nearer and its
    // target further (both are an arithmetic percentage of the anchor), so the two sides are never
    // compared without that handicap in mind - which needs them counted separately.
    public int PositionsLong { get; set; }
    public int PositionsShort { get; set; }
    public decimal ProfitLong { get; set; }
    public decimal ProfitShort { get; set; }

    // What the positions still open at the end of the run are worth per side, valued at the price of
    // the last snapshot day (partial take profits of those positions included). Added to ProfitLong /
    // ProfitShort it gives the total PnL per side. Null for runs written before the columns existed.
    public decimal? UnrealizedPnlLong { get; set; }
    public decimal? UnrealizedPnlShort { get; set; }

    // Mean result of a winning and of a losing closed position. Together with PositionsOpen they
    // give the best and worst case for the still-open positions, which is how a run with many of
    // them is read.
    public decimal AverageWin { get; set; }
    public decimal AverageLoss { get; set; }

    // Position duration over the closed positions, in seconds. Nullable: a run without closed
    // positions has nothing to average. The Results grid used to derive these with a subquery over
    // the whole Position table on every refresh; reading them from the run row is both faster and
    // still correct once the positions are archived away.
    public double? AvgDurationSec { get; set; }
    public double? MinDurationSec { get; set; }
    public double? MaxDurationSec { get; set; }

    /// <summary>
    /// The closed positions grouped by how many DCA parts actually FILLED (Position.PartCount), as
    /// JSON: <c>[{"Parts":0,"Count":423,"Won":423,"Profit":474.61,"Invested":6320.40},...]</c>.
    /// Stored as JSON because the number of rungs varies per run.
    /// <para>
    /// It is here because the run total hides two groups with opposite characters: the entries that
    /// never needed the ladder win nearly always on a small stake, and the group that walks the whole
    /// ladder carries the loss at several times the capital. A run cannot be judged without it.
    /// </para>
    /// </summary>
    public string? DcaBreakdownJson { get; set; }

    /// <summary>
    /// One line per position of this run, so the analyses that need INDIVIDUAL positions survive
    /// the deletion of the Position table. The columns above answer the report; this answers
    /// everything the report is not: profit per month (the halving test that separates a real
    /// setting from period noise), profit per symbol, the distribution of exit percentages, which
    /// indicator separates winners from losers, and matching two runs on symbol and entry time -
    /// the measurement that showed the one-position-per-symbol rule is worth 668 USDT.
    /// <para>
    /// Self-describing so the field set can grow without breaking a reader:
    /// <c>{"v":1,"cols":["sym","side",...],"rows":[[96,1,8411070,...],...]}</c>. Times are minutes
    /// since <see cref="CandleTime.Epoch"/>, the same unit the candle database uses. Measured on
    /// run 625 (2.193 positions): 240 KB against the 3,5 MB its positions, parts and steps occupy.
    /// </para>
    /// <para>
    /// What it deliberately does NOT hold: the order and step detail (which price each DCA rung
    /// stood at, when an order was placed or cancelled) and the forty-odd indicator columns on
    /// Position that are not listed in <see cref="CryptoPositionDigest.Columns"/>. Those are gone
    /// once the positions are.
    /// </para>
    /// </summary>
    public string? PositionDigestJson { get; set; }

    /// <summary>
    /// The market state (MarketState, -100..+100) at every whole hour of the run, with the band each
    /// side was allowed to trade in, so the capital line can be read against the market it ran in.
    /// Written by the replay at the end of the run, compressed like <see cref="PositionDigestJson"/>:
    /// <c>{"v":1,"interval":"4h","long":[60,100],"short":null,"cols":["time","score","btc","breadth","m72"],"rows":[[8411040,42.5,...],...]}</c>.
    /// Times are minutes since CandleTime.Epoch. Null for runs from before 05-12-2026 (database version 117).
    /// </summary>
    public string? MarketStateJson { get; set; }

    // Since 30-12-2026 (database version 127) that state is in a table of its own, EmulatorRunStateTable,
    // and the column is always null; what follows is how it was.
    // The table also has a column RunStateJson (database version 120): the state of the run at its end,
    // written by the emulator (RunStateSnapshot) so a run can be extended later. Deliberately NOT a
    // property here: Dapper.Contrib's Update writes every property back, and the code that updates a
    // whole run row (FinishRun, the stats) would then overwrite it. Read and write it through SQL.
}


/// <summary>
/// One rung of a run's DCA breakdown: the closed positions that filled exactly <see cref="Parts"/>
/// DCA parts, with what they cost and what they returned. Serialized into
/// <see cref="CryptoEmulatorRun.DcaBreakdownJson"/>.
/// </summary>
public class CryptoDcaBucket
{
    /// <summary>Number of DCA parts that actually filled (Position.PartCount).</summary>
    public int Parts { get; set; }

    /// <summary>Closed positions on this rung.</summary>
    public int Count { get; set; }

    /// <summary>How many of them ended in profit.</summary>
    public int Won { get; set; }

    /// <summary>Their summed realised result.</summary>
    public decimal Profit { get; set; }

    /// <summary>Their summed invested amount, which is what makes the last rung the expensive one.</summary>
    public decimal Invested { get; set; }
}


/// <summary>
/// The column layout of <see cref="CryptoEmulatorRun.PositionDigestJson"/>. Kept here rather than
/// inline in the writer so a reader can check the version and the names instead of trusting a
/// hard-coded order - a digest written by an older build stays readable, and a new column can be
/// appended without touching anything that already exists.
/// </summary>
public static class CryptoPositionDigest
{
    /// <summary>Bumped only when the MEANING of an existing column changes. Appending does not.</summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// Column names, in the order the values appear per row. The first ten identify and settle the
    /// position, the rest are the indicator values captured at signal time - the set the win/loss
    /// analysis actually reads. Times ("open"/"close") are minutes since CandleTime.Epoch;
    /// "status" is CryptoPositionStatus, "side" is CryptoTradeSide.
    /// </summary>
    public static readonly string[] Columns =
    [
        "sym", "side", "open", "close", "profit", "invested", "dca", "status", "strat", "iv",
        // "bri" (the band range index) stood between "macdH" and "baro1h" until the index itself
        // was removed on 05-09-2026. PositionDigest.Build never wrote a value for it after that,
        // so every name from "baro1h" on was one place ahead of its value - "event" fell off the
        // end of the row entirely. Dropping the name here realigns the digests already stored.
        "trendP", "trendS", "stochK", "stochD", "rsi", "bbPct", "macdH", "baro1h", "trend1h",
        "event",
        // Appended 03-10-2026: how far the price went AGAINST the position at its worst, as a
        // percentage of the signal price (0..100 scale, negative = against): the lowest low for a
        // long, the highest high for a short (Position.PriceMinPerc / PriceMaxPerc). Measured from
        // the signal price, not from the averaged-down entry, so it is the move the position sat
        // through. Null in digests written before that day.
        "adverse",
        // Appended 24-11-2026: the funding settled on the position (Position.Funding), received
        // positive, paid negative, in the quote. Already part of "profit". Null in digests written
        // before that day and for a position that never had any.
        "funding",
        // Appended 26-11-2026, so the Run positions window of an older run shows what the Position
        // table showed: "price" is the signal price (Position.SignalPrice) and "sl" the stop-loss
        // distance in percent (Position.SlPercentage). "openPnl" is the result of a position still open
        // at the end of the run, valued at the price of the run's last snapshot day (ReplayRunner takes
        // that one again on the last replayed minute when the run ends) - the same
        // valuation as the run's Unrealized PnL (EmulatorDb.OpenPositionValueSql), funding included.
        // Null for a closed position (its result is "profit"), for an entry that never filled, and
        // in digests written before that day.
        "price", "sl", "openPnl",
        // Appended 14-12-2026, so the chart of an emulator run can draw a position from the digest
        // (the Position table only ever held the latest run, and since 11-12-2026 not even that):
        // "exit" is the average price of the orders that closed the position, "tp" the take profit
        // and "stop" the stop-loss trigger as they were last placed (a parked trailing take profit
        // left out), and "fills" the filled entry and DCA orders as [minutes, price, quote] in time
        // order. Null when there was none, and in digests written before that day.
        "exit", "tp", "stop", "fills",
    ];
}
