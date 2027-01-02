namespace CryptoScanner.Core.Context;

/// <summary>
/// The layout of the table EmulatorRun (12-12-2026, database version 121). The small columns come
/// first and the large text columns last: SQLite stores a row as one record, and to read a column it
/// walks every column before it - through the overflow pages of a position digest of half a megabyte
/// as well. With the columns that were added later (UlcerIndex, PositionsExpired, ...) behind the
/// digest and the market state, the Results grid read about a megabyte per run to show it.
/// <para>
/// The start capital, the asset-management switch and the number of quote coins are columns of their
/// own as well, filled when the run is made (<see cref="FillDerivedSql"/>): reading them from the run
/// configuration and the settings snapshot cost the grid about two seconds per refresh.
/// </para>
/// </summary>
public static class EmulatorRunTable
{
    /// <summary>The columns in their order, with their definition.</summary>
    private static readonly (string Name, string Definition)[] Columns =
    [
        ("Id", "INTEGER primary key autoincrement not null"),
        ("StartedAt", "TEXT NOT NULL"),
        ("FinishedAt", "TEXT NULL"),
        ("Label", "TEXT NULL"),
        ("FromDate", "TEXT NULL"),
        ("ToDate", "TEXT NULL"),
        ("GitSha", "TEXT NULL"),
        ("BuildStamp", "TEXT NULL"),
        ("Result", "TEXT NULL"),
        // Order of the not-yet-run rows (Result "draft"/"hold"/"queued", see EmulatorDb.QueuedResult and
        // friends, database version 122): lower goes first. Null once the row has really run - it is not
        // a run property, only a place in the list of what is still waiting.
        ("QueuePriority", "INTEGER NULL"),
        ("SignalCount", "INTEGER NOT NULL DEFAULT 0"),
        ("PositionCount", "INTEGER NOT NULL DEFAULT 0"),
        ("PositionsOpen", "INTEGER NOT NULL DEFAULT 0"),
        ("PositionsWon", "INTEGER NOT NULL DEFAULT 0"),
        ("PositionsLost", "INTEGER NOT NULL DEFAULT 0"),
        ("PositionsTimeout", "INTEGER NOT NULL DEFAULT 0"),
        ("PositionsCancelled", "INTEGER NOT NULL DEFAULT 0"),
        ("PositionsExpired", "INTEGER NOT NULL DEFAULT 0"),
        ("Profit", "TEXT NULL"),
        ("Invested", "TEXT NULL"),
        // Run summary, derived from the positions at run end so it outlives them (see
        // CryptoEmulatorRun for why). Decimals are TEXT like Profit/Invested above.
        ("PeakInvested", "TEXT NULL"),
        ("PeakPositions", "INTEGER NOT NULL DEFAULT 0"),
        ("MaxDrawdownPercentage", "TEXT NULL"),
        ("OpenDrawdown", "TEXT NULL"),
        ("OpenDrawdownDate", "TEXT NULL"),
        ("UlcerIndex", "TEXT NULL"),
        ("MonthsInProfit", "INTEGER NULL"),
        ("MonthsTotal", "INTEGER NULL"),
        ("LongestLoserDays", "TEXT NULL"),
        ("WorstPositionPercentage", "TEXT NULL"),
        ("ProfitWithoutBestTen", "TEXT NULL"),
        ("SystemQualityNumber", "TEXT NULL"),
        ("AvgInvested", "TEXT NULL"),
        ("ExposurePercentage", "TEXT NULL"),
        ("TimeInMarketPercentage", "TEXT NULL"),
        ("CapitalUseEstimated", "INTEGER NULL"),
        ("PositionsLong", "INTEGER NOT NULL DEFAULT 0"),
        ("PositionsShort", "INTEGER NOT NULL DEFAULT 0"),
        ("ProfitLong", "TEXT NULL"),
        ("ProfitShort", "TEXT NULL"),
        ("UnrealizedPnlLong", "TEXT NULL"),
        ("UnrealizedPnlShort", "TEXT NULL"),
        ("AverageWin", "TEXT NULL"),
        ("AverageLoss", "TEXT NULL"),
        ("AvgDurationSec", "REAL NULL"),
        ("MinDurationSec", "REAL NULL"),
        ("MaxDurationSec", "REAL NULL"),
        ("StartCapital", "REAL NULL"),
        ("UseAssetManagement", "INTEGER NULL"),
        ("QuoteCoinCount", "INTEGER NOT NULL DEFAULT 0"),
        ("DcaBreakdownJson", "TEXT NULL"),
        // The large ones last, the largest at the very end
        ("ConfigJson", "TEXT NOT NULL"),
        ("SettingsJson", "TEXT NULL"),
        ("EquityCurveJson", "TEXT NULL"),
        ("PositionDigestJson", "TEXT NULL"),
        ("MarketStateJson", "TEXT NULL"),
        // Always null since 30-12-2026 (database version 127): the state is in EmulatorRunStateTable. The
        // column stays because the rebuilds of version 121 and 123 still have to copy it.
        ("RunStateJson", "TEXT NULL"),
    ];


