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
        ("RunStateJson", "TEXT NULL"),
    ];


    /// <summary>The names of the columns, in their order.</summary>
    public static IReadOnlyList<string> ColumnNames { get; } = [.. Columns.Select(c => c.Name)];


    /// <summary>CREATE TABLE for the table under <paramref name="tableName"/>.</summary>
    public static string CreateSql(string tableName) =>
        $"CREATE TABLE [{tableName}] (" + string.Join(",", Columns.Select(c => $"{c.Name} {c.Definition}")) + ")";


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
