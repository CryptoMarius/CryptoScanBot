using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

using Dapper;

using Dapper.Contrib.Extensions;

using System.Text.Json.Nodes;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// A run that goes on from a stored state - an extension to a later end date, or a run resumed after a
/// crash past an interim state - and the rules that keep the run row whole when something breaks
/// (12-12-2026):
/// <list type="bullet">
/// <item>during a run nothing writes the run row: the interim numbers for the Results grid and the
/// capital tab stay in memory (<see cref="LiveRun"/>);</item>
/// <item>the run row, its digest, its capital line, its market state and the stored state (RunStateJson)
/// are written together, in one transaction: at the end of the run (FinishRun) and at every interim
/// state (<see cref="SaveCheckpoint"/>, every second month of the replayed period);</item>
/// <item>so after a crash the row is the last whole picture: the run as it was before an extension, or
/// the run up to its last interim state, from where it is resumed.</item>
/// </list>
/// </summary>
public static partial class EmulatorDb
{
    /// <summary>The result of a run that is going and has stored an interim state ("saved up to 2026-03-01").</summary>
    public const string SavedUpToPrefix = "saved up to ";

    /// <summary>
    /// The result of a run that stopped or crashed after an interim state; the same queue entry, or an
    /// extension, goes on from there ("interrupted, saved up to 2026-03-01").
    /// </summary>
    public const string InterruptedSavedPrefix = "interrupted, saved up to ";


    /// <summary>A run that goes on from its stored state instead of starting anew.</summary>
    internal sealed class Continuation
    {
        public int RunId { get; init; }

        /// <summary>Where the replay goes on (the moment of the stored state).</summary>
        public DateTime From { get; init; }

        /// <summary>The end date the run goes to now.</summary>
        public DateTime ToDate { get; init; }

        /// <summary>True for an extension asked for by the user, false for a resume after a crash.</summary>
        public bool Extension { get; init; }

        /// <summary>Set once an interim state of this continuation was written.</summary>
        public DateTime? SavedUpTo { get; set; }
    }


    /// <summary>The run that goes on right now; null for a new run.</summary>
    internal static Continuation? Continuing { get; private set; }

    /// <summary>
    /// The state the replay ended with and the market state per hour, handed over by ReplayRunner and
    /// written by FinishRun together with the row.
    /// </summary>
    internal static string? PendingRunState { get; set; }
    internal static string? PendingMarketState { get; set; }

    private static readonly object liveLock = new();
    private static CryptoEmulatorRun? liveRun;

    // The end date the run that is going replays to. A run that stored an interim state has that date
    // on its row until the end, so the end of the run takes the real one from here.
    private static DateTime? runTarget;


