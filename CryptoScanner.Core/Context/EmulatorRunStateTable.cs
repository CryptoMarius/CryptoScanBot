using Dapper;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.Core.Context;

/// <summary>
/// The table EmulatorRunState (30-12-2026, database version 127): the state an emulator run ended with,
/// one row per run that has one, so the run can be extended later. It was the column
/// EmulatorRun.RunStateJson. SQLite writes a row as a whole, so putting a run on hold or queueing it
/// rewrote its state of 3 to 5 MB as well, which nothing had changed.
/// <para>
/// RunId is a column of its own with a unique index, and not the primary key: whether a run has a state is
/// then answered from that index, without a disk seek into the large rows.
/// </para>
/// </summary>
public static class EmulatorRunStateTable
{
    /// <summary>
    /// CREATE TABLE. Deleting a run takes its state along: a state left behind would belong to the wrong
    /// run once the Ids start at 1 again (EmulatorDb.DeleteAllRuns).
    /// </summary>
    public const string CreateSql =
        "CREATE TABLE IF NOT EXISTS [EmulatorRunState] (" +
        "Id INTEGER primary key autoincrement not null," +
        "RunId INTEGER NOT NULL UNIQUE," +
        "StateJson TEXT NOT NULL," +
        "FOREIGN KEY(RunId) REFERENCES EmulatorRun(Id) ON DELETE CASCADE" +
        ")";

    /// <summary>Whether the run with the Id in <paramref name="runId"/> (a column or parameter) has a state.</summary>
    public static string ExistsSql(string runId) =>
        $"exists (select 1 from EmulatorRunState where EmulatorRunState.RunId = {runId})";

    /// <summary>Stores the state of a run, in place of the one it had.</summary>
    public static void Save(SqliteConnection connection, int runId, string state, SqliteTransaction? transaction = null) =>
        connection.Execute("insert into EmulatorRunState (RunId, StateJson) values (@runId, @state) " +
            "on conflict (RunId) do update set StateJson = excluded.StateJson", new { runId, state }, transaction);

    /// <summary>The state of a run as stored, or null when it has none.</summary>
    public static string? Load(SqliteConnection connection, int runId) =>
        connection.QueryFirstOrDefault<string?>("select StateJson from EmulatorRunState where RunId = @runId", new { runId });
}
