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
/// Writes a priority queue file that repeats runs of this session: one entry per run, starting from
/// the settings stored on that run (<see cref="EmulatorQueueEntry.SettingsFromRun"/>) with the coins,
/// period, base interval and barometer switch of its stored run configuration, and with Force so the
/// duplicate check does not skip it. Behind the "Run again" choice of the Results tab (24-11-2026).
/// Each entry also names the run it replaces (<see cref="EmulatorQueueEntry.ReplacesRun"/>), so the
/// original is deleted once the repeat has completed.
/// <para>
/// A queue file rather than a run started on the spot: the queue is what the emulator runs with
/// nobody watching, a run that is going cannot be interrupted, and the file name puts the repeats
/// before everything else in the folder (<see cref="EmulatorQueueFolder.PriorityPrefix"/>) - also
/// between two entries of a file that is already running.
/// </para>
/// </summary>
public static class EmulatorRerunQueue
{
    /// <summary>The outcome of <see cref="Write"/>.</summary>
    public sealed class Result
    {
        /// <summary>The file written, or null when none of the runs could be repeated.</summary>
        public string? FilePath { get; set; }

        /// <summary>The runs that went into the file.</summary>
        public List<int> Queued { get; } = [];

        /// <summary>The runs that could not be repeated, with the reason.</summary>
        public List<string> Skipped { get; } = [];
    }


    private sealed class RunData
    {
        public int Id { get; set; }
        public string? Label { get; set; }
        public string? ConfigJson { get; set; }
        public string? SettingsJson { get; set; }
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


    /// <summary>Builds the entries for <paramref name="runIds"/> and writes them to the Queue folder.</summary>
    public static Result Write(IReadOnlyList<int> runIds)
    {
        Result result = new();
        List<EmulatorQueueEntry> entries = [];

        foreach (int runId in runIds)
        {
            RunData? run = Load(runId);
            if (run == null)
            {
                result.Skipped.Add($"#{runId}: not found");
                continue;
            }

            string? reason = BuildEntry(run, out EmulatorQueueEntry? entry);
            if (entry == null)
            {
                result.Skipped.Add($"#{runId}: {reason}");
                continue;
            }
            entries.Add(entry);
            result.Queued.Add(runId);
        }

        if (entries.Count == 0)
            return result;

        string ids = string.Join("-", result.Queued.Take(5)) + (result.Queued.Count > 5 ? "-etc" : "");
        result.FilePath = WriteFile(entries, $"{EmulatorQueueFolder.PriorityPrefix}rmk-{DateTime.Now:yyyyMMdd-HHmmss}-{ids}");
        return result;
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

        for (int i = 0; i < runIds.Count; i++)
        {
            int runId = runIds[i];
            string? cannot = ExtendReason(runId, toDate, out bool hasState);
            RunData? run = cannot == null ? Load(runId) : null;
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
            config.Label = hasState
                ? $"{label} (run #{runIdText} extended to {toDate:yyyy-MM-dd})"
                : $"{label} (run #{runIdText} replayed fresh to {toDate:yyyy-MM-dd}, no stored state)";

            string configJson = JsonSerializer.Serialize(config, WriteOptions);
            // The run's OWN Id (14-12-2026): no second row, its own numbers are meant to be overwritten.
            EmulatorDb.SavePreparedRun(runId, config.Label, configJson, run.SettingsJson, EmulatorDb.QueuedResult, edge + i);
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
        full.Label = string.IsNullOrWhiteSpace(entry.Label)
            ? $"run #{runId.ToString(CultureInfo.InvariantCulture)} extended to {entry.ToDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : entry.Label;
        full.Extend = runId;
        full.ToDate = entry.ToDate;
        // Not a repeat: no replacing, and nothing to turn off in the file afterwards
        full.ReplacesRun = null;
        full.Force = false;
        return full;
    }


    /// <summary>
    /// Why run <paramref name="runId"/> cannot be extended to <paramref name="toDate"/>, or null when it
    /// can. <paramref name="hasState"/> says how: true goes on from the state stored at its end (a build
    /// from 12-12-2026 on); false (14-12-2026) means there is none, so it is a fresh full replay of the
    /// run's own period with <paramref name="toDate"/> as the new end instead - still "can be extended",
    /// just by a different route (<see cref="QueueExtend"/>).
    /// </summary>
    public static string? ExtendReason(int runId, DateTime toDate, out bool hasState)
    {
        hasState = false;
        try
        {
            using var database = new CryptoDatabase();
            database.Open();
            var row = database.Connection.QueryFirstOrDefault<(string? Result, DateTime? FinishedAt, string? State)>(
                "select Result, FinishedAt, RunStateJson from EmulatorRun where Id = @runId", new { runId });
            if (row == default)
                return "not found";
            if (row.Result != null && EmulatorDb.PendingResults.Contains(row.Result))
                return "this is a prepared run, not one that has run yet";
            if (row.FinishedAt == null)
                return "the run is still going";
            bool interrupted = row.Result != null && row.Result.StartsWith(EmulatorDb.InterruptedSavedPrefix, StringComparison.Ordinal);
            if (row.Result != "completed" && !interrupted)
                return $"the run did not complete ({row.Result})";
            if (string.IsNullOrEmpty(row.State))
                return null; // No state: QueueExtend replays the run's own period fresh, up to toDate.

            hasState = true;
            using RunStateRestore state = RunStateRestore.Parse(row.State);
            if (state.Stopped)
                return "the run ended on a Stop";
            if (toDate <= state.Time)
                return $"the run already goes up to {state.Time:yyyy-MM-dd}";
            return null;
        }
        catch (Exception ex)
        {
            return $"the stored state cannot be read: {ex.Message}";
        }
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


    private static string WriteFile(List<EmulatorQueueEntry> entries, string baseName)
    {
        string folder = EmulatorQueueFolder.Folder;
        Directory.CreateDirectory(folder);

        // A Debug emulator writes a file only a Debug emulator runs; a Release emulator one that both run
#if DEBUG
        string suffix = EmulatorQueueFolder.DebugOnlySuffix;
#else
        string suffix = ".json";
#endif
        //string ids = string.Join("-", result.Queued.Take(5)) + (result.Queued.Count > 5 ? "-etc" : "");
        //string baseName = $"{EmulatorQueueFolder.PriorityPrefix}rmk-{DateTime.Now:yyyyMMdd-HHmmss}-{ids}";
        string target = Path.Combine(folder, baseName + suffix);
        for (int i = 1; File.Exists(target); i++)
            target = Path.Combine(folder, $"{baseName}-{i}{suffix}");

        // Written next to it under another extension and then renamed, so the queue never reads half a file
        string temporary = target + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(entries, WriteOptions));
        File.Move(temporary, target);

        // The queue waits until a file has not been written to for a while, for files that are still
        // being edited by hand. This one is complete, so it may be picked up right away.
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow - EmulatorQueueFolder.SettleTime - TimeSpan.FromSeconds(1));

        //result.FilePath = target;
        //return result;
        return target;
    }


