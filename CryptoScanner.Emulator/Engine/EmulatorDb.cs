#if DEBUG
using CryptoScanner.Analyzers.Choch.Signal;
#endif
using CryptoScanner.Core.Const;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;


using Dapper;
using Dapper.Contrib.Extensions;

using System.Text.Json;
using System.Text.Json.Nodes;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Utility entry points for the emulator's own CryptoScanBot.db lifecycle.
///
/// The emulator runs in a separate data folder (set via the --folder command-line flag,
/// resolved by IPlatformService.GetDataDirectory). Database paths, settings files and cached
/// candle files are therefore physically separate from the live scanner — this class only
/// adds the run-bookkeeping on top of that isolation.
/// </summary>
public static partial class EmulatorDb
{
    // Reset() - delete CryptoScanBot.db and rebuild it - was removed on 31-10-2026: nothing called it,
    // and an unused entry that deletes the whole run database is a risk without a purpose.

    /// <summary>
    /// Clears the in-memory zone state (DLZ/FVG/SMC lists + DLZ swing-point admin) for the given
    /// symbols so a run starts from a blank in-memory slate.
    ///
    /// Stored zones are NO LONGER deleted here: each zone now carries its EmulatorRunId (set on insert)
    /// and <see cref="Zones.ZoneDlz.LoadZonesForSymbol"/> loads only the active run's zones. A fresh run
    /// has none yet, so it starts clean automatically and cannot inherit a previous run's already-closed
    /// zones (the look-ahead that made runs non-reproducible). Keeping prior runs' zones in the DB is
    /// exactly what lets the chart show a finished run's zones afterwards. The in-memory reset is still
    /// required: without it the first inline FVG/SMC scan (before the first DLZ reload) would still see
    /// last run's leftover in-memory zones from the same app session.
    /// <para>
    /// Correction 31-10-2026: the zones of earlier runs do not stay in the database in practice.
    /// <see cref="PurgeBeforeRun"/> drops the Zone table before every queue entry (the size of the
    /// database is the point of that purge), so after a queue only the zones of the last run are left
    /// for the chart. Not clearing them HERE is still right: per run they are told apart by EmulatorRunId.
    /// </para>
    /// </summary>
    public static void ClearZonesForSymbols(CryptoScanner.Core.Model.CryptoExchange exchange, IEnumerable<string> symbolNames)
    {
        foreach (string name in symbolNames)
        {
            // Config names may be bare pairs from before the product moved into the symbol name
            if (!exchange.TryGetSymbolByPair(name, out CryptoSymbol? symbol))
                continue;

            symbol.Data.ResetFvgData();
            symbol.Data.ResetDlzData();
            symbol.Data.ResetSmcData();
            // Full reset (incl. per-interval cached ZigZag indicators): a new run reusing this symbol
            // object must not inherit cached pivots/trend from a previous run, which may have replayed
            // a different period or used different settings (TrendType/UseHighLow/CandleCount).
            symbol.Data.ResetTrendDataAndCaches();
            // ...and the incremental zone-calculation cursors (FVG/SMC/DLZ) — a fresh run must do a
            // full historical rescan, not "continue" from a previous run's progress.
            symbol.Data.ResetZoneCalculationCursors();

            // Force ZoneThreadCalculate.CalculateZones to (re)load this symbol's zones from the DB
            // on its next drain instead of assuming the previous run's load is still valid.
            symbol.Data.ZonesLoaded = false;
            symbol.Data.ZonesLoadedRunId = null;
        }

#if DEBUG
        SignalChochLongBase.ResetDiagnosticLog();
#endif
    }


    /// <summary>
    /// Switches the emulator's main CryptoScanBot.db into a write-optimised mode for a run.
    /// <c>journal_mode=WAL</c> is PERSISTENT — SQLite stores it in the database file header — so this
    /// single call before the replay starts applies to every <see cref="CryptoDatabase"/> connection
    /// the run later opens (each <see cref="ThreadSaveObjects.Flush"/> opens its own), without any
    /// change to Core. WAL replaces the default DELETE journal's create-and-delete-per-transaction
    /// churn (plus an fsync per commit) with a single append-only log; a higher
    /// <c>wal_autocheckpoint</c> lets the many tiny per-tick flush transactions accumulate before
    /// SQLite checkpoints them back to the main file. Safe for an emulator run: a crash mid-run
    /// loses only that run's (reproducible) data, never the historical candles.
    /// </summary>
    public static void EnableFastWriteMode()
    {
        using var database = new CryptoDatabase();
        database.Open();
        database.Connection.Execute("PRAGMA journal_mode=WAL;");
        database.Connection.Execute("PRAGMA wal_autocheckpoint=10000;");
    }


    /// <summary>
    /// Inserts an EmulatorRun row and stores its id in
    /// <see cref="GlobalData.CurrentEmulatorRunId"/> so subsequent signals and positions are
    /// tagged with it. Call once at run start.
    /// <para>
    /// <paramref name="reuseRunId"/> (14-12-2026): a draft/hold/queued row prepared in advance goes on
    /// to become the real run under its OWN Id instead of a fresh one, so it keeps its place among the
    /// runs it was queued next to. Every column is overwritten, QueuePriority and Result included (both
    /// go back to null) - there is nothing on a row that never ran worth keeping once it does.
    /// </para>
    /// </summary>
    public static CryptoEmulatorRun StartRun(string configJson, DateTime fromDate, DateTime toDate,
        string label = "", string? settingsJson = null, string? gitSha = null,
        DateTime? buildStamp = null, int? reuseRunId = null)
    {
        using var database = new CryptoDatabase();
        database.Open();

        var run = new CryptoEmulatorRun
        {
            StartedAt = DateTime.UtcNow,
            Label = label,
            FromDate = fromDate,
            ToDate = toDate,
            // Stored flat: the indentation was a third of these two columns (JsonCompact).
            ConfigJson = JsonCompact.Flatten(configJson) ?? "",
            SettingsJson = JsonCompact.Flatten(settingsJson),
            GitSha = gitSha,
            BuildStamp = buildStamp,
        };
        if (reuseRunId is int id)
        {
            run.Id = id;
            database.Connection.Update(run);
        }
        else
        {
            run.Id = (int)database.Connection.Insert(run);
        }
        // The start capital, the asset-management switch and the quote coins for the Results grid
        database.Connection.Execute(EmulatorRunTable.FillDerivedSql + "where Id = @id", new { id = run.Id });

        StartNewRun(toDate);
        GlobalData.CurrentEmulatorRunId = run.Id;

        // Open a dedicated log file named after this run id, so every line produced during the run
        // lands in its own "<base> Run <id>.log" alongside the shared default/error/trace logs.
        ScannerLog.StartRunLog(run.Id);
        return run;
    }

    /// <summary>
    /// Marks the active run as finished — updates FinishedAt, Result and the
    /// signal/position counters — clears <see cref="GlobalData.CurrentEmulatorRunId"/> and puts
    /// the clock back on real time.
    /// </summary>
    public static void FinishRun(string result)
    {
        int? runId = GlobalData.CurrentEmulatorRunId;
        if (runId == null)
            return;

        using var database = new CryptoDatabase();
        database.Open();

        var run = database.Connection.Get<CryptoEmulatorRun>(runId.Value);
        // A run that went on from its stored state (an extension, or a resume after a crash) has its
        // own rules: its row only changes when it completed (12-12-2026)
        if (run != null && Continuing is Continuation continuation && continuation.RunId == run.Id)
            FinishContinuation(database, run, result, continuation);
        // Stopped after an interim state: the interim state stays and the part after it goes, as after
        // a crash, so the next start of the queue takes the run up again from there (12-12-2026)
        else if (run != null && result == "cancelled"
            && run.Result != null && run.Result.StartsWith(SavedUpToPrefix, StringComparison.Ordinal))
        {
            string savedUpTo = run.Result[SavedUpToPrefix.Length..];
            database.Connection.Execute("update EmulatorRun set Result = @result, FinishedAt = @now where Id = @id",
                new { result = InterruptedSavedPrefix + savedUpTo, now = DateTime.UtcNow, id = run.Id });
            GlobalData.AddTextToLogTab($"Run #{run.Id} stopped: kept as saved up to {savedUpTo}, the next start of the queue takes it up again from there");

            // Put it straight back on "queued" itself, to its own original end date (Marius, 27-12-2026:
            // a Stop must never mean starting over). The run's own ConfigJson still holds that end date -
            // nothing overwrites it except an Extend or a completed continuation - so it is read from there.
            if (JsonNode.Parse(run.ConfigJson ?? "{}") is JsonObject configObject
                && configObject["ToDate"] is JsonValue toDateValue && toDateValue.TryGetValue(out DateTime toDate))
                RequeueInterrupted(run.Id, toDate);
        }
        else if (run != null)
        {
            run.FinishedAt = DateTime.UtcNow;
            run.Result = result;
            // An interim state put its date on the row; the run went to its own end date
            if (runTarget is DateTime target)
                run.ToDate = target;
            //ComputeRunStats(database, run);
            //database.Connection.Update(run);
            //ReportCapitalCheck(database, run);
            // The positions and the capital line of the run come from memory (RunStore) since 11-12-2026
            RunData data = StepTiming.Measure("finish run, read the result", () => LoadRunData(database, run.Id));
            StepTiming.Measure("finish run, totals", () => ComputeRunStats(run, data));
            //StepTiming.Measure("finish run, write the run row", () => database.Connection.Update(run));
            // With the market state and the stored state in one transaction since 12-12-2026
            WriteRunRow(database, run);
            //ReportCapitalCheck(data.Positions, run);
            StepTiming.Measure("finish run, capital check", () => ReportCapitalCheck(data.Closed.CapitalCheckPositions(data.Open), run));
        }
        // Whatever the run left in memory, also after a run that failed before its end
        RunStore.Clear();
        ClearContinuation();

        GlobalData.CurrentEmulatorRunId = null;

        // Put the clock back on real time. The replay parks it on the moment it last replayed and
        // nothing moved it back, so everything that happened between two runs saw the end of the
        // previous run as "now". "Fetch candles" is what suffered: ZoneCandleEngine will not ask an
        // exchange for candles beyond the clock (they would be in the future), so after a run it
        // could no longer synchronise past that run's end date - the gap between the last run and
        // today stayed empty however often the button was pressed, until the emulator was restarted.
        if (GlobalData.Clock is EmulatorClock clock)
            clock.UtcNow = DateTime.UtcNow;

        // Release the position-check handler's reused DB connection so the file is not left locked
        // (a Reset deletes it, which fails on Windows while a handle is open). Reopened next run.
        // (Reset itself was removed on 31-10-2026; releasing the connection still keeps the file free.)
        GlobalData.ThreadCheckPosition?.CloseEmulatorConnection();

        // Fold the write-ahead log back into the database, now that this run's connections are
        // closed. WAL keeps every change in a side file until a checkpoint moves it into the
        // database itself, and the automatic one only runs when nothing is reading at that moment -
        // during a batch there almost always is, so it kept being skipped and the side file grew
        // for the whole batch. Measured on 02-09-2026: 721 MB after four runs, all of it folded
        // back in one go when the window was closed, which is the minutes-long wait that looked
        // like the emulator ignoring the Stop button. Per run it is the same work spread out.
        CheckpointWal(database);

        // Close the per-run log file opened in StartRun; subsequent lines go only to the shared logs.
        ScannerLog.StopRunLog();
    }


