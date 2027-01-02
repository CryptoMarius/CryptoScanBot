using System.Collections.Concurrent;
using System.Reflection;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Model;

using Dapper;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Core;

/// <summary>
/// Emulator only: during a run the rows of the run stay in memory instead of going to the database.
/// One gateway for every table a run fills - signals, zones, positions with their parts, steps,
/// orders and trades, the paper balances, the daily capital line and the manual bookings - so the
/// code that writes them hardly knows the difference.
/// <para>
/// Why (11-12-2026): nothing reads these rows back while a run is going - the trader works from
/// memory - and after the run only the totals, the position digest, the capital use and the capital
/// line are kept, on the run row. Writing them cost about 15% of a run (run 2801: 409 s of 2.690 s),
/// and a shared in-memory SQLite database was measured as no way out (still 2/3 of the write time,
/// and "database table is locked" under the parallel threads).
/// </para>
/// <para>
/// What it keeps:
/// <list type="bullet">
/// <item>a new row gets its Id here, from a counter per table that starts above the rows already in
/// that table - at the same moment the database would have given it one (an insert, or the flush of
/// the save queue), so code that looks at the Id sees the same;</item>
/// <item>a position, once it is closed and has left the position list, is counted in the
/// <see cref="RunTally"/> of the run (its totals and its row of the digest, since 12-12-2026; until then
/// it was kept as a <see cref="RunPosition"/> line until the end). The position object itself, with its
/// parts, steps, orders and trades, then goes;</item>
/// <item>the number of signals;</item>
/// <item>the capital line (AssetSnapshot) and the manual bookings (AssetAdjustment) of the run.</item>
/// </list>
/// After the run <see cref="Close"/> makes a line of every position still open, and the emulator reads
/// the tally and those lines back with <see cref="TakeResult"/> to fill the run row - only the open
/// positions and the capital line are left to count then.
/// </para>
/// <para>
/// After a crash nothing of the run is left but the interim numbers on the run row
/// (EmulatorDb.SaveRunningStats); such a run is marked interrupted. An emulator run can be repeated.
/// </para>
/// </summary>
public static class RunStore
{
    /// <summary>The types (tables) a run fills; every other object still goes to the database.</summary>
    private static readonly Type[] RunTypes =
    [
        typeof(CryptoSignal), typeof(CryptoZone),
        typeof(CryptoPosition), typeof(CryptoPositionPart), typeof(CryptoPositionStep),
        typeof(CryptoOrder), typeof(CryptoTrade),
        typeof(CryptoAsset), typeof(CryptoAssetSnapshot), typeof(CryptoAssetAdjustment),
        // Not a row: the number of a paper order or trade, see NextUniqueId
        typeof(CryptoSequence),
    ];

    private sealed class Counter
    {
        public long Last;
    }

    // Per table the last Id handed out. Only grows within the process, so two runs in one session
    // never hand out the same position Id (it is in the run log).
    private static readonly Dictionary<Type, Counter> Counters = RunTypes.ToDictionary(t => t, _ => new Counter());

    private static readonly object stateLock = new();

    // The positions of the run that are not reduced yet, by Id
    private static readonly ConcurrentDictionary<int, CryptoPosition> Positions = new();

    // The closed positions counted, the capital line and the bookings; all under stateLock
    private static RunTally tally = new();
    private static readonly List<CryptoAssetSnapshot> Snapshots = [];
    private static readonly List<CryptoAssetAdjustment> Adjustments = [];
    private static int signalCount;

    // The result of the run after Close, until TakeResult
    private static RunResult? closedResult;


    /// <summary>True between <see cref="Start"/> and <see cref="Close"/>: the rows of the run stay in memory.</summary>
    public static bool Active { get; private set; }

    /// <summary>The run the store is for (also after <see cref="Close"/>, until <see cref="TakeResult"/>).</summary>
    public static int? RunId { get; private set; }


    /// <summary>
    /// Everything a run leaves for its totals: the closed positions counted, and a line per position
    /// still open (valued at the end price of the capital line). While the run goes, Open also has the
    /// positions that closed this minute and are not counted yet.
    /// </summary>
    public sealed record RunResult(int RunId, RunTally Closed, List<RunPosition> Open, int SignalCount,
        List<CryptoAssetSnapshot> Snapshots, List<CryptoAssetAdjustment> Adjustments);