    private static RunData? Load(int runId)
    {
        using var database = new CryptoDatabase();
        database.Open();
        return database.Connection.QueryFirstOrDefault<RunData>(
            "select Id, Label, ConfigJson, SettingsJson from EmulatorRun where Id = @id", new { id = runId });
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
            config.Label = run.Label.Trim();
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

        // A queue run measures one strategy; the strategy lists of the snapshot say which one, and
        // which side was off
        List<string> signalLong = ReadList(settings["Signal"]?["Long"]?["Strategy"]);
        List<string> signalShort = ReadList(settings["Signal"]?["Short"]?["Strategy"]);
        List<string> tradingLong = ReadList(settings["Trading"]?["Long"]?["Strategy"]);
        List<string> tradingShort = ReadList(settings["Trading"]?["Short"]?["Strategy"]);
        List<string> names = signalLong.Concat(signalShort).Concat(tradingLong).Concat(tradingShort)
            .Select(PluginManager.CurrentName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count != 1)
            return names.Count == 0
                ? "the run has no strategy"
                : $"the run has {names.Count} strategies ({string.Join(", ", names)}), a queue entry measures one";

        string algorithm = names[0];
        AlgorithmDefinition? definition = RegisterAlgorithms.AlgorithmDefinitionList.Values
            .FirstOrDefault(a => a.Name.Equals(algorithm, StringComparison.OrdinalIgnoreCase));
        if (definition == null)
            return $"strategy \"{algorithm}\" is not registered in this build";

        bool longOn = signalLong.Count > 0 || tradingLong.Count > 0;
        bool shortOn = signalShort.Count > 0 || tradingShort.Count > 0;

        string label = string.IsNullOrWhiteSpace(run.Label) ? definition.Name : run.Label.Trim();
        entry = new EmulatorQueueEntry
        {
            Label = $"{label} (RMK #{run.Id.ToString(CultureInfo.InvariantCulture)})",
            Algorithm = definition.Name,
            SettingsFromRun = run.Id.ToString(CultureInfo.InvariantCulture),
            Symbols = config.Symbols is { Count: > 0 } ? [.. config.Symbols] : null,
            FromDate = config.FromDate,
            ToDate = config.ToDate,
            BaseInterval = string.IsNullOrWhiteSpace(config.BaseInterval) ? null : config.BaseInterval,
            CalculateBarometer = config.CalculateBarometer,
            // Only when the run booked funding: null keeps the default (off) for everything older
            Funding = config.BookFunding ? true : null,
            Long = longOn ? null : new EmulatorSideConfig { Enabled = false },
            Short = shortOn ? null : new EmulatorSideConfig { Enabled = false },
            Force = true,
            ReplacesRun = run.Id,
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
