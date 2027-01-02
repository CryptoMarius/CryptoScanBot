using CryptoScanner.Core.Context;
using CryptoScanner.Core.Model;

using Dapper.Contrib.Extensions;

using Microsoft.Data.Sqlite;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;

namespace CryptoScanner.Core.Core;

// The database Sqlite is not the best when working with heavy multithreaded applications.
// There is basicly only one 1 write transaction allowed, that is not sufficient.
// (in effect (&currently) this goes only wrong for inserting signals in parrallel)
// In effect this is just a stupid workaround the database limitations
// Simple and effective but still kind of stupid..
// Extendable to other objects who dont require an immediatie id

public class ThreadSaveObjects
{

    private readonly BlockingCollection<object> Queue = [];
    private readonly CancellationTokenSource cancellationToken = new();


    public void Stop()
    {
        cancellationToken.Cancel();
        //GlobalData.AddTextToLogTab(string.Format("Stop saving objects"));
    }


    public void AddToQueue(object o)
    {
        Queue.Add(o);
    }


    /// <summary>
    /// Emulator only: the writes of the trader go through this queue instead of straight to the
    /// database (see <see cref="TradeWrites"/>). Set by the emulator; the live scanner leaves it off,
    /// its background worker would otherwise write them at an unknown moment.
    /// </summary>
    public bool DeferTradeWrites { get; set; }

    // The objects waiting for the next Flush, by reference: an object that changes several times in a
    // minute is written once, with the state it has at the flush.
    private readonly ConcurrentDictionary<object, byte> deferred = new(ReferenceEqualityComparer.Instance);

    /// <summary>Queue this object for the next <see cref="Flush"/>, once per flush however often it is offered.</summary>
    public void Defer(object o)
    {
        if (deferred.TryAdd(o, 0))
            Queue.Add(o);
    }


    /// <summary>
    /// Persist one queued object inside an existing transaction. Shared by the background
    /// <see cref="Execute"/> worker and the synchronous <see cref="Flush"/> path so the
    /// insert/update/delete rules (negative Id = delete, 0 = insert, positive = update) live
    /// in exactly one place.
    /// </summary>
    // Cached persisted double/double? properties per type (excludes Dapper [Computed] / [Write(false)]).
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PersistedDoubleProps = new();