    /// <summary>
    /// Keep the rows of this run in memory from now on. The Id counters continue above the rows in
    /// the tables now.
    /// </summary>
    public static void Start(CryptoDatabase database, int runId)
    {
        lock (stateLock)
        {
            ClearState();
            foreach ((Type type, Counter counter) in Counters)
            {
                long highest = HighestId(database, TableName(type));
                if (highest > Interlocked.Read(ref counter.Last))
                    Interlocked.Exchange(ref counter.Last, highest);
            }
            RunId = runId;
            Active = true;
        }
    }


    /// <summary>
    /// What the store holds besides the positions, to continue the run later (an extension, or the run
    /// itself after a crash past a saved interim state): the tally of the closed positions without its
    /// digest rows, the number of signals, the capital line and the bookings.
    /// </summary>
    public sealed class State
    {
        public RunTally.State Tally { get; set; } = new();
        public int SignalCount { get; set; }
        public List<CryptoAssetSnapshot> Snapshots { get; set; } = [];
        public List<CryptoAssetAdjustment> Adjustments { get; set; } = [];
        /// <summary>Per table (type name) the last Id handed out, so a run that goes on never hands one out twice.</summary>
        public Dictionary<string, long> LastIds { get; set; } = [];
    }


    /// <summary>
    /// The state of the store right now (see <see cref="State"/>). Taken in the serial part of the
    /// replay, at the same moment as the open positions, so the two fit together.
    /// </summary>
    public static State CaptureState()
    {
        lock (stateLock)
        {
            return new State
            {
                Tally = tally.ToState(),
                SignalCount = signalCount,
                Snapshots = [.. Snapshots.OrderBy(s => s.SnapshotDate).ThenBy(s => s.Id)],
                Adjustments = [.. Adjustments.OrderBy(a => a.EventTime).ThenBy(a => a.Id)],
                LastIds = Counters.ToDictionary(c => c.Key.Name, c => Interlocked.Read(ref c.Value.Last)),
            };
        }
    }


    /// <summary>
    /// Continue a run from a saved state, right after <see cref="Start"/>: the tally with the digest
    /// rows of its closed positions (<paramref name="digestRows"/>), the capital line, the bookings, the
    /// number of signals and the positions that were open. The Id counters go above every Id of the
    /// saved state, so no Id is handed out twice within the run.
    /// </summary>
    public static void Resume(State state, IReadOnlyList<string> digestRows, IEnumerable<CryptoPosition> positions,
        IReadOnlyDictionary<Type, long> highestIds)
    {
        lock (stateLock)
        {
            if (!Active)
                throw new InvalidOperationException("The run store is not started");

            tally = RunTally.FromState(state.Tally, digestRows);
            signalCount = state.SignalCount;
            Snapshots.Clear();
            Snapshots.AddRange(state.Snapshots);
            Adjustments.Clear();
            Adjustments.AddRange(state.Adjustments);
            foreach (CryptoPosition position in positions)
                Positions[position.Id] = position;

            Dictionary<Type, long> highest = new(highestIds);
            foreach (Type type in Counters.Keys)
            {
                if (state.LastIds.TryGetValue(type.Name, out long last))
                    highest[type] = Math.Max(highest.GetValueOrDefault(type), last);
            }
            highest[typeof(CryptoAssetSnapshot)] = Math.Max(highest.GetValueOrDefault(typeof(CryptoAssetSnapshot)),
                state.Snapshots.Select(r => (long)r.Id).DefaultIfEmpty(0).Max());
            highest[typeof(CryptoAssetAdjustment)] = Math.Max(highest.GetValueOrDefault(typeof(CryptoAssetAdjustment)),
                state.Adjustments.Select(r => (long)r.Id).DefaultIfEmpty(0).Max());
            foreach ((Type type, long id) in highest)
            {
                Type key = RunType(type) ?? throw new ArgumentException($"{type.Name} is not a row of a run");
                Counter counter = Counters[key];
                if (id > Interlocked.Read(ref counter.Last))
                    Interlocked.Exchange(ref counter.Last, id);
            }
        }
    }