    /// <summary>
    /// The result a run gets when the emulator found it unfinished at startup, see <see cref="MarkInterruptedRuns"/>.
    /// </summary>
    public const string InterruptedResult = "failed: emulator was restarted";


    /// <summary>Result of a row still being put together in the run-config dialog - not released yet.</summary>
    public const string DraftResult = "draft";

    /// <summary>Result of a row parked on purpose: ready-ish, but deliberately not released yet.</summary>
    public const string HoldResult = "hold";

    /// <summary>Result of a row released and waiting its turn - picked up in <see cref="CryptoEmulatorRun.QueuePriority"/> order.</summary>
    public const string QueuedResult = "queued";

    /// <summary>The three results above: a row with FinishedAt null for this reason, not because it crashed.</summary>
    public static readonly string[] PendingResults = [DraftResult, HoldResult, QueuedResult];


    /// <summary>
    /// Closes the runs that an earlier emulator process left without FinishedAt (31-10-2026). Called
    /// once at startup, before any run of this process can exist.
    /// <para>
    /// Only <see cref="FinishRun"/> ever sets FinishedAt, so a run whose process crashed or was killed
    /// stayed "running" for ever: the Results grid showed an ever longer duration, RecalculateRuns and
    /// SaveRunningStats skip such a row, and when it had positions but no digest yet (a crash within
    /// the first 15 seconds) <see cref="PurgeBeforeRun"/> refused to clear anything again.
    /// </para>
    /// <para>
    /// The run gets FinishedAt (now) and <see cref="InterruptedResult"/>, and its aggregates and position
    /// digest are computed from whatever it left in the tables, which also ends the purge refusal.
    /// Nothing is deleted. Only done while this process holds the data folder (DataFolderLock): then no
    /// other emulator can be running a run in this database.
    /// </para>
    /// </summary>
    public static int MarkInterruptedRuns()
    {
        try
        {
            if (!DataFolderLock.TryAcquire(GlobalData.AppDataFolder))
            {
                GlobalData.AddTextToLogTab("Unfinished runs: not checked, the data folder is in use by another process");
                return 0;
            }

            using var database = new CryptoDatabase();
            database.Open();

            //List<int> ids = database.Connection.Query<int>("select Id from EmulatorRun where FinishedAt is null").AsList();
            // Without the prepared rows (30-12-2026): the loop reads the whole row, megabytes for an
            // extended run, only to skip it - and there can be a thousand of them waiting
            List<int> ids = database.Connection.Query<int>(
                "select Id from EmulatorRun where FinishedAt is null and (Result is null or Result not in @pending)",
                new { pending = PendingResults }).AsList();
            int marked = 0;
            foreach (int id in ids)
            {
                var run = database.Connection.Get<CryptoEmulatorRun>(id);
                if (run == null || run.FinishedAt != null)
                    continue;

                // A prepared run (draft/hold/queued) has FinishedAt null because it never started, not
                // because it crashed - left exactly as it is, it is still waiting its turn.
                if (run.Result != null && PendingResults.Contains(run.Result))
                    continue;

                // A run that had stored an interim state keeps its numbers up to there; the queue entry
                // takes it up again from that state (12-12-2026)
                if (run.Result != null && run.Result.StartsWith(SavedUpToPrefix, StringComparison.Ordinal))
                {
                    string savedUpTo = run.Result[SavedUpToPrefix.Length..];
                    database.Connection.Execute("update EmulatorRun set Result = @result, FinishedAt = @now where Id = @id",
                        new { result = InterruptedSavedPrefix + savedUpTo, now = DateTime.UtcNow, id });
                    marked++;
                    GlobalData.AddTextToLogTab($"Unfinished run #{id} \"{run.Label}\" was saved up to {savedUpTo}: " +
                        "marked as interrupted, its queue entry goes on from there");
                    continue;
                }

                run.FinishedAt = DateTime.UtcNow;
                run.Result = InterruptedResult;
                try
                {
                    ComputeRunStats(database, run);
                }
                catch (Exception error)
                {
                    // The numbers are a bonus here, closing the run is the point
                    GlobalData.AddTextToLogTab($"Unfinished run #{id}: computing its numbers failed ({error.Message})");
                }
                database.Connection.Update(run);
                marked++;
                GlobalData.AddTextToLogTab($"Unfinished run #{id} \"{run.Label}\" (started {run.StartedAt:yyyy-MM-dd HH:mm} UTC) " +
                    $"marked as \"{InterruptedResult}\"");
            }
            return marked;
        }
        catch (Exception error)
        {
            // Never a reason to stop the emulator from starting
            GlobalData.AddTextToLogTab($"Unfinished runs: check failed ({error.Message})");
            return 0;
        }
    }


