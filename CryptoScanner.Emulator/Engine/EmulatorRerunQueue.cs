using CryptoScanner.Core.Context;
using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal;

using Dapper;

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Puts runs of this session back in line on their own row, without a queue file: "Run again"
/// (<see cref="QueueRepeat"/>) and "Extend to…" (<see cref="QueueExtend"/>) of the Results tab.
/// <para>
/// "Run again" wrote a priority queue file until 01-01-2027, and the repeat got a row of its own after
/// which the original was deleted. Now the run keeps its Id: its results are cleared when it starts
/// (<see cref="EmulatorDb.ClearRunData"/>) and it is replayed from the beginning.
/// </para>
/// <para>
/// Which coins take part is the exception: the minimum volume and the quote coins come from the base
/// configuration of the emulator (<see cref="EmulatorQueueBase.LoadCurrent"/>) and not from the run
/// (01-01-2027), so a run from before the volume was changed is repeated on the coins that take part now.
/// Everything else of the run counts as its own deviation from the base. An extension keeps the volume
/// of its run, one run cannot have two.
/// </para>
/// </summary>
public static class EmulatorRerunQueue
{
    /// <summary>The outcome of <see cref="QueueRepeat"/>.</summary>
    public sealed class RepeatResult
    {
        /// <summary>The runs that were put in line.</summary>
        public List<int> Queued { get; } = [];

        /// <summary>The runs that could not be repeated, with the reason.</summary>
        public List<string> Skipped { get; } = [];

        /// <summary>The minimum volume taken from the base configuration, or null when every run keeps its own.</summary>
        public double? BaseVolume { get; set; }

        /// <summary>The base configuration <see cref="BaseVolume"/> comes from.</summary>
        public string? BaseName { get; set; }
    }