    /// <summary>
    /// The end of the run: a line of every position that is left (the open ones valued at the price of
    /// the last day of the capital line), and from now on rows go to the database again.
    /// The result waits for <see cref="TakeResult"/>.
    /// </summary>
    public static void Close()
    {
        lock (stateLock)
        {
            if (!Active)
                return;
            Active = false;
            closedResult = BuildResult(final: true);
            Positions.Clear();
        }
    }


    /// <summary>
    /// The result of the run - the closed one after <see cref="Close"/>, or the state of right now
    /// while the run is going (the Results grid). Null when the store does not hold this run.
    /// After the run the result is handed out once and the store is empty again.
    /// </summary>
    public static RunResult? TakeResult(int runId)
    {
        lock (stateLock)
        {
            if (RunId != runId)
                return null;
            if (Active)
                return BuildResult(final: false);

            RunResult? result = closedResult;
            ClearState();
            return result;
        }
    }


    /// <summary>Forget everything (also a result that was never taken).</summary>
    public static void Clear()
    {
        lock (stateLock)
        {
            Active = false;
            ClearState();
        }
    }


    private static void ClearState()
    {
        Positions.Clear();
        tally = new RunTally();
        Snapshots.Clear();
        Adjustments.Clear();
        signalCount = 0;
        closedResult = null;
        RunId = null;
    }


    /// <summary>True when this object is a row of the run that stays in memory.</summary>
    public static bool Holds(object entity) => Active && RunType(entity.GetType()) != null;


    /// <summary>
    /// A new row that needs its Id at once (a position, part or step): what an insert did.
    /// </summary>
    public static void Insert(object entity)
    {
        Type type = RunType(entity.GetType())
            ?? throw new ArgumentException($"{entity.GetType().Name} is not a row of a run", nameof(entity));
        if (GetId(entity) == 0)
            NewId(type, entity);
    }


    /// <summary>
    /// A row from the save queue, at the moment the flush would have written it: the same rules as
    /// ThreadSaveObjects.WriteObject, without the database. A negative Id means delete (a zone); 0
    /// means new; a positive Id is an update and needs nothing. An asset that is no longer in the
    /// asset list is a delete as well.
    /// </summary>
    public static void Save(object entity)
    {
        Type type = RunType(entity.GetType())
            ?? throw new ArgumentException($"{entity.GetType().Name} is not a row of a run", nameof(entity));
        int id = GetId(entity);

        if (entity is CryptoZone zone)
        {
            if (id < 0)
                zone.Id = Math.Abs(id);
            else if (id == 0)
            {
                zone.EmulatorRunId = RunId;
                NewId(type, entity);
            }
            return;
        }

        if (entity is CryptoAsset asset && !Trader.PaperAssets.IsHeld(asset))
            return;

        if (id == 0)
        {
            NewId(type, entity);
            if (entity is CryptoSignal)
                Interlocked.Increment(ref signalCount);
        }
    }


    /// <summary>
    /// The next number for a paper order or trade (CryptoDatabase.CreateNewUniqueId during a run). It is
    /// saved with the other counters in the state of the run, so a run that goes on never hands one out twice.
    /// </summary>
    public static string NextUniqueId() => Interlocked.Increment(ref Counters[typeof(CryptoSequence)].Last).ToString();


    private static void NewId(Type type, object entity)
    {
        long id = Interlocked.Increment(ref Counters[type].Last);
        SetId(entity, (int)id);
        if (entity is CryptoPosition position)
            Positions[position.Id] = position;
    }


    /// <summary>
    /// Count the positions that are closed and have left the position list (end of a minute, in the
    /// serial part of the replay), and let them go. A position that closed but is still listed can be
    /// reopened, so it waits until it is gone.
    /// </summary>
    public static void ReduceClosed()
    {
        if (!Active || Positions.IsEmpty)
            return;

        lock (stateLock)
        {
            foreach (CryptoPosition position in Positions.Values)
            {
                if (position.CloseTime == null || IsListed(position))
                    continue;
                tally.Add(RunPosition.FromPosition(position, endPrice: null));
                Positions.TryRemove(position.Id, out _);
            }
        }
    }


    private static bool IsListed(CryptoPosition position)
    {
        foreach (CryptoPosition listed in position.Symbol.Exchange.Data.PositionList.Values)
        {
            if (ReferenceEquals(listed, position))
                return true;
        }
        return false;
    }