    /// <summary>
    /// Take up run <paramref name="runId"/> again, from its stored state up to <paramref name="toDate"/>:
    /// the counterpart of <see cref="StartRun"/>. The row is not touched until the end.
    /// </summary>
    internal static void ContinueRun(int runId, DateTime from, DateTime toDate, bool extension)
    {
        Continuing = new Continuation { RunId = runId, From = from, ToDate = toDate, Extension = extension };
        runTarget = toDate;
        PendingRunState = null;
        PendingMarketState = null;
        lock (liveLock)
            liveRun = null;
        // The Results grid shows the run as going from the first moment on, not as "interrupted, saved up
        // to ..." until the first interim numbers are in after the warmup (14-12-2026). Only in memory:
        // the row itself keeps its result, so a crash now still leaves it resumable.
        try
        {
            using var database = new CryptoDatabase();
            database.Open();
            CryptoEmulatorRun? row = database.Connection.Get<CryptoEmulatorRun>(runId);
            if (row != null)
            {
                row.FinishedAt = null;
                row.Result = GoingResult(Continuing);
                lock (liveLock)
                    liveRun = row;
            }
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"Run #{runId}: the row could not be read for the Results grid ({ex.Message})");
        }
        GlobalData.CurrentEmulatorRunId = runId;
        ScannerLog.StartRunLog(runId);
        GlobalData.AddTextToLogTab($"Run #{runId} goes on from {from:yyyy-MM-dd HH:mm} up to {toDate:yyyy-MM-dd} " +
            (extension ? "(extension)" : "(resumed after an interruption)"));
    }


    /// <summary>
    /// The result the Results grid shows while a run goes on from its stored state: "extending to ..."
    /// for an extension, "running (resumed from ...)" for a run taken up again after an interruption.
    /// </summary>
    private static string? GoingResult(Continuation? continuation)
    {
        if (continuation == null)
            return null;
        if (continuation.Extension)
            return $"extending to {continuation.ToDate:yyyy-MM-dd}";
        string from = continuation.From.TimeOfDay == TimeSpan.Zero
            ? continuation.From.ToString("yyyy-MM-dd") : continuation.From.ToString("yyyy-MM-dd HH:mm");
        return $"running (resumed from {from})";
    }


    /// <summary>The interim numbers of the run that is going, or null when <paramref name="runId"/> is not that run.</summary>
    internal static CryptoEmulatorRun? LiveRun(int runId)
    {
        lock (liveLock)
            return liveRun != null && liveRun.Id == runId ? liveRun : null;
    }


    /// <summary>
    /// The run row as a table for a query: the interim numbers of the run that is going (in memory, as
    /// parameters), or the EmulatorRun table itself. Use as "select ... from {Table} r where r.Id = @runId".
    /// </summary>
    internal static (string Table, DynamicParameters Parameters) RunTable(int runId)
    {
        DynamicParameters parameters = new();
        parameters.Add("runId", runId);
        CryptoEmulatorRun? live = LiveRun(runId);
        if (live == null)
            return ("EmulatorRun", parameters);

        List<string> columns = [];
        foreach (var property in typeof(CryptoEmulatorRun).GetProperties())
        {
            if (!property.CanRead || property.GetCustomAttributes(typeof(ComputedAttribute), true).Length > 0)
                continue;
            string name = "live_" + property.Name;
            parameters.Add(name, property.GetValue(live));
            columns.Add($"@{name} as [{property.Name}]");
        }
        //return ($"(select {string.Join(", ", columns)})", parameters);
        // The columns that are not on the class come from the row itself (EmulatorRunTable)
        // The start and end of the account value from the live equity curve, not from the stored one (30-12-2026)
        columns.Add(EmulatorRunTable.EquityStartSql("@live_EquityCurveJson") + " as EquityStart");
        columns.Add(EmulatorRunTable.EquityEndSql("@live_EquityCurveJson") + " as EquityEnd");
        return ($"(select {string.Join(", ", columns)}, e.StartCapital, e.UseAssetManagement, e.QuoteCoinCount "
            + "from EmulatorRun e where e.Id = @runId)", parameters);
    }


    /// <summary>
    /// One row of <paramref name="select"/> ("select EquityCurveJson") over the run row: the interim
    /// numbers of the run that is going, or the row in the database (see <see cref="RunTable"/>).
    /// </summary>
    internal static T? QueryRun<T>(CryptoDatabase database, string select, int runId)
    {
        (string table, DynamicParameters parameters) = RunTable(runId);
        return database.Connection.QueryFirstOrDefault<T>($"{select} from {table} r where r.Id = @runId", parameters);
    }


    /// <summary>
    /// Computes the interim numbers of the run that is going and keeps them in memory for the Results
    /// grid and the capital tab. Called by the replay loop itself, in the serial part between two
    /// minutes. Until 12-12-2026 this wrote them on the run row (SaveRunningStats), which broke the
    /// rule that the row only changes as a whole.
    /// </summary>
    public static void UpdateLiveRun()
    {
        int? runId = GlobalData.CurrentEmulatorRunId;
        if (runId == null)
            return;

        using var database = new CryptoDatabase();
        database.Open();

        CryptoEmulatorRun? run = database.Connection.Get<CryptoEmulatorRun>(runId.Value);
        if (run == null)
            return;
        run.FinishedAt = null;
        // Same words as the "Extend to…" choice of the Results tab (12-12-2026)
        //run.Result = Continuing != null ? $"going on to {Continuing.ToDate:yyyy-MM-dd}" : run.Result;
        //run.Result = Continuing != null ? $"extending to {Continuing.ToDate:yyyy-MM-dd}" : run.Result;
        // A resume after an interruption says "running", an extension "extending to" (14-12-2026)
        // A plain run says "running" too, instead of leaving the last checkpoint's "saved up to ..."
        // showing in the grid until the next one (14-12-2026)
        run.Result = Continuing != null ? GoingResult(Continuing) : "running";
        if (runTarget is DateTime target)
            run.ToDate = target;
        if (!ComputeRunStats(run, LoadRunData(database, run.Id)))
            return;
        lock (liveLock)
            liveRun = run;
    }


    /// <summary>
    /// The interim state at <paramref name="at"/> (a whole month): the run row with its numbers up to
    /// that moment, the digest, the capital line, the market state so far and the state to go on from,
    /// in one transaction. The row says <see cref="SavedUpToPrefix"/>; its run configuration keeps the
    /// end date it is going to.
    /// </summary>
    /// <returns>Whether the state was written (false: no run, or its numbers could not be computed).</returns>
    internal static bool SaveCheckpoint(DateTime at, string state, string? marketState)
    {
        int? runId = GlobalData.CurrentEmulatorRunId;
        if (runId == null)
            return false;

        using var database = new CryptoDatabase();
        database.Open();

        CryptoEmulatorRun? run = database.Connection.Get<CryptoEmulatorRun>(runId.Value);
        if (run == null)
            return false;
        run.FinishedAt = null;
        run.ToDate = at;
        //run.Result = SavedUpToPrefix + at.ToString("yyyy-MM-dd");
        // A Stop saves at any minute; an interim state falls on the start of a day
        string when = at.TimeOfDay == TimeSpan.Zero ? at.ToString("yyyy-MM-dd") : at.ToString("yyyy-MM-dd HH:mm");
        run.Result = SavedUpToPrefix + when;
        if (!ComputeRunStats(run, LoadRunData(database, run.Id)))
            return false;
        if (marketState != null)
            run.MarketStateJson = marketState;

        using (var transaction = database.BeginTransaction())
        {
            database.Connection.Update(run, transaction);
            //database.Connection.Execute("update EmulatorRun set RunStateJson = @state where Id = @id",
            //    new { state, id = run.Id }, transaction);
            EmulatorRunStateTable.Save(database.Connection, run.Id, state, transaction);
            transaction.Commit();
        }
        if (Continuing != null)
            Continuing.SavedUpTo = at;
        GlobalData.AddTextToLogTab($"Run #{run.Id}: interim state saved up to {when}");
        return true;
    }


    /// <summary>
    /// The end of a run that went on from a stored state (see FinishRun). Completed: the row gets the
    /// new end date and everything is written in one transaction. Stopped or failed: the row stays the
    /// last whole picture - as it was before, or the last interim state of this continuation, which is
    /// then marked as interrupted so it can be taken up again.
    /// </summary>
    private static void FinishContinuation(CryptoDatabase database, CryptoEmulatorRun run, string result, Continuation continuation)
    {
        if (result != "completed")
        {
            if (continuation.SavedUpTo is DateTime savedUpTo)
            {
                database.Connection.Execute("update EmulatorRun set Result = @result, FinishedAt = @now where Id = @id",
                    new { result = InterruptedSavedPrefix + (savedUpTo.TimeOfDay == TimeSpan.Zero ? savedUpTo.ToString("yyyy-MM-dd") : savedUpTo.ToString("yyyy-MM-dd HH:mm")), now = DateTime.UtcNow, id = run.Id });
                GlobalData.AddTextToLogTab($"Run #{run.Id} {result}: kept as saved up to {savedUpTo:yyyy-MM-dd HH:mm}, it can be taken up again from there");
                RequeueInterrupted(run.Id, continuation.ToDate);
            }
            else
                GlobalData.AddTextToLogTab($"Run #{run.Id} {result}: the run is kept as it was before ({run.Result}, up to {run.ToDate:yyyy-MM-dd})");
            return;
        }

        run.FinishedAt = DateTime.UtcNow;
        run.Result = result;
        run.ToDate = continuation.ToDate;
        // A continuation never goes through StartRun, which is what clears QueuePriority for an
        // ordinary run - without this it kept whatever it was queued with (e.g. -1 from "first"),
        // and the Results grid's Order column showed that forever on a row that finished.
        run.QueuePriority = null;
        // The run configuration says where the run goes now, so a repeat of it replays the whole period
        if (JsonNode.Parse(run.ConfigJson ?? "{}") is JsonObject config)
        {
            config["ToDate"] = continuation.ToDate;
            run.ConfigJson = config.ToJsonString();
        }

        RunData data = StepTiming.Measure("finish run, read the result", () => LoadRunData(database, run.Id));
        StepTiming.Measure("finish run, totals", () => ComputeRunStats(run, data));
        WriteRunRow(database, run);
        StepTiming.Measure("finish run, capital check", () => ReportCapitalCheck(data.Closed.CapitalCheckPositions(data.Open), run));
    }


    /// <summary>
    /// The run row with the market state and the stored state handed over by the replay, in one
    /// transaction (the market state and the state only when the replay got to its end).
    /// </summary>
    private static void WriteRunRow(CryptoDatabase database, CryptoEmulatorRun run)
    {
        if (PendingMarketState != null)
            run.MarketStateJson = PendingMarketState;
        StepTiming.Measure("finish run, write the run row", () =>
        {
            using var transaction = database.BeginTransaction();
            database.Connection.Update(run, transaction);
            if (PendingRunState != null)
                //database.Connection.Execute("update EmulatorRun set RunStateJson = @state where Id = @id",
                //    new { state = PendingRunState, id = run.Id }, transaction);
                EmulatorRunStateTable.Save(database.Connection, run.Id, PendingRunState, transaction);
            transaction.Commit();
        });
    }


    /// <summary>The end date of a new run (StartRun).</summary>
    private static void StartNewRun(DateTime toDate)
    {
        Continuing = null;
        PendingRunState = null;
        PendingMarketState = null;
        runTarget = toDate;
        lock (liveLock)
            liveRun = null;
    }


    /// <summary>Forget the continuation, the interim numbers and what was handed over (end of FinishRun).</summary>
    private static void ClearContinuation()
    {
        Continuing = null;
        runTarget = null;
        PendingRunState = null;
        PendingMarketState = null;
        lock (liveLock)
            liveRun = null;
    }


    /// <summary>
    /// The run that stopped or crashed after an interim state with the same run configuration and
    /// settings as <paramref name="fingerprint"/>, so the queue entry takes it up again instead of
    /// starting anew. Null when there is none.
    /// </summary>
    internal static int? FindResumable(string fingerprint)
    {
        try
        {
            using var database = new CryptoDatabase();
            database.Open();
            var candidates = database.Connection.Query<(int Id, string? ConfigJson, string? SettingsJson)>(
                "select Id, ConfigJson, SettingsJson from EmulatorRun " +
                //"where Result like @prefix and RunStateJson is not null order by Id desc",
                $"where Result like @prefix and {EmulatorRunStateTable.ExistsSql("EmulatorRun.Id")} order by Id desc",
                new { prefix = InterruptedSavedPrefix + "%" });
            foreach (var row in candidates)
            {
                if (EmulatorRunFingerprint.Compute(row.ConfigJson ?? "", row.SettingsJson) == fingerprint)
                    return row.Id;
            }
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"Queue: looking for an interrupted run to resume failed ({ex.Message}) — starting anew");
        }
        return null;
    }


    /// <summary>
    /// Why run <paramref name="runId"/> has to be replayed from its start instead of going on from its
    /// stored state up to <paramref name="toDate"/>, or null when it can go on (31-12-2026): its trades
    /// depend on the ZigZag, and the rules of the ZigZag changed since the state was stored. The settings
    /// of the run have to be in place. Null as well when the run cannot go on at all; the caller finds that
    /// out by itself (ContinueRunAsync).
    /// </summary>
    internal static string? FreshReplayReason(int runId, DateTime toDate)
    {
        // First what costs nothing: a state is megabytes to read
        if (ZigZagUse.Reason() is not string use)
            return null;
        try
        {
            using var database = new CryptoDatabase();
            database.Open();
            using RunStateRestore? state = RunStateRestore.Load(database, runId);
            if (state == null || state.Stopped || toDate <= state.Time)
                return null;
            int current = CryptoScanner.Core.Trend.ZigZagIndicator.RuleVersion;
            return state.ZigZagRules == current ? null
                : $"it uses {use}, and its state was made with version {state.ZigZagRules} of the ZigZag rules (now {current})";
        }
        catch (Exception)
        {
            // ContinueRunAsync reads the same state and reports why it cannot
            return null;
        }
    }


    /// <summary>
    /// Clears what run <paramref name="runId"/> left behind before it is replayed from its start on its own
    /// row: the stored state, which would no longer belong to the numbers on the row, and its zones, which
    /// the replay would otherwise load before they exist.
    /// </summary>
    internal static void ClearForFreshReplay(int runId)
    {
        using var database = new CryptoDatabase();
        database.Open();
        using var transaction = database.BeginTransaction();
        database.Connection.Execute("delete from EmulatorRunState where RunId = @runId", new { runId }, transaction);
        database.Connection.Execute("delete from Zone where EmulatorRunId = @runId", new { runId }, transaction);
        transaction.Commit();
    }


    /// <summary>
    /// Puts a run that just became "interrupted, saved up to …" straight back on "queued", first in
    /// line, to go on to <paramref name="toDate"/> - the same explicit route as "Extend to…"
    /// (EmulatorRunConfig.ExtendRunId, not a configuration fingerprint - see <see cref="FindResumable"/>),
    /// so the next queue that starts, whichever file that is, resumes this run instead of leaving it
    /// stranded (Marius, 27-12-2026: a Stop must never mean starting over).
    /// </summary>
    private static void RequeueInterrupted(int runId, DateTime toDate)
    {
        try
        {
            EmulatorRerunQueue.ExtendResult requeued = EmulatorRerunQueue.QueueExtend([runId], toDate, first: true);
            if (requeued.Queued.Count > 0)
                GlobalData.AddTextToLogTab($"Run #{runId}: queued first, to go on to {toDate:yyyy-MM-dd} once a queue starts");
            else if (requeued.Skipped.Count > 0)
                GlobalData.AddTextToLogTab($"Run #{runId}: not queued again — {requeued.Skipped[0]}");
        }
        catch (Exception ex)
        {
            GlobalData.AddTextToLogTab($"Run #{runId}: could not queue itself to go on ({ex.Message})");
        }
    }
}