    // Written back without escaping every non-ASCII character, so a label like "1m → 5m" stays readable
    private static readonly JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };


    /// <summary>
    /// Writes (or updates, when <paramref name="runId"/> is given) a prepared EmulatorRun row: a run
    /// that is being put together or waiting its turn, not one that has actually run. ConfigJson is the
    /// same shape StartRun stores for a real run (EmulatorRunConfig, serialized) and SettingsJson the
    /// same full settings snapshot - nothing special for a "queue" shape, so running it later needs no
    /// translation. <paramref name="result"/> is one of DraftResult/HoldResult/QueuedResult.
    /// <para>
    /// <paramref name="runId"/> may also be a run that actually ran (an "Extend to…" queued directly
    /// onto its own row, 14-12-2026): its own numbers are meant to be overwritten once it runs again,
    /// same as any run that is re-measured, so this does not go through Dapper.Contrib's whole-row
    /// Update - a plain object only carries the columns above, and would wipe every other column
    /// (RunStateJson, MarketStateJson, …) to their CLR default. A partial UPDATE instead, naming only
    /// the columns a prepared row needs, leaves RunStateJson/MarketStateJson as they were, so an
    /// extension with stored state can still go on from it once this queued row is picked up again.
    /// FinishedAt is cleared either way - the row is not finished until it runs (again).
    /// </para>
    /// </summary>
    public static int SavePreparedRun(int? runId, string label, string configJson, string? settingsJson,
        string result, int? priority)
    {
        using var database = new CryptoDatabase();
        database.Open();

        EmulatorRunConfig? parsed = JsonSerializer.Deserialize<EmulatorRunConfig>(configJson, RelaxedJson);
        DateTime fromDate = parsed?.FromDate ?? default;
        DateTime toDate = parsed?.ToDate ?? default;
        string flatConfig = JsonCompact.Flatten(configJson) ?? "";
        string? flatSettings = JsonCompact.Flatten(settingsJson);
        // A prepared row has not started - StartedAt is only meaningful once it really does
        // (EmulatorDb.StartRun overwrites it then). Until that, it is simply when this was saved,
        // so the Results grid can still sort it in among the runs it was prepared next to.
        DateTime startedAt = DateTime.UtcNow;

        int id;
        if (runId is int existingId)
        {
            id = existingId;
            database.Connection.Execute(
                "update EmulatorRun set StartedAt = @startedAt, Label = @label, FromDate = @fromDate, " +
                "ToDate = @toDate, ConfigJson = @configJson, SettingsJson = @settingsJson, Result = @result, " +
                "QueuePriority = @priority, FinishedAt = null where Id = @id",
                new
                {
                    startedAt,
                    label,
                    fromDate,
                    toDate,
                    configJson = flatConfig,
                    settingsJson = flatSettings,
                    result,
                    priority,
                    id,
                });
        }
        else
        {
            var run = new CryptoEmulatorRun
            {
                StartedAt = startedAt,
                Label = label,
                FromDate = fromDate,
                ToDate = toDate,
                ConfigJson = flatConfig,
                SettingsJson = flatSettings,
                Result = result,
                QueuePriority = priority,
            };
            id = (int)database.Connection.Insert(run);
        }
        database.Connection.Execute(EmulatorRunTable.FillDerivedSql + "where Id = @id", new { id });
        return id;
    }


    /// <summary>
    /// Puts a prepared row (draft/hold/queued) in a different status and/or priority, without touching
    /// anything else on it. Null priority leaves the stored one as it is; pass 0 to clear it instead.
    /// </summary>
    public static void SetQueueStatus(int runId, string result, int? priority)
    {
        using var database = new CryptoDatabase();
        database.Open();
        if (priority is int p)
            database.Connection.Execute("update EmulatorRun set Result = @result, QueuePriority = @p where Id = @id",
                new { result, p, id = runId });
        else
            database.Connection.Execute("update EmulatorRun set Result = @result where Id = @id",
                new { result, id = runId });
    }


    /// <summary>
    /// <see cref="SetQueueStatus"/> for a whole selection (30-12-2026), over one connection. With a
    /// <paramref name="firstPriority"/> the rows get that priority and up, in the order given; null
    /// leaves the priorities alone. Returns how many rows changed.
    /// <para>
    /// Only rows that are still prepared (draft/hold/queued) change: this runs beside the queue, which
    /// may have started one of them in the meantime. Each row is its own transaction on purpose: SQLite
    /// rewrites the whole row, a megabyte or more with its positions, and one transaction over a large
    /// selection would keep the write lock longer than a running replay waits for it (busy_timeout).
    /// </para>
    /// </summary>
    public static int SetQueueStatuses(IReadOnlyList<int> runIds, string result, int? firstPriority)
    {
        using var database = new CryptoDatabase();
        database.Open();
        int changed = 0;
        for (int i = 0; i < runIds.Count; i++)
        {
            if (firstPriority is int first)
                changed += database.Connection.Execute(
                    "update EmulatorRun set Result = @result, QueuePriority = @p where Id = @id and Result in @pending",
                    new { result, p = first + i, id = runIds[i], pending = PendingResults });
            else
                changed += database.Connection.Execute(
                    "update EmulatorRun set Result = @result where Id = @id and Result in @pending and Result <> @result",
                    new { result, id = runIds[i], pending = PendingResults });
        }
        return changed;
    }


    /// <summary>
    /// Puts a queued run on hold when it turns out it cannot go on from its stored state, so the queue
    /// does not pick the same row again and again. A row that is not queued is left alone.
    /// </summary>
    internal static void HoldIfQueued(int runId)
    {
        using var database = new CryptoDatabase();
        database.Open();
        database.Connection.Execute("update EmulatorRun set Result = @hold where Id = @runId and Result = @queued",
            new { hold = HoldResult, runId, queued = QueuedResult });
    }


    /// <summary>
    /// Queues an existing run on its own row with a new end date ("Extend to…", 30-12-2026): the part of
    /// <see cref="SavePreparedRun"/> an extension needs, in one update. The settings and the coins stay
    /// the same, so the settings snapshot and the derived columns are not written again.
    /// </summary>
    internal static void QueueExistingRun(CryptoDatabase database, int runId, EmulatorRunConfig config, string configJson, int priority)
    {
        database.Connection.Execute(
            "update EmulatorRun set StartedAt = @startedAt, Label = @label, FromDate = @fromDate, ToDate = @toDate, " +
            "ConfigJson = @configJson, Result = @result, QueuePriority = @priority, FinishedAt = null where Id = @runId",
            new
            {
                startedAt = DateTime.UtcNow,
                label = config.Description,
                fromDate = config.FromDate,
                toDate = config.ToDate,
                configJson = JsonCompact.Flatten(configJson) ?? "",
                result = QueuedResult,
                priority,
                runId,
            });
    }


    /// <summary>
    /// The prepared row with the lowest QueuePriority whose Result is "queued" (<see cref="QueuedResult"/>),
    /// or null when none is waiting. Draft and Hold rows are never picked up on their own - only
    /// releasing one (moving it to "queued") puts it in line.
    /// </summary>
    public static CryptoEmulatorRun? LoadNextQueuedRow()
    {
        using var database = new CryptoDatabase();
        database.Open();
        int? id = database.Connection.QueryFirstOrDefault<int?>(
            "select Id from EmulatorRun where Result = @result order by coalesce(QueuePriority, 2147483647), Id",
            new { result = QueuedResult });
        return id is int rowId ? database.Connection.Get<CryptoEmulatorRun>(rowId) : null;
    }


    /// <summary>
    /// The priority a newly released row gets to go LAST in line: one past the highest QueuePriority
    /// among the rows already queued, or 0 when none are.
    /// </summary>
    public static int NextQueuePriority()
    {
        using var database = new CryptoDatabase();
        database.Open();
        return (database.Connection.ExecuteScalar<int?>(
            "select max(QueuePriority) from EmulatorRun where Result = @result", new { result = QueuedResult }) ?? -1) + 1;
    }


    /// <summary>The prepared rows (draft/hold/queued), lowest QueuePriority first, for the "pending runs" grid.</summary>
    public static List<CryptoEmulatorRun> LoadPreparedRuns()
    {
        using var database = new CryptoDatabase();
        database.Open();
        List<int> ids = database.Connection.Query<int>(
            "select Id from EmulatorRun where Result in @results order by coalesce(QueuePriority, 2147483647), Id",
            new { results = PendingResults }).AsList();
        return [.. ids.Select(id => database.Connection.Get<CryptoEmulatorRun>(id)).Where(r => r != null)!];
    }


    /// <summary>Where a selection of queued rows moves to, among the other rows queued.</summary>
    public enum QueueMove { Top, Up, Down, Bottom }


    /// <summary>
    /// Re-orders the rows named in <paramref name="runIds"/> (their own relative order kept) among
    /// every row with Result "queued" - to the very top or bottom, or one step up or down - then
    /// renumbers EVERY queued row's QueuePriority 0, 1, 2, … in the new order, so gaps never pile up
    /// from repeated moves. A row not itself "queued" (e.g. a draft or hold selected by mistake) is
    /// ignored; it has no place in this list to move.
    /// </summary>
    public static void MoveQueued(IReadOnlyList<int> runIds, QueueMove move)
    {
        if (runIds.Count == 0)
            return;

        using var database = new CryptoDatabase();
        database.Open();
        List<int> all = database.Connection.Query<int>(
            "select Id from EmulatorRun where Result = @result order by coalesce(QueuePriority, 2147483647), Id",
            new { result = QueuedResult }).AsList();

        HashSet<int> moving = [.. runIds];
        moving.IntersectWith(all);
        if (moving.Count == 0)
            return;

        List<int> ordered = move switch
        {
            QueueMove.Top => [.. all.Where(moving.Contains), .. all.Where(id => !moving.Contains(id))],
            QueueMove.Bottom => [.. all.Where(id => !moving.Contains(id)), .. all.Where(moving.Contains)],
            QueueMove.Up => StepOnce(all, moving, up: true),
            QueueMove.Down => StepOnce(all, moving, up: false),
            _ => all,
        };

        using var transaction = database.BeginTransaction();
        for (int i = 0; i < ordered.Count; i++)
            database.Connection.Execute("update EmulatorRun set QueuePriority = @p where Id = @id", new { p = i, id = ordered[i] }, transaction);
        transaction.Commit();
    }


    /// <summary>Moves every id in <paramref name="moving"/> one slot up or down, past at most one row that is not moving.</summary>
    private static List<int> StepOnce(List<int> all, HashSet<int> moving, bool up)
    {
        List<int> list = [.. all];
        if (up)
        {
            for (int i = 1; i < list.Count; i++)
                if (moving.Contains(list[i]) && !moving.Contains(list[i - 1]))
                    (list[i - 1], list[i]) = (list[i], list[i - 1]);
        }
        else
        {
            for (int i = list.Count - 2; i >= 0; i--)
                if (moving.Contains(list[i]) && !moving.Contains(list[i + 1]))
                    (list[i], list[i + 1]) = (list[i + 1], list[i]);
        }
        return list;
    }


    /// <summary>
    /// Puts <paramref name="exchangeName"/> in the stored run configuration (ConfigJson) of the active
    /// run. ReplayRunner calls it when the run configuration names another exchange than the active
    /// one it replays on (31-10-2026), so the run row and its checksum name the exchange that was
    /// really replayed. Never throws: a run is not stopped for this.
    /// </summary>
    public static void CorrectRunExchangeName(string exchangeName)
    {
        int? runId = GlobalData.CurrentEmulatorRunId;
        if (runId == null)
            return;

        try
        {
            using var database = new CryptoDatabase();
            database.Open();

            string? configJson = database.Connection.ExecuteScalar<string?>(
                "select ConfigJson from EmulatorRun where Id = @id", new { id = runId.Value });
            if (string.IsNullOrWhiteSpace(configJson) || System.Text.Json.Nodes.JsonNode.Parse(configJson) is not System.Text.Json.Nodes.JsonObject config)
                return;

            config["ExchangeName"] = exchangeName;
            database.Connection.Execute("update EmulatorRun set ConfigJson = @configJson where Id = @id",
                new { configJson = config.ToJsonString(RelaxedJson), id = runId.Value });
        }
        catch (Exception error)
        {
            GlobalData.AddTextToLogTab($"Run #{runId}: storing the exchange name failed ({error.Message})");
        }
    }


    /// <summary>
    /// Writes the interim aggregates of the active run to its row, so the Results grid can show them
    /// while the run is going. Called by the replay loop itself (ReplayRunner), between two minutes,
    /// when that minute has been flushed - the loop is the only writer of the row during a run and
    /// FinishRun comes after the loop, so the two can never overwrite each other. That used to be a
    /// timer in the Results grid on another thread, and its stale copy of the row cleared the
    /// FinishedAt and Result of run 726 on 26-10-2026.
    /// </summary>
    /// <para>
    /// Since 12-12-2026 the numbers stay in memory instead (<see cref="UpdateLiveRun"/>): the run row
    /// only changes as a whole, together with its stored state, so a crash never leaves half of it.
    /// </para>
    public static void SaveRunningStats()
    {
        //int? runId = GlobalData.CurrentEmulatorRunId;
        //if (runId == null)
        //    return;
        //
        //using var database = new CryptoDatabase();
        //database.Open();
        //
        //var run = database.Connection.Get<CryptoEmulatorRun>(runId.Value);
        //if (run != null && run.FinishedAt == null && ComputeRunStats(database, run))
        //    database.Connection.Update(run);
        UpdateLiveRun();
    }


    /// <summary>
    /// Moves the write-ahead log into the database file and empties it, and says in the log what
    /// that cost and how much was folded back.
    /// <para>
    /// TRUNCATE rather than PASSIVE: passive leaves the file at whatever size it reached, and the
    /// size is the whole point. It waits for readers, so it belongs after the run's own connections
    /// have been released - a checkpoint that cannot get the file to itself quietly does nothing.
    /// </para>
    /// <para>
    /// Never throws. A checkpoint that fails costs disk space and a slower shutdown; it is not a
    /// reason to fail a run that has already been written away.
    /// </para>
    /// </summary>
    private static void CheckpointWal(CryptoDatabase database)
    {
        try
        {
            // On the connection this method was handed rather than one of its own. A second
            // connection would be a second reader, and TRUNCATE waits for readers - so it would be
            // waiting for us.
            //
            // The path the connection actually resolved to, rather than one rebuilt from
            // AppDataFolder here - the two can drift, and then the sizes below describe another file.
            string wal = database.Connection.DataSource + "-wal";
            long before = File.Exists(wal) ? new FileInfo(wal).Length : 0;
            if (before == 0)
                return;

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            database.Connection.Execute("PRAGMA wal_checkpoint(TRUNCATE);");
            stopwatch.Stop();

            long after = File.Exists(wal) ? new FileInfo(wal).Length : 0;
            GlobalData.AddTextToLogTab($"WAL checkpoint: {before / (1024 * 1024)} MB folded back in "
                + $"{stopwatch.Elapsed.TotalSeconds:F1}s, {after / (1024 * 1024)} MB left");
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"WAL checkpoint FAILED: {ex.Message}");
        }
    }


    /// <summary>
    /// Writes the result of <see cref="CapitalCheck"/> for a finished run to the log: one line when
    /// every quote coin stayed within its capital, an error line per quote coin that did not. Only
    /// for runs with asset management on - without it the capital bounds nothing by design. Run
    /// once at the end of a run, not from the live refresh, which recomputes every 20 seconds.
    /// </summary>
    private static void ReportCapitalCheck(IEnumerable<CapitalCheck.Position> runPositions, CryptoEmulatorRun run)
    {
        try
        {
            //using JsonDocument config = JsonDocument.Parse(string.IsNullOrWhiteSpace(run.ConfigJson) ? "{}" : run.ConfigJson);
            //JsonElement root = config.RootElement;
            //if (!root.TryGetProperty("UseAssetManagement", out JsonElement useAssets) || useAssets.ValueKind != JsonValueKind.True)
            //    return;
            //decimal startCapital = root.TryGetProperty("StartCapital", out JsonElement capital) && capital.TryGetDecimal(out decimal value) && value > 0
            //    ? value : PaperAssets.DefaultStartCapital;

            // Since 26-10-2026 the switch and the start capital are settings, so both are read from the
            // settings snapshot of the run (the switch was always copied in there as well). The start
            // capital may differ per quote coin: it is the Default column of Paper assets.
            SettingsBasic? settings = string.IsNullOrWhiteSpace(run.SettingsJson) ? null
                : JsonSerializer.Deserialize<SettingsBasic>(run.SettingsJson, Core.Json.JsonTools.DeSerializerOptions);
            if (settings == null || !settings.Trading.UseAssetManagement)
                return;
            Func<string, decimal> startCapital = EmulatorStartCapital.PerQuote(run.ConfigJson, settings);

            //var positions = database.Connection.Query<CapitalRow>(
            //    "select s.Quote as Quote, p.CreateTime as Open, p.CloseTime as Close, " +
            //    "       CAST(p.Invested as REAL) as Invested, CAST(p.Profit as REAL) as Profit " +
            //    "from position p join symbol s on s.Id = p.SymbolId " +
            //    "where p.EmulatorRunId = @id and CAST(p.Invested as REAL) > 0", new { id = run.Id })
            //    .Select(r => new CapitalCheck.Position(r.Quote ?? "", r.Open, r.Close, (decimal)r.Invested, (decimal)(r.Profit ?? 0.0)));
            //var positions = runPositions
            //    .Where(p => p.Invested > 0 && p.Quote != null)
            //    .Select(p => new CapitalCheck.Position(p.Quote!, p.CreateTime, p.CloseTime, p.Invested!.Value, p.Profit ?? 0m));
            // The positions with money in them come counted along with the run since 12-12-2026 (RunTally)
            var positions = runPositions;

            List<CapitalCheck.Breach> breaches = CapitalCheck.Find(positions, startCapital);
            if (breaches.Count == 0)
            {
                GlobalData.AddTextToLogTab($"Capital check run #{run.Id}: every quote coin stayed within its capital (Paper assets, column Default)");
                return;
            }
            foreach (CapitalCheck.Breach b in breaches)
                GlobalData.AddErrorToLogTab($"Capital check run #{run.Id}: {b.Quote} held {b.Committed.ToString0()} in open positions "
                    + $"on {b.Moment:yyyy-MM-dd HH:mm} while only {b.Available.ToString0()} was available - the asset checks let "
                    + "through more than the account had, so this run's result is not reachable with its capital");
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"Capital check run #{run.Id} failed: {ex.Message}");
        }
    }

    //private sealed class CapitalRow
    //{
    //    public string? Quote { get; set; }
    //    public DateTime Open { get; set; }
    //    public DateTime? Close { get; set; }
    //    public double Invested { get; set; }
    //    public double? Profit { get; set; }
    //}


    /// <summary>
    /// Whether a run's aggregates may be recomputed from the position table.
    ///
    /// <para>
    /// No, when the table holds no positions for it while the run row says it had some: those
    /// positions were archived away, and the counters and summary on the row ARE the run now.
    /// Recomputing would replace them with zeros and destroy the only record that is left. Session0
    /// is the whole argument - 6.366 runs of stored aggregates and an empty Position table, so one
    /// press of Recalculate would wipe out every result in it.
    /// </para>
    /// <para>
    /// A run that genuinely traded nothing (a zone strategy with an empty interval list, say) has a
    /// stored count of zero as well, so it loses nothing by being skipped.
    /// </para>
    /// </summary>
    internal static bool CanRecalculate(int positionsInTable, int storedPositionCount) =>
        positionsInTable > 0 || storedPositionCount <= 0;


    /// <summary>
    /// Fills a run's stored aggregates from its current signals and positions: signal/position
    /// counts, the open/won/lost/timeout split, and the realised Profit and Invested totals over the
    /// CLOSED positions. Profit/Invested are stored as TEXT (decimal), so they are CAST to REAL for the
    /// numeric comparison and SUM. Caller is responsible for persisting the run (Update).
    ///
    /// <para>Returns false and changes nothing when the run's positions are gone; see
    /// <see cref="CanRecalculate"/>.</para>
    /// </summary>
    private static bool ComputeRunStats(CryptoDatabase database, CryptoEmulatorRun run) =>
        ComputeRunStats(run, LoadRunData(database, run.Id));


    /// <summary>
    /// What the totals of a run are computed from: its positions, its number of signals and its capital
    /// line. From memory for the run the emulator holds (RunStore: the run of right now, or the one that
    /// just ended), from the tables for an older run.
    /// </summary>
    //internal sealed record RunData(List<RunPosition> Positions, int SignalCount,
    //    List<AssetSnapshotTools.AssetSnapshotDay> Days, bool FromTables);
    // Since 12-12-2026 the closed positions arrive counted (RunTally) and only the open ones as lines
    internal sealed record RunData(RunTally Closed, List<RunPosition> Open, int SignalCount,
        List<AssetSnapshotTools.AssetSnapshotDay> Days, bool FromTables)
    {
        /// <summary>Every position: the counted ones and the lines.</summary>
        public int PositionCount => Closed.Count + Open.Count;
    }


    internal static RunData LoadRunData(CryptoDatabase database, int runId)
    {
        RunStore.RunResult? memory = RunStore.TakeResult(runId);
        if (memory != null)
            return new RunData(memory.Closed, memory.Open, memory.SignalCount,
                AssetSnapshotTools.DailyTotals(memory.Snapshots, memory.Adjustments), FromTables: false);

        // Because we delete the signals afterwards (db gets way to large)
        int signals = database.Connection.ExecuteScalar<int>(
            "select count(*) from signal where EmulatorRunId = @id", new { id = runId });
        (RunTally closed, List<RunPosition> open) = RunTally.Of(RunPosition.Load(database, runId));
        return new RunData(closed, open, signals, AssetSnapshotTools.LoadDailyTotals(runId), FromTables: true);
    }


    /// <summary>
    /// Fills a run's stored aggregates from its signals and positions (<see cref="RunStatistics"/>).
    /// Caller is responsible for persisting the run (Update).
    ///
    /// <para>Returns false and changes nothing when the run's positions are gone from the tables; see
    /// <see cref="CanRecalculate"/>. A run held in memory always has its positions.</para>
    /// </summary>
    private static bool ComputeRunStats(CryptoEmulatorRun run, RunData data)
    {
        if (data.FromTables && !CanRecalculate(data.PositionCount, run.PositionCount))
            return false;

        RunStatistics.Apply(run, data.Closed, data.Open, data.SignalCount, data.Days);
        return true;
    }


    // Until 11-12-2026, the same in SQL on the tables:
    //private static bool ComputeRunStats(CryptoDatabase database, CryptoEmulatorRun run)
    //{
    //    int id = run.Id;
    //    int timeoutStatus = (int)CryptoPositionStatus.Timeout;
    //    int cancelledStatus = (int)CryptoPositionStatus.Cancelled;

    //    int positions = database.Connection.ExecuteScalar<int>(
    //        "select count(*) from position where EmulatorRunId = @id", new { id });
    //    if (!CanRecalculate(positions, run.PositionCount))
    //        return false;

    //    // Because we delete the signals afterwards (db gets way to large)
    //    int count = database.Connection.ExecuteScalar<int>(
    //        "select count(*) from signal where EmulatorRunId = @id", new { id });
    //    if (count > 0)
    //        run.SignalCount = count;
    //    run.PositionCount = positions;

    //    // Outcome split. Open = no CloseTime yet. Timeout = the entry order never filled (status
    //    // Timeout) — it never became a real trade, so it is excluded from Won/Lost and counted on its
    //    // own. Cancelled = replaced by a newer signal before filling. The remaining closed positions
    //    // are won/lost on their realised Profit.
    //    run.PositionsOpen = database.Connection.ExecuteScalar<int>(
    //        "select count(*) from position where EmulatorRunId = @id and CloseTime is null", new { id });
    //    run.PositionsTimeout = database.Connection.ExecuteScalar<int>(
    //        "select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status = @timeoutStatus", new { id, timeoutStatus });
    //    run.PositionsCancelled = database.Connection.ExecuteScalar<int>(
    //        "select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status = @cancelledStatus", new { id, cancelledStatus });
    //    // Expired = closed at market because the maximum duration ran out. A real trade, so it stays in
    //    // Won/Lost below; counted apart to show how many positions the deadline closed.
    //    int expiredStatus = (int)CryptoPositionStatus.Expired;
    //    run.PositionsExpired = database.Connection.ExecuteScalar<int>(
    //        "select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status = @expiredStatus", new { id, expiredStatus });
    //    run.PositionsWon = database.Connection.ExecuteScalar<int>(
    //        "select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status not in (@timeoutStatus, @cancelledStatus) and CAST(Profit as REAL) > 0", new { id, timeoutStatus, cancelledStatus });
    //    run.PositionsLost = database.Connection.ExecuteScalar<int>(
    //        "select count(*) from position where EmulatorRunId = @id and CloseTime is not null and Status not in (@timeoutStatus, @cancelledStatus) and (Profit is null or CAST(Profit as REAL) <= 0)", new { id, timeoutStatus, cancelledStatus });

    //    double profit = database.Connection.ExecuteScalar<double?>(
    //        "select sum(CAST(Profit as REAL)) from position where EmulatorRunId = @id and CloseTime is not null", new { id }) ?? 0.0;
    //    run.Profit = (decimal)profit;

    //    // Total invested capital of the closed positions (same scope as Profit), so the Results grid
    //    // can show the total return as a percentage: 100 * Profit / Invested.
    //    double invested = database.Connection.ExecuteScalar<double?>(
    //        "select sum(CAST(Invested as REAL)) from position where EmulatorRunId = @id and CloseTime is not null", new { id }) ?? 0.0;
    //    run.Invested = (decimal)invested;

    //    ComputeRunSummary(database, run);
    //    return true;
    //}


    /// <summary>
    /// Fills the part of the run row that is DERIVED from its positions and therefore has to be
    /// computed while they are still there: peak capital and peak position count, the long/short
    /// split, the average winner and loser, the position durations, and the DCA breakdown.
    ///
    /// <para>
    /// Everything here is scoped to the positions that actually put money to work: closed, and with
    /// a positive Invested. A cancelled or timed-out entry never became a trade and would otherwise
    /// drag every average towards zero.
    /// </para>
    /// </summary>
    /// <summary>
    /// The largest fall from a running high, in percent of that high, over a capital series in date
    /// order. A series that only ever rises gives 0; 100, 120, 90, 130, 65 gives 50 (the fall from
    /// 130 to 65, deeper than the 25 from 120 to 90).
    /// </summary>
    public static decimal MaxDrawdownPercentage(IReadOnlyList<AssetSnapshotTools.AssetSnapshotDay> days)
    {
        decimal peak = 0m;
        decimal deepest = 0m;
        foreach (AssetSnapshotTools.AssetSnapshotDay day in days)
        {
            if (day.Value > peak)
                peak = day.Value;
            if (peak <= 0m)
                continue;
            decimal drawdown = 100m * (peak - day.Value) / peak;
            if (drawdown > deepest)
                deepest = drawdown;
        }
        return deepest;
    }


    /// <summary>
    /// The largest fall from a running high in USDT, and the day it was reached, over a capital
    /// series in date order - the account value with the open positions valued at the price of the
    /// day. 100, 120, 90, 130, 65 gives 65 on the last day (130 down to 65).
    /// </summary>
    public static (decimal Amount, DateTime? Day) OpenDrawdown(IReadOnlyList<AssetSnapshotTools.AssetSnapshotDay> days)
    {
        decimal peak = decimal.MinValue;
        decimal deepest = 0m;
        DateTime? deepestDay = null;
        foreach (AssetSnapshotTools.AssetSnapshotDay day in days)
        {
            if (day.Value > peak)
                peak = day.Value;
            decimal fall = peak - day.Value;
            if (fall > deepest)
            {
                deepest = fall;
                deepestDay = day.Date;
            }
        }
        return (deepest, deepestDay);
    }


    /// <summary>The account value per day as a small self-describing JSON (see CryptoEmulatorRun.EquityCurveJson).</summary>
    public static string EquityCurveJson(IReadOnlyList<AssetSnapshotTools.AssetSnapshotDay> days)
    {
        var rows = days.Select(d => new object[] { d.Date.ToString("yyyy-MM-dd"), Math.Round(d.Value, 2) }).ToList();
        return JsonSerializer.Serialize(new { v = 1, cols = new[] { "date", "value" }, rows });
    }


    // Since 11-12-2026 in RunStatistics.ApplySummary, on RunPosition lines:
    //private static void ComputeRunSummary(CryptoDatabase database, CryptoEmulatorRun run)
    //{
    //    int id = run.Id;

    //    // Peak capital: walk the open and close moments and keep the running total's high-water mark.
    //    var peak = database.Connection.QueryFirstOrDefault<PeakRow>(PeakExposureSql, new { id });
    //    run.PeakInvested = (decimal)(peak?.Money ?? 0.0);
    //    run.PeakPositions = (int)(peak?.Positions ?? 0.0);

    //    // The deepest fall from an earlier high, over the daily capital totals the run wrote
    //    // (AssetSnapshot, one row per replayed day) - open point 47.
    //    List<AssetSnapshotTools.AssetSnapshotDay> days = AssetSnapshotTools.LoadDailyTotals(id);
    //    run.MaxDrawdownPercentage = MaxDrawdownPercentage(days);

    //    // The same series in USDT, and the series itself, so what was under water outlives the
    //    // snapshots. Left alone when there are no snapshots: an empty series says nothing, and it
    //    // must not wipe the values a finished run already stored.
    //    if (days.Count > 0)
    //    {
    //        (decimal amount, DateTime? day) = OpenDrawdown(days);
    //        run.OpenDrawdown = amount;
    //        run.OpenDrawdownDate = day;
    //        run.UlcerIndex = AccountReturn.UlcerIndex(days.Select(d => d.Value).ToList());
    //        run.EquityCurveJson = EquityCurveJson(days);
    //    }

    //    // Long and short kept apart. A short's stop sits nearer and its target further, so a
    //    // directional claim can only be made per side - the aggregate hides exactly that.
    //    run.PositionsLong = 0;
    //    run.PositionsShort = 0;
    //    run.ProfitLong = 0m;
    //    run.ProfitShort = 0m;
    //    foreach (var row in database.Connection.Query<SideRow>(
    //        "select Side, count(*) as Trades, sum(CAST(Profit as REAL)) as Profit from position " +
    //        "where " + TradedPositions + " group by Side", new { id }))
    //    {
    //        if (row.Side == (int)CryptoTradeSide.Long)
    //        {
    //            run.PositionsLong = row.Trades;
    //            run.ProfitLong = (decimal)row.Profit;
    //        }
    //        else
    //        {
    //            run.PositionsShort = row.Trades;
    //            run.ProfitShort = (decimal)row.Profit;
    //        }
    //    }

    //    // The still-open positions per side, valued at the price of the last snapshot day - the same
    //    // price the equity curve (and with it the run's Unrealized/Total PnL) uses. Left alone without
    //    // snapshots, like the equity curve, so a recalculation cannot wipe what a finished run stored.
    //    if (days.Count > 0)
    //    {
    //        run.UnrealizedPnlLong = 0m;
    //        run.UnrealizedPnlShort = 0m;
    //        foreach (var row in database.Connection.Query<SideRow>(OpenPositionValueSql,
    //            new { id, longSide = (int)CryptoTradeSide.Long }))
    //        {
    //            if (row.Side == (int)CryptoTradeSide.Long)
    //                run.UnrealizedPnlLong = (decimal)row.Profit;
    //            else
    //                run.UnrealizedPnlShort = (decimal)row.Profit;
    //        }
    //    }

    //    // Mean winner and mean loser. With PositionsOpen they say what the run becomes if every
    //    // still-open position ends as the average winner, and as the average loser - which is how a
    //    // run with a lot of them has to be read, because the winners already closed at take profit
    //    // and what is left leans to the losing side.
    //    run.AverageWin = (decimal)(database.Connection.ExecuteScalar<double?>(
    //        "select avg(CAST(Profit as REAL)) from position where " + TradedPositions + " and CAST(Profit as REAL) > 0",
    //        new { id }) ?? 0.0);
    //    run.AverageLoss = (decimal)(database.Connection.ExecuteScalar<double?>(
    //        "select avg(CAST(Profit as REAL)) from position where " + TradedPositions + " and (Profit is null or CAST(Profit as REAL) <= 0)",
    //        new { id }) ?? 0.0);

    //    // Durations, so the Results grid no longer has to aggregate the whole Position table on every
    //    // refresh - and still shows them once the positions are archived away.
    //    var duration = database.Connection.QueryFirstOrDefault<DurationRow>(
    //        "select avg((julianday(CloseTime) - julianday(CreateTime)) * 86400) as AvgDurationSec, " +
    //        "       min((julianday(CloseTime) - julianday(CreateTime)) * 86400) as MinDurationSec, " +
    //        "       max((julianday(CloseTime) - julianday(CreateTime)) * 86400) as MaxDurationSec " +
    //        "from position where " + TradedPositions, new { id });
    //    run.AvgDurationSec = duration?.AvgDurationSec;
    //    run.MinDurationSec = duration?.MinDurationSec;
    //    run.MaxDurationSec = duration?.MaxDurationSec;

    //    // The DCA breakdown, on PartCount (the parts that actually FILLED) and not on ActiveDca -
    //    // that one is a bool saying a DCA order is still pending, and mixing the two up makes the
    //    // averaged-down positions look like they win every time.
    //    var breakdown = database.Connection.Query<CryptoDcaBucket>(
    //        "select PartCount as Parts, count(*) as Count, " +
    //        "       sum(case when CAST(Profit as REAL) > 0 then 1 else 0 end) as Won, " +
    //        "       sum(CAST(Profit as REAL)) as Profit, sum(CAST(Invested as REAL)) as Invested " +
    //        "from position where " + TradedPositions + " group by PartCount order by PartCount", new { id }).AsList();

    //    run.DcaBreakdownJson = breakdown.Count > 0 ? JsonSerializer.Serialize(breakdown) : null;

    //    // One line per position, built in Core so the migration backfills with the same code.
    //    // The risk checks are read from it before it is stored compressed (database version 104).
    //    string? digest = PositionDigest.Build(database, id);
    //    ApplyRiskMetrics(run, RunRiskMetrics.FromDigest(digest, run.FromDate, run.ToDate));
    //    run.PositionDigestJson = PositionDigest.Pack(digest);

    //    // How much of the account was at work in trades (database version 110), exact from the fills
    //    // while they are still there. Against the average account value of the equity curve - the one
    //    // already stored when this recalculation found no snapshots.
    //    decimal? accountValue = days.Count > 0 ? days.Average(d => d.Value) : RunCapitalUse.AverageAccountValue(run.EquityCurveJson);
    //    ApplyCapitalUse(run, RunCapitalUse.FromFills(database.Connection, id, run.FromDate, run.ToDate, accountValue));
    //}


    /// <summary>Copy the capital use onto the run row; all four stay empty when the period was empty.</summary>
    public static void ApplyCapitalUse(CryptoEmulatorRun run, RunCapitalUse? capitalUse)
    {
        run.AvgInvested = capitalUse?.AvgInvested;
        run.ExposurePercentage = capitalUse?.ExposurePercentage;
        run.TimeInMarketPercentage = capitalUse?.TimeInMarketPercentage;
        run.CapitalUseEstimated = capitalUse?.Estimated;
    }


    /// <summary>Copy the risk checks onto the run row; all four stay empty when there was nothing to judge.</summary>
    public static void ApplyRiskMetrics(CryptoEmulatorRun run, RunRiskMetrics? metrics)
    {
        run.MonthsInProfit = metrics?.MonthsInProfit;
        run.MonthsTotal = metrics?.MonthsTotal;
        run.LongestLoserDays = metrics?.LongestLoserDays;
        run.WorstPositionPercentage = metrics?.WorstPositionPercentage;
        run.ProfitWithoutBestTen = metrics?.ProfitWithoutBestTen;
        run.SystemQualityNumber = metrics?.SystemQualityNumber;
    }




    // Since 11-12-2026 the queries below are RunStatistics (RunStatisticsEquivalenceTests keeps them as the reference):
    ///// <summary>
    ///// The positions of one run that actually put money to work: closed, and with a positive
    ///// Invested. A cancelled or timed-out entry never became a trade and would otherwise drag every
    ///// average in the summary towards zero.
    ///// </summary>
    //internal const string TradedPositions =
    //    "EmulatorRunId = @id and CloseTime is not null and CAST(Invested as REAL) > 0";

    ///// <summary>
    ///// Peak capital and the peak number of simultaneously open positions, in one pass: turn every
    ///// position into an open event and a close event, run a signed total over them in time order and
    ///// keep the high-water mark of both.
    ///// <para>
    ///// The ordering carries the only real decision here. At an identical timestamp the closes go
    ///// first, because <c>order by At, Amount</c> puts the negative deltas in front - a position that
    ///// frees its money in the same minute another one takes it does not stack. That is the
    ///// conservative reading, and it is what makes the answer stable when many positions open on the
    ///// same candle.
    ///// </para>
    ///// <para>
    ///// Note 31-10-2026: this is a different basis than the capital use next to it
    ///// (<see cref="RunCapitalUse.FromFills"/>: AvgInvested, Exposure, TimeInMarket), so the two do not
    ///// add up. Here a position counts with its FINAL Invested (every DCA it ever bought) from its
    ///// CreateTime (the moment the entry was placed, before the fill), and only CLOSED positions count
    ///// (<see cref="TradedPositions"/>). The capital use counts each filled entry and DCA from its own
    ///// fill, and a position still open at the end until the end of the period. So the peak can be too
    ///// high (a DCA counted before it was bought) and too low (a run that ends with large open DCA
    ///// positions). Not aligned: the tests in RunSummaryPeakTests pin this basis down, including that an
    ///// open position is left out, and moving it onto the fills is a decision of its own.
    ///// </para>
    ///// </summary>
    //internal const string PeakExposureSql =
    //    "select max(Money) as Money, max(Positions) as Positions from (" +
    //    "  select sum(Amount) over (order by At, Amount rows between unbounded preceding and current row) as Money, " +
    //    "         sum(One) over (order by At, Amount rows between unbounded preceding and current row) as Positions " +
    //    "  from (" +
    //    "    select CreateTime as At, CAST(Invested as REAL) as Amount, 1 as One from position where " + TradedPositions +
    //    "    union all " +
    //    "    select CloseTime as At, -CAST(Invested as REAL) as Amount, -1 as One from position where " + TradedPositions +
    //    "  )" +
    //    ")";

    ///// <summary>Projection for the peak-exposure query; both aggregates come back as REAL.</summary>
    //internal class PeakRow
    //{
    //    public double? Money { get; set; }
    //    public double? Positions { get; set; }
    //}


    ///// <summary>Projection for the per-side totals.</summary>
    ///// <summary>
    ///// The result per side of the positions still open at the end of a run: what was taken back so
    ///// far plus the remaining quantity at the price of the run's last snapshot day, minus the money
    ///// put in and the costs. Long: Returned + Quantity * Price - Invested - Commission; short the
    ///// other way round, because the remaining quantity is a debt that still has to be bought back.
    ///// The price comes from AssetSnapshot (one row per coin per day), so the base coin of the symbol.
    ///// </summary>
    //internal const string OpenPositionValueSql =
    //    "select p.Side as Side, count(*) as Trades, sum(case when p.Side = @longSide " +
    //    "  then CAST(p.Returned as REAL) + CAST(p.Quantity as REAL) * CAST(a.Price as REAL) - CAST(p.Invested as REAL) - CAST(p.Commission as REAL) " +
    //    "  else CAST(p.Invested as REAL) - CAST(p.Returned as REAL) - CAST(p.Commission as REAL) - CAST(p.Quantity as REAL) * CAST(a.Price as REAL) " +
    //    // Plus the funding the position received (+) or paid (-) while it was open
    //    "  end + coalesce(CAST(p.Funding as REAL), 0)) as Profit " +
    //    "from position p " +
    //    "join symbol s on s.Id = p.SymbolId " +
    //    "join AssetSnapshot a on a.EmulatorRunId = @id and a.Name = s.Base " +
    //    "  and a.SnapshotDate = (select max(SnapshotDate) from AssetSnapshot where EmulatorRunId = @id) " +
    //    "where p.EmulatorRunId = @id and p.CloseTime is null and CAST(p.Invested as REAL) > 0 " +
    //    "group by p.Side";


    //private class SideRow
    //{
    //    public int Side { get; set; }
    //    public int Trades { get; set; }
    //    public double Profit { get; set; }
    //}


    ///// <summary>Projection for the duration aggregates; all three are null without closed positions.</summary>
    //private class DurationRow
    //{
    //    public double? AvgDurationSec { get; set; }
    //    public double? MinDurationSec { get; set; }
    //    public double? MaxDurationSec { get; set; }
    //}


    /// <summary>
    /// Recomputes and stores the aggregates (counts, open/won/lost split, Profit and Invested) plus
    /// the run summary for the given runs from their current signals and positions. Use to backfill
    /// runs created before a stat column existed (e.g. Invested → the Profit % column, or the whole
    /// summary added in database version 91) or after positions were edited. Does NOT touch
    /// FinishedAt/Result/config.
    ///
    /// <para>
    /// Runs whose positions have been archived away are LEFT ALONE - see <see cref="CanRecalculate"/>.
    /// Returns how many were updated and how many were skipped for that reason, so the caller can say
    /// so rather than reporting a smaller number without explanation.
    /// </para>
    /// <para>
    /// Runs that have not finished yet (no FinishedAt) are skipped as well: their row is FinishRun's.
    /// </para>
    /// </summary>
    public static (int Updated, int Skipped) RecalculateRuns(IEnumerable<int> runIds,
        IProgress<(int Done, int Total)>? progress = null)
    {
        using var database = new CryptoDatabase();
        database.Open();

        // Materialised so the total is known up front: backfilling a whole session reads every
        // position of every run and writes a digest per run, which takes long enough that a caller
        // without a count has nothing to show but a frozen window.
        List<int> ids = runIds.ToList();

        int updated = 0;
        int skipped = 0;
        int done = 0;
        foreach (int id in ids)
        {
            var run = database.Connection.Get<CryptoEmulatorRun>(id);
            // A run without FinishedAt is still running and belongs to the replay loop
            // (SaveRunningStats) and FinishRun alone. Update writes
            // the whole row back, so a recalculation that read the row before FinishRun and wrote it
            // after put FinishedAt and Result back to null - run 726 on 26-10-2026 (121 symbols,
            // 2.6 million signals, seconds of counting) finished and still showed no result.
            if (run != null && run.FinishedAt == null)
            {
                skipped++;
            }
            else if (run != null)
            {
                if (ComputeRunStats(database, run))
                {
                    database.Connection.Update(run);
                    updated++;
                }
                else
                {
                    skipped++;
                }
            }
            progress?.Report((++done, ids.Count));
        }
        return (updated, skipped);
    }


    /// <summary>
    /// What <see cref="PurgeBeforeRun"/> did, so the caller can log it instead of guessing.
    /// </summary>
    /// <param name="Purged">True when the tables were cleared, false when the check below refused.</param>
    /// <param name="Unprotected">
    /// Runs that still hold positions but have no digest. As long as there is one, NOTHING is
    /// cleared: deleting those positions would throw away what no column can give back. The
    /// database migration fills the digests, so this only ever fires after a run that never
    /// reached FinishRun.
    /// </param>
    public readonly record struct PurgeResult(bool Purged, int Unprotected);


    /// <summary>
    /// Clears the emulator's bulk data at the START of a run: positions, their parts and steps,
    /// signals, zones, orders, trades and the paper assets. Everything, so the database stays the
    /// size of one run instead of growing with every entry of a ten-day queue - and so what is in
    /// it is always the run you are looking at.
    /// <para>
    /// Whole tables rather than a delete per run: DROP TABLE deallocates the B-tree pages in one
    /// step where a filtered delete walks millions of rows, and CreateTables puts the empty tables
    /// back. Nothing of value is in them by then - the counters, the summary and the position
    /// digest are on the EmulatorRun row, which is not touched. Asset is rebuilt at the start of
    /// every replay anyway (ReplayRunner calls PaperAssets.ResetAssets).
    /// </para>
    /// <para>
    /// Asset is NOT dropped any more (since 31-10-2026): its DefaultTotal column is the Default
    /// column of Paper assets, the start capital of every run, a setting rather than a balance.
    /// Dropping the table took that setting with it, and after a restart of the emulator (before
    /// anything had saved the settings) every run started with nothing. The balances themselves are
    /// still wiped per run by PaperAssets.ResetAssets, which keeps the rows with a default and
    /// empties them; the table holds a row per coin, so size is no reason to touch it here.
    /// </para>
    /// </summary>
    public static PurgeResult PurgeBeforeRun()
    {
        using var database = new CryptoDatabase();
        database.Open();

        // The rail the archive of 30-08-2026 did not have: it was copied while a run was still
        // going, and that run lost its numbers with no way back. One run without a digest is
        // enough to leave everything alone - the point of the check is not to lose data, and
        // clearing "all but that one" would only hide the problem.
        // From the positions to the runs since 30-12-2026: comparing the digest with '' reads it, and
        // doing that for every run took 92 seconds with 3.350 runs. Only the runs that still have
        // positions matter, and that is seldom more than the last one.
        int unprotected = database.Connection.ExecuteScalar<int>(
            "select count(*) from EmulatorRun r " +
            "where (r.PositionDigestJson is null or r.PositionDigestJson = '') " +
            //"  and exists (select 1 from Position p where p.EmulatorRunId = r.Id)");
            "  and r.Id in (select p.EmulatorRunId from Position p where p.EmulatorRunId is not null)");
        if (unprotected > 0)
            return new PurgeResult(false, unprotected);

        // Foreign keys are ENFORCED on these connections, and with them on a DROP TABLE is not the
        // cheap page-free it looks like: SQLite turns it into a DELETE of every row plus a
        // constraint check per row. Measured on a 292 MB parent table with 1,2 million children:
        // seconds with them off, still running after ten minutes with them on.
        //
        // Restored in the finally, and to what it WAS rather than blindly to ON: Microsoft.Data.Sqlite
        // pools the native handle per connection string (see the note in CryptoDatabase.Open), so a
        // pragma left behind here travels to whoever leases that handle next.
        int previous = database.Connection.ExecuteScalar<int>("PRAGMA foreign_keys");
        try
        {
            database.Connection.Execute("PRAGMA foreign_keys = OFF");

            // AssetSnapshot was missing from this list until 04-09-2026: a run writes a row per coin
            // per day, so it never shrank while everything else was being cleared. It had reached
            // 922.673 rows over 175 runs. (BarometerSnapshot was the other one and is gone entirely -
            // the barometer now lives in the $BMP/$BMX candles, see BarometerReplay.)
            // "[Asset]" left out since 31-10-2026, see the summary: it carries the Default column.
            // AssetAdjustment added on 31-10-2026, for the same reason AssetSnapshot was: the ledger of
            // the start capital and corrections gets rows every run (and rows without a run id from the
            // seeding before StartRun), and nothing ever removed them.
            foreach (string table in new[]
                     { "[Trade]", "[Order]", "PositionStep", "PositionPart", "Position", "Signal", "Zone",
                       "AssetSnapshot", "AssetAdjustment" })
            {
                database.Connection.Execute($"DROP TABLE IF EXISTS {table}");
            }
            CryptoDatabase.CreateTables(database);
        }
        finally
        {
            database.Connection.Execute($"PRAGMA foreign_keys = {previous}");
        }

        return new PurgeResult(true, 0);
    }




    /// <summary>
    /// Reclaims unused pages after transient data has been purged.
    /// </summary>
    public static void Vacuum()
    {
        using var database = new CryptoDatabase();
        database.Open();
        database.Connection.Execute("VACUUM");
    }


    /// <summary>
    /// VACUUM with the size of the database file before and after, and the write-ahead log folded
    /// back afterwards: in WAL mode a VACUUM writes the whole database into that log first.
    /// </summary>
    public static (long Before, long After) Compact()
    {
        using var database = new CryptoDatabase();
        database.Open();
        long Size() => database.Connection.ExecuteScalar<long>("select page_count * page_size from pragma_page_count(), pragma_page_size()");
        long before = Size();
        database.Connection.Execute("VACUUM");
        CheckpointWal(database);
        return (before, Size());
    }


    /// <summary>Recalculates every run in the EmulatorRun table. Convenience wrapper for the full backfill.</summary>
    public static (int Updated, int Skipped) RecalculateAllRuns()
    {
        List<int> ids;
        using (var database = new CryptoDatabase())
        {
            database.Open();
            ids = database.Connection.Query<int>("select Id from EmulatorRun").AsList();
        }
        return RecalculateRuns(ids);
    }


    /// <summary>
    /// Permanently removes an emulator run and everything tagged with it: the run's signals, its
    /// positions, and the position parts/steps that hang off those positions. Parts and steps carry
    /// no EmulatorRunId of their own (they reference PositionId), so they are removed via a subselect
    /// on the run's positions. Everything runs inside one transaction, so a failure leaves the run
    /// fully intact rather than half-deleted.
    ///
    /// Zones now carry an EmulatorRunId too, so the run's zones are removed as well — otherwise a
    /// deleted run would leave orphaned zones behind that the chart could still load.
    /// </summary>
    /// <summary>
    /// Returns the full scanner settings snapshot (GlobalData.Settings serialized at run start) that
    /// was stored with the run, or null when the run has none (e.g. a legacy run). Loaded on demand
    /// so the runs grid does not have to carry the large JSON for every row.
    /// </summary>
    public static string? GetSettingsJson(int runId)
    {
        using var database = new CryptoDatabase();
        database.Open();
        return database.Connection.ExecuteScalar<string?>(
            "select SettingsJson from EmulatorRun where Id = @id", new { id = runId });
    }


    /// <summary>
    /// Updates the free-text Label (remark) of one run. Used by the Results tab's "Edit label…" action so
    /// a run can be annotated or renamed after the fact. Only the Label column is touched.
    /// </summary>
    public static void UpdateDescription(int runId, string label)
    {
        using var database = new CryptoDatabase();
        database.Open();
        database.Connection.Execute(
            "update EmulatorRun set Label = @label where Id = @id", new { id = runId, label });
    }



    /// <summary>
    /// Deletes multiple emulator runs (and everything tagged with them — signals, positions and their
    /// parts/steps, plus the run's zones) in a SINGLE transaction, so a multi-select delete is
    /// all-or-nothing. See <see cref="DeleteRun"/> for the per-run rationale.
    /// </summary>
    public static void DeleteRuns(IEnumerable<int> runIds)
    {
        using var database = new CryptoDatabase();
        database.Open();
        using var transaction = database.BeginTransaction();
        try
        {
            foreach (int runId in runIds)
            {
                DeleteRunData(database, runId, transaction);
                database.Connection.Execute(
                    "delete from EmulatorRun where Id = @id", new { id = runId }, transaction);
            }
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }


    /// <summary>
    /// Deletes everything a run left behind, but not its row: a run that is replayed from the beginning
    /// on its own row ("Run again", 01-01-2027) may not find positions, zones or a state of last time.
    /// </summary>
    internal static void ClearRunData(int runId)
    {
        using var database = new CryptoDatabase();
        database.Open();
        using var transaction = database.BeginTransaction();
        DeleteRunData(database, runId, transaction);
        transaction.Commit();
    }


    private static void DeleteRunData(CryptoDatabase database, int runId, System.Data.IDbTransaction transaction)
    {
        // Orders and Trades are linked via PositionStep.OrderId (the exchange order id).
        // They must be removed before the steps themselves are deleted.
        database.Connection.Execute(
            "delete from [Trade] where OrderId in (select OrderId from PositionStep where PositionId in (select Id from Position where EmulatorRunId = @id) union select Order2Id from PositionStep where Order2Id is not null and PositionId in (select Id from Position where EmulatorRunId = @id))",
            new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from [Order] where OrderId in (select OrderId from PositionStep where PositionId in (select Id from Position where EmulatorRunId = @id) union select Order2Id from PositionStep where Order2Id is not null and PositionId in (select Id from Position where EmulatorRunId = @id))",
            new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from PositionStep where PositionId in (select Id from Position where EmulatorRunId = @id)",
            new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from PositionPart where PositionId in (select Id from Position where EmulatorRunId = @id)",
            new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from Position where EmulatorRunId = @id", new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from Signal where EmulatorRunId = @id", new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from Zone where EmulatorRunId = @id", new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from AssetSnapshot where EmulatorRunId = @id", new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from AssetAdjustment where EmulatorRunId = @id", new { id = runId }, transaction);
        database.Connection.Execute(
            "delete from EmulatorRunState where RunId = @id", new { id = runId }, transaction);
    }




    /// <summary>
    /// Permanently removes EVERY emulator run and everything tagged with one (signals, positions,
    /// their parts/steps, and zones) — a full reset back to a clean slate. Unlike
    /// <see cref="DeleteRuns"/>, this does not filter by a specific set of run ids: it deletes every
    /// row whose EmulatorRunId is not null in one pass per table, which is what makes it fast even
    /// with many runs (no per-id subselect, no loop).
    /// </summary>
    public static void DeleteAllRuns()
    {
        using var database = new CryptoDatabase();
        database.Open();
        using var transaction = database.BeginTransaction();
        try
        {
            // Orders and Trades are linked via PositionStep.OrderId; delete them before the steps.
            database.Connection.Execute(
                "delete from [Trade] where OrderId in (select OrderId from PositionStep where PositionId in (select Id from Position where EmulatorRunId is not null) union select Order2Id from PositionStep where Order2Id is not null and PositionId in (select Id from Position where EmulatorRunId is not null))",
                transaction: transaction);
            database.Connection.Execute(
                "delete from [Order] where OrderId in (select OrderId from PositionStep where PositionId in (select Id from Position where EmulatorRunId is not null) union select Order2Id from PositionStep where Order2Id is not null and PositionId in (select Id from Position where EmulatorRunId is not null))",
                transaction: transaction);
            database.Connection.Execute(
                "delete from PositionStep where PositionId in (select Id from Position where EmulatorRunId is not null)",
                transaction: transaction);
            database.Connection.Execute(
                "delete from PositionPart where PositionId in (select Id from Position where EmulatorRunId is not null)",
                transaction: transaction);
            database.Connection.Execute(
                "delete from Position where EmulatorRunId is not null", transaction: transaction);
            database.Connection.Execute(
                "delete from Signal where EmulatorRunId is not null", transaction: transaction);
            database.Connection.Execute(
                "delete from Zone where EmulatorRunId is not null", transaction: transaction);
            database.Connection.Execute(
                "delete from AssetSnapshot where EmulatorRunId is not null", transaction: transaction);
            database.Connection.Execute(
                "delete from AssetAdjustment where EmulatorRunId is not null", transaction: transaction);
            // ...and the rows without a run id (31-10-2026). In the emulator's database they all come
            // from seeding the start capital before StartRun set the run id, so they belong to a run
            // all the same - and nothing else would ever remove them.
            database.Connection.Execute(
                "delete from AssetAdjustment where EmulatorRunId is null", transaction: transaction);
            database.Connection.Execute("delete from EmulatorRunState", transaction: transaction);
            database.Connection.Execute("delete from EmulatorRun", transaction: transaction);

            // Reset the auto-increment counters so the next run starts at id 1 again.
            // sqlite_sequence only contains rows for tables that have had at least one insert,
            // so the WHERE guards against a no-op on a fresh DB.
            foreach (string table in new[] { "EmulatorRun" })
                database.Connection.Execute(
                    "delete from sqlite_sequence where name = @table",
                    new { table }, transaction);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }
}