    private sealed class RunData
    {
        public int Id { get; set; }
        public string? Label { get; set; }
        public string? ConfigJson { get; set; }
        public string? SettingsJson { get; set; }
        public string? Result { get; set; }
        public DateTime? FinishedAt { get; set; }
    }


    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };


    /// <summary>
    /// Puts <paramref name="runIds"/> on "queued" on their own row, in the order given and before everything
    /// already queued, to be replayed from the beginning over their own period with their own settings;
    /// only the minimum volume and the quote coins come from the base configuration. The old results stay
    /// on the row until the run starts. A run that is going or has not run yet is skipped.
    /// </summary>
    public static RepeatResult QueueRepeat(IReadOnlyList<int> runIds)
    {
        RepeatResult result = new();

        // A base that cannot be read stops the repeat: without it the runs would quietly go on their old volume
        EmulatorQueueEntry? queueBase = EmulatorQueueBase.LoadCurrent(out string? baseName, out string? baseReason);
        if (baseReason != null)
        {
            result.Skipped.Add(baseReason);
            return result;
        }
        result.BaseVolume = queueBase?.MinimalVolume;
        result.BaseName = baseName;

        using var database = new CryptoDatabase();
        database.Open();
        int first = (database.Connection.ExecuteScalar<int?>(
            "select min(QueuePriority) from EmulatorRun where Result = @result", new { result = EmulatorDb.QueuedResult }) ?? 0)
            - runIds.Count;

        for (int i = 0; i < runIds.Count; i++)
        {
            int runId = runIds[i];
            string? reason = BuildRepeat(Load(database, runId), queueBase, out EmulatorRunConfig? config, out string? settingsJson);
            if (reason != null || config == null)
            {
                result.Skipped.Add($"#{runId}: {reason}");
                continue;
            }

            EmulatorDb.SavePreparedRun(runId, config.Description, JsonSerializer.Serialize(config, WriteOptions), settingsJson,
                EmulatorDb.QueuedResult, first + i);
            result.Queued.Add(runId);
        }
        return result;
    }


    /// <summary>The configuration and settings that repeat <paramref name="run"/>, or the reason why it cannot be repeated.</summary>
    private static string? BuildRepeat(RunData? run, EmulatorQueueEntry? queueBase, out EmulatorRunConfig? config, out string? settingsJson)
    {
        config = null;
        settingsJson = null;
        if (run == null)
            return "not found";
        if (run.Result != null && EmulatorDb.PendingResults.Contains(run.Result))
            return "this is a prepared run, not one that has run yet";
        if (run.FinishedAt == null)
            return "the run is still going";

        // The same checks as for an extension: every strategy of the run is one this build knows
        string? reason = BuildEntry(run, out EmulatorQueueEntry? entry);
        if (entry == null)
            return reason;

        // Built anew, so nothing that belongs to an earlier extension or to a retired field goes along
        EmulatorRunConfig stored = JsonSerializer.Deserialize<EmulatorRunConfig>(run.ConfigJson!, ReadOptions)!;
        config = new EmulatorRunConfig
        {
            ExchangeName = stored.ExchangeName,
            FromDate = stored.FromDate,
            ToDate = stored.ToDate,
            BaseInterval = string.IsNullOrWhiteSpace(stored.BaseInterval) ? "1m" : stored.BaseInterval,
            CalculateBarometer = stored.CalculateBarometer,
            BookFunding = stored.BookFunding,
            DuplicateCheckDays = stored.DuplicateCheckDays,
            Description = string.IsNullOrWhiteSpace(run.Label) ? entry.Algorithm! : run.Label.Trim(),
        };

        JsonNode settings = JsonNode.Parse(run.SettingsJson!)!;
        // The name of the strategy as this build knows it, for a run from before a strategy was renamed
        foreach (string part in new[] { "Signal", "Trading" })
        {
            // Each side keeps its own strategies, as many as the run had (02-01-2027)
            SetCurrentNames(settings, part, "Long");
            SetCurrentNames(settings, part, "Short");
        }
        if (settings["QuoteCoins"] is JsonObject quotes)
        {
            foreach (var (name, quote) in quotes)
            {
                if (quote == null)
                    continue;
                if (queueBase?.MinimalVolume is double volume)
                    quote["MinimalVolume"] = volume;
                if (queueBase?.Quotes is List<string> names)
                    quote["FetchCandles"] = names.Contains(name, StringComparer.OrdinalIgnoreCase);
            }
        }
        settingsJson = settings.ToJsonString(WriteOptions);
        return null;
    }


    private static void SetCurrentNames(JsonNode settings, string part, string side)
    {
        if (settings[part]?[side] is JsonObject target)
            target["Strategy"] = new JsonArray([.. QueueStrategies.Current(ReadList(target["Strategy"])).Select(n => (JsonNode)n)]);
    }


    /// <summary>The outcome of <see cref="QueueExtend"/>: no file is involved, so there is no FilePath.</summary>
    public sealed class ExtendResult
    {
        /// <summary>The Ids of the prepared ("queued") rows written - the run extended, NOT the new row's Id.</summary>
        public List<int> Queued { get; } = [];

        /// <summary>The runs that could not be extended, with the reason.</summary>
        public List<string> Skipped { get; } = [];
    }


    /// <summary>
    /// Puts run <paramref name="runIds"/> itself on hold as a prepared row (Result "queued"), for each
    /// id <see cref="ExtendReason"/> allows - no queue file and no second row (14-12-2026): the run's
    /// own row gets the extend configuration and goes to "queued" directly
    /// (<see cref="EmulatorDb.SavePreparedRun"/> given its OWN Id), ordered before everything already
    /// queued when <paramref name="first"/>, otherwise after, in the order given. Its own numbers are
    /// overwritten once it runs again, same as any run that is re-measured - RunStateJson/MarketStateJson
    /// are left untouched by that (SavePreparedRun), so a run WITH stored state can still go on from it.
    /// <para>
    /// A run WITH stored state goes on from where it left off, up to <paramref name="toDate"/>
    /// (<see cref="EmulatorRunConfig.ExtendRunId"/> = its own Id, RunOnceAsync -> ContinueRunAsync). A
    /// run WITHOUT stored state is replayed fresh over its own period, up to the new
    /// <paramref name="toDate"/>, with the run's own settings - an ordinary queued run on its own row,
    /// nothing to continue from.
    /// </para>
    /// </summary>
    public static ExtendResult QueueExtend(IReadOnlyList<int> runIds, DateTime toDate, bool first)
    {
        ExtendResult result = new();

        using var database = new CryptoDatabase();
        database.Open();
        int edge = first
            ? (database.Connection.ExecuteScalar<int?>(
                  "select min(QueuePriority) from EmulatorRun where Result = @result", new { result = EmulatorDb.QueuedResult }) ?? 0)
                - runIds.Count
            : (database.Connection.ExecuteScalar<int?>(
                  "select max(QueuePriority) from EmulatorRun where Result = @result", new { result = EmulatorDb.QueuedResult }) ?? 0)
                + 1;

        Dictionary<int, (string? Reason, bool HasState)> reasons = ExtendReasons(runIds, toDate, LoadExtendRows(runIds, database));
        for (int i = 0; i < runIds.Count; i++)
        {
            int runId = runIds[i];
            (string? cannot, bool hasState) = reasons[runId];
            RunData? run = cannot == null ? Load(database, runId) : null;
            if (cannot != null || run == null || string.IsNullOrWhiteSpace(run.ConfigJson))
            {
                result.Skipped.Add($"#{runId}: {cannot ?? "not found"}");
                continue;
            }

            EmulatorRunConfig? config;
            try
            {
                config = JsonSerializer.Deserialize<EmulatorRunConfig>(run.ConfigJson, ReadOptions);
            }
            catch (JsonException ex)
            {
                result.Skipped.Add($"#{runId}: the stored configuration cannot be read: {ex.Message}");
                continue;
            }
            if (config == null)
            {
                result.Skipped.Add($"#{runId}: the stored configuration cannot be read");
                continue;
            }

            string label = string.IsNullOrWhiteSpace(run.Label) ? "" : run.Label.Trim();
            string runIdText = runId.ToString(CultureInfo.InvariantCulture);
            config.ToDate = toDate;
            config.ExtendRunId = hasState ? runId : null;
            config.Description = hasState
                ? $"{label} (run #{runIdText} extended to {toDate:yyyy-MM-dd})"
                : $"{label} (run #{runIdText} replayed fresh to {toDate:yyyy-MM-dd}, no stored state)";

            string configJson = JsonSerializer.Serialize(config, WriteOptions);
            // The run's OWN Id (14-12-2026): no second row, its own numbers are meant to be overwritten.
            //EmulatorDb.SavePreparedRun(runId, config.Label, configJson, run.SettingsJson, EmulatorDb.QueuedResult, edge + i);
            // One update instead of two (30-12-2026): SQLite rewrites the whole row every time
            EmulatorDb.QueueExistingRun(database, runId, config, configJson, edge + i);
            result.Queued.Add(runId);
        }
        return result;
    }


    /// <summary>
    /// The full entry for an <see cref="EmulatorQueueEntry.Extend"/> entry: the strategy, the settings,
    /// the coins, the base interval, the barometer and the funding all from the run it extends, so the
    /// queue file only needs the run, the end date and a label. Null with the reason when the run
    /// cannot be read; an entry that is not an extension is returned as it is.
    /// </summary>
    public static EmulatorQueueEntry? ExpandExtend(EmulatorQueueEntry entry, out string? reason)
    {
        reason = null;
        if (entry.Extend is not int runId)
            return entry;
        if (entry.ToDate == null)
        {
            reason = "an extension needs a ToDate";
            return null;
        }
        RunData? run = Load(runId);
        if (run == null)
        {
            reason = $"run #{runId} does not exist";
            return null;
        }
        reason = BuildEntry(run, out EmulatorQueueEntry? full);
        if (full == null)
            return null;
        full.Description = string.IsNullOrWhiteSpace(entry.Description)
            ? $"run #{runId.ToString(CultureInfo.InvariantCulture)} extended to {entry.ToDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : entry.Description;
        full.Extend = runId;
        full.ToDate = entry.ToDate;
        // Not a repeat: nothing to turn off in the file afterwards
        full.Force = false;
        return full;
    }


    /// <summary>
    /// Why run <paramref name="runId"/> cannot be extended to <paramref name="toDate"/>, or null when it
    /// can. <paramref name="hasState"/> says how: true goes on from the state stored at its end (a build
    /// from 12-12-2026 on); false (14-12-2026) means there is none, so it is a fresh full replay of the
    /// run's own period with <paramref name="toDate"/> as the new end instead - still "can be extended",
    /// just by a different route (<see cref="QueueExtend"/>). For one run at a time; checking many at
    /// once (the "Extend to..." preview) should use <see cref="ExtendReasons"/> instead, one query for
    /// all of them rather than one per run.
    /// </summary>
    public static string? ExtendReason(int runId, DateTime toDate, out bool hasState)
    {
        try
        {
            using var database = new CryptoDatabase();
            database.Open();
            (string? reason, hasState) = ExtendReasons([runId], toDate, LoadExtendRows([runId], database))[runId];
            return reason;
        }
        catch (Exception ex)
        {
            hasState = false;
            return $"the run cannot be read: {ex.Message}";
        }
    }


    /// <summary>What <see cref="ExtendReasons"/> needs to know of a run; none of the large columns.</summary>
    public sealed class ExtendRow
    {
        public int Id { get; set; }
        public string? Result { get; set; }
        public DateTime? FinishedAt { get; set; }
        /// <summary>Written together with the stored state, so also the moment that state was taken.</summary>
        public DateTime? ToDate { get; set; }
        public bool HasState { get; set; }
    }


    /// <summary>
    /// The rows behind <see cref="ExtendReasons"/>, by run Id; read once, after that any end date can be
    /// checked without the database. The stored state itself is NOT read (30-12-2026): it is about 3 MB
    /// packed and 14 MB unpacked per run, and reading and parsing it for a selection of runs is what kept
    /// the "Extend to…" dialog away for minutes. Everything comes from the index of the Results grid
    /// (<see cref="EmulatorRunTable.GridIndexName"/>) and the index of <see cref="EmulatorRunStateTable"/>,
    /// so neither a run row nor a state is read.
    /// </summary>
    public static Dictionary<int, ExtendRow> LoadExtendRows(IReadOnlyList<int> runIds, CryptoDatabase database)
        => database.Connection.Query<ExtendRow>(
                "select Id, Result, FinishedAt, ToDate, " +
                $"{EmulatorRunStateTable.ExistsSql("EmulatorRun.Id")} as HasState from EmulatorRun " +
                $"indexed by {EmulatorRunTable.GridIndexName} where StartedAt >= '' and +Id in @runIds",
                new { runIds })
            .ToDictionary(r => r.Id);


    /// <summary>
    /// <see cref="ExtendReason"/> for every one of <paramref name="runIds"/> at once, keyed by run Id - a
    /// single query (28-12-2026) instead of one SQLite round trip per run. Built for the "Extend to..."
    /// preview (re-run on every keystroke in the end-date field) and <see cref="QueueExtend"/>'s own loop:
    /// with thousands of runs selected, one connection AND one query per run, next to a run actively
    /// writing to the same database, locked up the UI for a minute or more.
    /// </summary>
    /// <para>
    /// Since 30-12-2026 it works on rows read before (<see cref="LoadExtendRows"/>), so a keystroke in
    /// the end-date field costs no query at all.
    /// </para>
    public static Dictionary<int, (string? Reason, bool HasState)> ExtendReasons(
        IReadOnlyList<int> runIds, DateTime toDate, IReadOnlyDictionary<int, ExtendRow> rows)
    {
        Dictionary<int, (string?, bool)> result = new();
        foreach (int runId in runIds)
        {
            string? reason = ExtendReasonFromRow(rows.GetValueOrDefault(runId), toDate, out bool hasState);
            result[runId] = (reason, hasState);
        }
        return result;
    }


    /// <summary>The shared logic behind <see cref="ExtendReason"/> and <see cref="ExtendReasons"/>, given a row already read from the database.</summary>
    private static string? ExtendReasonFromRow(ExtendRow? row, DateTime toDate, out bool hasState)
    {
        hasState = false;
        if (row == null)
            return "not found";
        if (row.Result != null && EmulatorDb.PendingResults.Contains(row.Result))
            return "this is a prepared run, not one that has run yet";
        if (row.FinishedAt == null)
            return "the run is still going";
        bool interrupted = row.Result != null && row.Result.StartsWith(EmulatorDb.InterruptedSavedPrefix, StringComparison.Ordinal);
        if (row.Result != "completed" && !interrupted)
            return $"the run did not complete ({row.Result})";
        if (!row.HasState)
            return null; // No state: QueueExtend replays the run's own period fresh, up to toDate.

        // The end date of the row instead of the moment in the state: both are written in one
        // transaction (EmulatorDb.WriteRunRow, SaveCheckpoint). A run that ended on a Stop is not
        // "completed" and was refused above. ContinueRunAsync checks the state itself when it starts.
        hasState = true;
        if (row.ToDate is DateTime end && toDate <= end)
            return $"the run already goes up to {end:yyyy-MM-dd}";
        return null;
    }


    /// <summary>
    /// The default end date of an extension: the day after the last whole day of the stored 1h candles of
    /// BTC (USDT, else USDC) on the active exchange - the end of the candles that are in. The end date of
    /// a run is exclusive, so that day itself is not replayed. Null when nothing can be read.
    /// </summary>
    public static DateTime? CandlesEnd()
    {
        try
        {
            Core.Model.CryptoExchange? exchange = GlobalData.ActiveExchange;
            if (exchange == null || !GlobalData.IntervalListPeriodName.TryGetValue("1h", out CryptoInterval? hour))
                return null;
            CryptoSymbol? btc = null;
            foreach (string quote in new[] { "USDT", "USDC" })
            {
                if (exchange.TryGetSymbolByPair("BTC" + quote, out btc))
                    break;
            }
            if (btc == null)
                return null;

            uint to = CandleTime.FromDateTime(DateTime.UtcNow).Minutes;
            uint from = to - 60u * 24 * 400;
            using CandleDatabase candles = new(exchange);
            candles.Open();
            List<CryptoCandle> found = CandleDatabase.LoadStoredCandlesInRange(candles.Connection, btc, hour, from, to);
            if (found.Count == 0)
                return null;
            // The close of the last hour, back to the start of that day: the days before it are whole
            DateTime lastClose = CandleTime.Epoch.AddMinutes(found[^1].OpenTime.Minutes + hour.Duration);
            return lastClose.Date;
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"Extend: the end of the candles could not be read ({ex.Message})");
            return null;
        }
    }


    private static RunData? Load(int runId)
    {
        using var database = new CryptoDatabase();
        database.Open();
        return Load(database, runId);
    }


    private static RunData? Load(CryptoDatabase database, int runId)
    {
        return database.Connection.QueryFirstOrDefault<RunData>(
            "select Id, Label, ConfigJson, SettingsJson, Result, FinishedAt from EmulatorRun where Id = @id", new { id = runId });
    }


    /// <summary>
    /// The full configuration and settings of run <paramref name="runId"/>, the same shape
    /// <see cref="EmulatorDb.StartRun"/> stores for any run and the run-config dialog edits - used to
    /// prefill that dialog from an existing run ("Configure like this…") and, with the dates and label
    /// tweaked, to prepare a draft/hold/queued row from it. Null with the reason when the run's own
    /// stored configuration cannot be read.
    /// </summary>
    public static string? LoadRunAsConfig(int runId, out EmulatorRunConfig? config, out string? settingsJson)
    {
        config = null;
        settingsJson = null;

        RunData? run = Load(runId);
        if (run == null)
            return $"run #{runId} does not exist";
        if (string.IsNullOrWhiteSpace(run.ConfigJson))
            return "the run has no stored run configuration";

        try
        {
            config = JsonSerializer.Deserialize<EmulatorRunConfig>(run.ConfigJson, ReadOptions);
        }
        catch (JsonException ex)
        {
            return $"the stored configuration cannot be read: {ex.Message}";
        }
        if (config == null)
            return "the stored configuration cannot be read";

        if (!string.IsNullOrWhiteSpace(run.Label))
            config.Description = run.Label.Trim();
        // A fresh start, not a continuation of whichever run this was copied from
        config.ExtendRunId = null;
        settingsJson = run.SettingsJson;
        return null;
    }


    /// <summary>
    /// The entry that repeats <paramref name="run"/>, or null with the reason why it cannot be repeated.
    /// </summary>
    private static string? BuildEntry(RunData run, out EmulatorQueueEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(run.SettingsJson))
            return "the run has no stored settings";
        if (string.IsNullOrWhiteSpace(run.ConfigJson))
            return "the run has no stored run configuration";

        JsonNode? settings;
        EmulatorRunConfig? config;
        try
        {
            settings = JsonNode.Parse(run.SettingsJson);
            config = JsonSerializer.Deserialize<EmulatorRunConfig>(run.ConfigJson, ReadOptions);
        }
        catch (JsonException ex)
        {
            return $"the stored settings cannot be read: {ex.Message}";
        }
        if (settings == null || config == null)
            return "the stored settings cannot be read";

        // The strategy lists of the snapshot say which strategies the run had, and which side was off.
        // More than one is fine, also another one per side (02-01-2027; refused before)
        List<string> signalLong = ReadList(settings["Signal"]?["Long"]?["Strategy"]);
        List<string> signalShort = ReadList(settings["Signal"]?["Short"]?["Strategy"]);
        List<string> tradingLong = ReadList(settings["Trading"]?["Long"]?["Strategy"]);
        List<string> tradingShort = ReadList(settings["Trading"]?["Short"]?["Strategy"]);
        List<string> names = QueueStrategies.Current([.. signalLong, .. signalShort, .. tradingLong, .. tradingShort]);
        if (names.Count == 0)
            return "the run has no strategy";

        List<string> unknown = QueueStrategies.Unregistered(names);
        if (unknown.Count > 0)
            return $"strategy \"{string.Join("\", \"", unknown)}\" is not registered in this build";
        string algorithm = string.Join(", ", names);

        bool longOn = signalLong.Count > 0 || tradingLong.Count > 0;
        bool shortOn = signalShort.Count > 0 || tradingShort.Count > 0;

        string label = string.IsNullOrWhiteSpace(run.Label) ? algorithm : run.Label.Trim();
        entry = new EmulatorQueueEntry
        {
            Description = $"{label} (RMK #{run.Id.ToString(CultureInfo.InvariantCulture)})",
            Algorithm = algorithm,
            SettingsFromRun = run.Id.ToString(CultureInfo.InvariantCulture),
            FromDate = config.FromDate,
            ToDate = config.ToDate,
            BaseInterval = string.IsNullOrWhiteSpace(config.BaseInterval) ? null : config.BaseInterval,
            CalculateBarometer = config.CalculateBarometer,
            // Only when the run booked funding: null keeps the default (off) for everything older
            Funding = config.BookFunding ? true : null,
            Long = longOn ? null : new EmulatorSideConfig { Enabled = false },
            Short = shortOn ? null : new EmulatorSideConfig { Enabled = false },
            Force = true,
        };
        return null;
    }


    private static List<string> ReadList(JsonNode? node)
    {
        if (node is not JsonArray array)
            return [];
        return array.Select(n => n?.GetValue<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList();
    }
}