    /// <summary>
    /// The capital of one day, replacing what that day already had (AssetSnapshotTools.Capture).
    /// </summary>
    public static void ReplaceSnapshotDay(DateTime day, List<CryptoAssetSnapshot> rows)
    {
        lock (stateLock)
        {
            Snapshots.RemoveAll(s => s.SnapshotDate == day);
            foreach (CryptoAssetSnapshot row in rows)
            {
                NewId(typeof(CryptoAssetSnapshot), row);
                Snapshots.Add(row);
            }
        }
    }


    /// <summary>A manual booking (AssetAdjustmentTools.Record).</summary>
    public static void AddAdjustment(CryptoAssetAdjustment adjustment)
    {
        lock (stateLock)
        {
            NewId(typeof(CryptoAssetAdjustment), adjustment);
            Adjustments.Add(adjustment);
        }
    }


    /// <summary>The capital line of the run so far, in date order (the rows, as the table would have them).</summary>
    public static List<CryptoAssetSnapshot> SnapshotsOf(int runId)
    {
        lock (stateLock)
            return RunId == runId ? [.. Snapshots.OrderBy(s => s.SnapshotDate).ThenBy(s => s.Id)] : [];
    }


    /// <summary>The manual bookings of the run so far, in time order.</summary>
    public static List<CryptoAssetAdjustment> AdjustmentsOf(int runId)
    {
        lock (stateLock)
            return RunId == runId ? [.. Adjustments.OrderBy(a => a.EventTime).ThenBy(a => a.Id)] : [];
    }


    /// <summary>True when the capital line and the bookings of this run are kept here (not in the database).</summary>
    public static bool HoldsRun(int? runId)
    {
        lock (stateLock)
            return runId != null && RunId == runId && (Active || closedResult != null);
    }


    // Under stateLock
    private static RunResult BuildResult(bool final)
    {
        Dictionary<string, decimal> endPrices = RunPosition.EndPrices(Snapshots);
        List<RunPosition> open = [];
        foreach (CryptoPosition position in Positions.Values)
        {
            // Closed but still in the position list at the end: counted now. While the run goes it stays
            // in the list handed out, and RunStatistics counts it on a copy of the tally
            if (position.CloseTime != null && final)
            {
                tally.Add(RunPosition.FromPosition(position, endPrice: null));
                continue;
            }
            decimal? endPrice = endPrices.TryGetValue(position.Symbol.Base, out decimal price) ? price : null;
            open.Add(RunPosition.FromPosition(position, endPrice));
        }
        open.Sort((a, b) => a.Id.CompareTo(b.Id));

        // While the run goes (the Results grid) the tally itself is handed out, not a copy: it is read
        // in the serial part of the replay, where nothing adds to it at the same time
        return new RunResult(RunId ?? 0, tally, open, signalCount,
            [.. Snapshots.OrderBy(s => s.SnapshotDate).ThenBy(s => s.Id)],
            [.. Adjustments.OrderBy(a => a.EventTime).ThenBy(a => a.Id)]);
    }


    private static long HighestId(CryptoDatabase database, string table)
    {
        long rows = database.Connection.ExecuteScalar<long?>($"select max(Id) from [{table}]") ?? 0;
        long sequence = database.Connection.ExecuteScalar<long?>(
            "select seq from sqlite_sequence where name = @table", new { table }) ?? 0;
        return Math.Max(rows, sequence);
    }


    private static Type? RunType(Type type)
    {
        for (Type? t = type; t != null; t = t.BaseType)
        {
            if (Counters.ContainsKey(t))
                return t;
        }
        return null;
    }


    // Without the brackets of a reserved name ("[Order]"), as sqlite_sequence has it
    private static string TableName(Type type) => type.GetCustomAttribute<TableAttribute>()?.Name.Trim('[', ']')
        ?? throw new InvalidOperationException($"{type.Name} has no [Table] attribute");


    private static readonly ConcurrentDictionary<Type, PropertyInfo> IdProperties = new();

    private static PropertyInfo IdProperty(Type type) => IdProperties.GetOrAdd(type, t =>
        t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"{t.Name} has no Id"));

    private static int GetId(object entity) => (int)IdProperty(entity.GetType()).GetValue(entity)!;

    private static void SetId(object entity, int id) => IdProperty(entity.GetType()).SetValue(entity, id);
}