    /// <summary>The names of the columns, in their order.</summary>
    public static IReadOnlyList<string> ColumnNames { get; } = [.. Columns.Select(c => c.Name)];


    /// <summary>The first (index "0") or last (index "#-1") value of an equity curve, or null without one.</summary>
    private static string EquityValueSql(string curve, string index) =>
        $"CASE WHEN json_valid({curve}) THEN CAST(json_extract({curve}, '$.rows[{index}][1]') AS REAL) END";

    /// <summary>The account value at the start of the equity curve in <paramref name="curve"/> (a column or parameter).</summary>
    public static string EquityStartSql(string curve) => EquityValueSql(curve, "0");

    /// <summary>The account value at the end of the equity curve in <paramref name="curve"/> (a column or parameter).</summary>
    public static string EquityEndSql(string curve) => EquityValueSql(curve, "#-1");


    /// <summary>
    /// Columns SQLite works out itself from the large ones (30-12-2026, database version 126). VIRTUAL:
    /// they take no space in the row, so adding them rewrites nothing, and they can never differ from
    /// the column they come from. Their values are stored in <see cref="GridIndexName"/>, which is where
    /// a query should get them. Not in <see cref="ColumnNames"/>: they cannot be written.
    /// </summary>
    public static IReadOnlyList<(string Name, string Definition)> GeneratedColumns { get; } =
    [
        ("EquityStart", $"REAL GENERATED ALWAYS AS ({EquityStartSql("EquityCurveJson")}) VIRTUAL"),
        ("EquityEnd", $"REAL GENERATED ALWAYS AS ({EquityEndSql("EquityCurveJson")}) VIRTUAL"),
    ];


    /// <summary>The index that holds everything the Results grid shows of a run.</summary>
    public const string GridIndexName = "IdxEmulatorRunGrid";

    /// <summary>
    /// The columns of <see cref="GridIndexName"/>. A run takes megabytes in the table, so even its small
    /// columns are a disk seek per run away from each other; in the index all runs together are about a
    /// megabyte. A query that uses only these columns never touches the table. StartedAt goes first: it
    /// is the order of the grid, and "StartedAt >= ''" lets any query walk this index. A column added to
    /// the grid has to be added here too (EmulatorRunGridIndexTests checks it).
    /// </summary>
    private static readonly string[] GridColumns =
    [
        "StartedAt", "Id", "FinishedAt", "BuildStamp", "Label", "FromDate", "ToDate", "Result", "QueuePriority",
        "SignalCount", "PositionCount", "PositionsOpen", "PositionsWon", "PositionsLost", "PositionsTimeout",
        "PositionsCancelled", "PositionsExpired", "Profit", "Invested", "PeakInvested", "PeakPositions",
        "MaxDrawdownPercentage", "PositionsLong", "PositionsShort", "ProfitLong", "ProfitShort",
        "UnrealizedPnlLong", "UnrealizedPnlShort", "OpenDrawdown", "UlcerIndex", "ProfitWithoutBestTen",
        "SystemQualityNumber", "AvgInvested", "ExposurePercentage", "CapitalUseEstimated", "AverageWin",
        "AverageLoss", "AvgDurationSec", "MinDurationSec", "MaxDurationSec", "StartCapital",
        "UseAssetManagement", "QuoteCoinCount", "EquityStart", "EquityEnd",
    ];

    /// <summary>CREATE INDEX for <see cref="GridIndexName"/>.</summary>
    public static string CreateGridIndexSql { get; } =
        $"CREATE INDEX IF NOT EXISTS {GridIndexName} ON EmulatorRun({string.Join(", ", GridColumns)})";


    /// <summary>CREATE TABLE for the table under <paramref name="tableName"/>.</summary>
    public static string CreateSql(string tableName) =>
        //$"CREATE TABLE [{tableName}] (" + string.Join(",", Columns.Select(c => $"{c.Name} {c.Definition}")) + ")";
        $"CREATE TABLE [{tableName}] (" + string.Join(",", Columns.Concat(GeneratedColumns).Select(c => $"{c.Name} {c.Definition}")) + ")";


    /// <summary>
    /// Fills the start capital, the asset-management switch and the number of quote coins from the run
    /// configuration and the settings snapshot of the row - the same expressions the Results grid used
    /// to evaluate on every refresh. Add a WHERE for one run. The start capital is handed out per quote
    /// coin; the switch moved to the settings on 26-10-2026 and was always in the settings snapshot too.
    /// </summary>
    public const string FillDerivedSql =
        "update EmulatorRun set " +
        "StartCapital = json_extract(ConfigJson, '$.StartCapital'), " +
        "UseAssetManagement = COALESCE(json_extract(ConfigJson, '$.UseAssetManagement'), " +
        "                              json_extract(SettingsJson, '$.Trading.UseAssetManagement')), " +
        "QuoteCoinCount = (SELECT COUNT(DISTINCT s.Quote) FROM json_each(ConfigJson, '$.Symbols') j " +
        "                  JOIN Symbol s ON s.Name = j.value) ";
}