    private static PropertyInfo[] GetPersistedDoubleProps(Type type) =>
        PersistedDoubleProps.GetOrAdd(type, t => t
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite
                && (p.PropertyType == typeof(double) || p.PropertyType == typeof(double?))
                && p.GetCustomAttribute<ComputedAttribute>() == null
                && (p.GetCustomAttribute<WriteAttribute>()?.Write ?? true))
            .ToArray());

    /// <summary>
    /// SQLite rejects NaN/Infinity ("Cannot store 'NaN' values"). An indicator occasionally yields a
    /// NaN (e.g. a divide-by-zero in a surface/slope calc) which then lands in a persisted double of a
    /// CryptoSignal. Scrub those just before writing: NaN/Inf -> null for nullable doubles, -> 0 for
    /// non-nullable, so one bad value can't abort the whole batch.
    /// </summary>
    private static void SanitizeDoubles(object o)
    {
        foreach (PropertyInfo p in GetPersistedDoubleProps(o.GetType()))
        {
            object? val = p.GetValue(o);
            if (val == null)
                continue;
            double d = (double)val;
            if (double.IsNaN(d) || double.IsInfinity(d))
                p.SetValue(o, p.PropertyType == typeof(double?) ? null : (object)0.0);
        }
    }

    private static void WriteObject(CryptoDatabase databaseThread, SqliteTransaction transaction, object o)
    {
        SanitizeDoubles(o);

        if (o is CryptoSignal signal)
        {
            if (signal.Id == 0)
                databaseThread.Connection.Insert(signal, transaction);
            else
                databaseThread.Connection.Update(signal, transaction);
        }
        else if (o is Model.CryptoExchange exchange)
        {
            if (exchange.Id == 0)
                databaseThread.Connection.Insert(exchange, transaction);
            else
                databaseThread.Connection.Update(exchange, transaction);
        }
        else if (o is CryptoSymbol symbol)
        {
            if (symbol.Id < 0)
            {
                symbol.Id = Math.Abs(symbol.Id);
                databaseThread.Connection.Delete(symbol, transaction);
            }
            else if (symbol.Id == 0)
                databaseThread.Connection.Insert(symbol, transaction);
            else
                databaseThread.Connection.Update(symbol, transaction);
        }
        else if (o is CryptoPosition position)
        {
            if (position.Id == 0)
                databaseThread.Connection.Insert(position, transaction);
            else
                databaseThread.Connection.Update(position, transaction);
        }
        // The trader's rows, only queued here through TradeWrites (emulator). A part or step is
        // always inserted directly (its Id links it), an order or trade is inserted here, and an
        // asset decides at this moment whether it is still held (see PaperAssets.WriteDeferredAsset).
        else if (o is CryptoPositionPart part)
        {
            if (part.Id == 0)
                databaseThread.Connection.Insert(part, transaction);
            else
                databaseThread.Connection.Update(part, transaction);
        }
        else if (o is CryptoPositionStep step)
        {
            if (step.Id == 0)
                databaseThread.Connection.Insert(step, transaction);
            else
                databaseThread.Connection.Update(step, transaction);
        }
        else if (o is CryptoOrder order)
        {
            if (order.Id == 0)
                databaseThread.Connection.Insert(order, transaction);
            else
                databaseThread.Connection.Update(order, transaction);
        }
        else if (o is CryptoTrade trade)
        {
            if (trade.Id == 0)
                databaseThread.Connection.Insert(trade, transaction);
            else
                databaseThread.Connection.Update(trade, transaction);
        }
        else if (o is CryptoAsset asset)
        {
            Trader.PaperAssets.WriteDeferredAsset(databaseThread, transaction, asset);
        }
        else if (o is CryptoZone zone)
        {
            if (zone.Id < 0)
            {
                zone.Id = Math.Abs(zone.Id);
                databaseThread.Connection.Delete(zone, transaction);
            }
            else if (zone.Id == 0)
            {
                // Tag every new zone with the run that created it (NULL when live). Single chokepoint so
                // all zone sources (DLZ/FVG/SMC) are covered without touching each creation site. During
                // a backtest CurrentEmulatorRunId is the active run; LoadZonesForSymbol then loads only
                // that run's zones, keeping runs isolated and reproducible.
                zone.EmulatorRunId = GlobalData.CurrentEmulatorRunId;
                databaseThread.Connection.Insert(zone, transaction);
            }
            else
                databaseThread.Connection.Update(zone, transaction);
        }
    }


    /// <summary>
    /// Synchronously writes everything currently queued and returns once the queue is empty.
    /// The live scanner persists on a background thread (<see cref="Execute"/>) with a 250 ms
    /// batch delay, but the emulator needs the DB to be current the moment it is read again:
    /// <see cref="Zones.ZoneDlz.LoadZonesForSymbol"/> resets and reloads every zone from the DB
    /// on each zone calculation, so a zone diff queued this tick MUST be on disk before the next
    /// LoadZonesForSymbol runs, otherwise it is reset away. The emulator therefore calls Flush()
    /// on the replay thread at the tick boundaries instead of starting the Execute worker. It is
    /// a no-op (and opens no DB connection) when nothing was queued, so an empty tick stays cheap.
    /// </summary>
    public void Flush()
    {
        // The positions of an emulator run that are closed and gone from the position list are reduced
        // to their line for the totals (RunStore); cheap when there is nothing to do.
        RunStore.ReduceClosed();

        if (Queue.Count == 0)
            return;

        List<object> list = [];
        while (Queue.TryTake(out object? x))
            list.Add(x);
        // Taken out of the queue, so a change from now on has to queue the object again.
        deferred.Clear();

        // The rows an emulator run keeps in memory get here what the write would have given them (an
        // Id for a new row); only the rest - symbols, the exchange - still goes to the database.
        if (RunStore.Active)
        {
            List<object> toDatabase = [];
            foreach (object o in list)
            {
                if (RunStore.Holds(o))
                    RunStore.Save(o);
                else
                    toDatabase.Add(o);
            }
            list = toDatabase;
        }
        if (list.Count == 0)
            return;

        // Profiling: break the emulator's per-tick synchronous persist down into connection-open,
        // the actual Insert/Update/Delete loop, and the commit — so PipelineProfiler can report real
        // database activity instead of it being invisible inside the "trade" pipeline bucket. No-op
        // (PipelineProfiler.Enabled == false) on the live scanner, which never calls Flush() anyway
        // (it uses Execute() instead).
        long t0 = Stopwatch.GetTimestamp();
        using CryptoDatabase databaseThread = new();
        databaseThread.Open();
        long t1 = Stopwatch.GetTimestamp();
        var transaction = databaseThread.BeginTransaction();
        try
        {
            foreach (var o in list)
                WriteObject(databaseThread, transaction, o);
            long t2 = Stopwatch.GetTimestamp();
            transaction.Commit();
            long t3 = Stopwatch.GetTimestamp();
            PipelineProfiler.RecordDbFlush(t1 - t0, t2 - t1, t3 - t2, list.Count);
        }
        catch (Exception error)
        {
            transaction.Rollback();
            ScannerLog.Logger.Error(error, "");
            GlobalData.AddErrorToLogTab($"ThreadSaveObjects (flush) ERROR {error.Message}");
        }
    }


    public void Execute()
    {
        //GlobalData.AddTextToLogTab("Starting task for saving objects");
        try
        {
            CryptoDatabase databaseThread = new();
            try
            {
                databaseThread.Open();
                foreach (object obj in Queue.GetConsumingEnumerable(cancellationToken.Token))
                {
                    // try to take multiple items (because the transaction is expensive)
                    List<object> list = [];
                    list.Add(obj);
                    while (Queue.Count > 0 && Queue.TryTake(out object? x))
                        list.Add(x);


                    // The signals inserted (not updated) in this transaction, for the SignalR broadcast below
                    List<CryptoSignal> newSignals = [];
                    var transaction = databaseThread.BeginTransaction();
                    try
                    {
                        foreach (var o in list)
                        {
                            bool isInsert = o is CryptoSignal { Id: 0 };
                            WriteObject(databaseThread, transaction, o);
                            if (isInsert)
                                newSignals.Add((CryptoSignal)o);
                        }
                        transaction.Commit();
                    }
                    catch (Exception error)
                    {
                        // Nothing was stored, so there is nothing to report either
                        newSignals.Clear();
                        transaction.Rollback();
                        ScannerLog.Logger.Error(error, "");
                    }

                    // Only after the commit: the receiver gets the real Id and can find the record
                    // in the database right away. Does not wait for the receiver.
                    foreach (CryptoSignal signal in newSignals)
                        GlobalData.SignalRService?.BroadcastSignal(signal);

                    Thread.Sleep(250);
                }
            }
            finally
            {
                databaseThread.Close();
            }
        }
        catch (OperationCanceledException)
        {
            // niets..
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "");
            GlobalData.AddErrorToLogTab($"ThreadSaveObjects ERROR {error.Message}");
        }

        GlobalData.AddTextToLogTab("ThreadSaveObjects thread exit");
    }
}