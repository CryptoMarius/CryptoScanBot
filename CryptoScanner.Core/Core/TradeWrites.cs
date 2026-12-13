using CryptoScanner.Core.Context;

using Dapper.Contrib.Extensions;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.Core.Core;

/// <summary>
/// The writes of the trader (positions, parts, steps, orders, trades and the paper balances), either
/// straight to the database or, in the emulator, through the save queue.
/// <para>
/// In the emulator nothing reads these rows back while a run is going: orders and trades live in the
/// position (TradeTools.LoadOrdersFromDatabaseAndExchangeAsync skips the database there), the balances
/// live in the exchange's AssetList, and the rows are only read after the run (PositionDigest,
/// RunCapitalUse). Every fill still cost several separate commits on the one SQLite writer, from all
/// phase A threads at once and partly under the AssetListSemaphore. The emulator therefore switches on
/// <see cref="ThreadSaveObjects.DeferTradeWrites"/>: an update or a new order/trade is queued, each
/// object once however often it changed, and written with its latest state in the one transaction of
/// the next <see cref="ThreadSaveObjects.Flush"/> at the end of the minute.
/// </para>
/// <para>
/// Inserts of positions, parts and steps stay direct: their Id is needed at once to link them. The
/// live scanner never switches this on, it writes exactly as before.
/// Since 11-12-2026 the emulator keeps every row of a run in memory instead (<see cref="RunStore"/>):
/// an update needs nothing, an insert only gives the row its Id (<see cref="InsertPositionRow"/>).
/// </para>
/// </summary>
public static class TradeWrites
{
    /// <summary>True when the writes go through the save queue (emulator only).</summary>
    public static bool Deferred => GlobalData.ThreadSaveObjects?.DeferTradeWrites == true;

    /// <summary>
    /// Update the row of this object now, or at the next flush in the emulator. A row the emulator
    /// keeps in memory needs no write at all (RunStore).
    /// </summary>
    public static void Update<T>(CryptoDatabase database, T entity, SqliteTransaction? transaction = null) where T : class
    {
        if (RunStore.Holds(entity))
            return;
        if (Deferred)
            GlobalData.ThreadSaveObjects!.Defer(entity);
        else
            database.Connection.Update(entity, transaction);
    }


    /// <summary>
    /// Insert a new position, part or step now, or in the emulator only give it its Id (RunStore).
    /// </summary>
    public static void InsertPositionRow<T>(CryptoDatabase database, T entity) where T : class
    {
        if (RunStore.Holds(entity))
            RunStore.Insert(entity);
        else
            database.Connection.Insert(entity);
    }

    /// <summary>
    /// Insert a new order or trade now, or at the next flush in the emulator. Only for rows whose Id
    /// nothing uses before the flush.
    /// </summary>
    public static void Insert<T>(CryptoDatabase database, T entity) where T : class
    {
        if (Deferred)
            GlobalData.ThreadSaveObjects!.Defer(entity);
        else
            database.Connection.Insert(entity);
    }
}
