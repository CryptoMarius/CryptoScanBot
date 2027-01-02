using CryptoScanner.Core.Context;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.ViewModels;

using Dapper;
using Dapper.Contrib.Extensions;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The Results grid gets everything from one index (database version 126) and never reads a run row,
/// which is megabytes large. The columns EquityStart and EquityEnd follow the stored equity curve.
/// </summary>
[TestClass]
public class EmulatorRunGridIndexTests
{
    private const string Curve = "{\"v\":1,\"rows\":[[\"2026-01-01\",100000],[\"2026-01-02\",99000.5],[\"2026-01-03\",101234.25]]}";

    private static SqliteConnection Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        return connection;
    }

    private static void AddRuns(SqliteConnection connection)
    {
        foreach ((int id, string? curve, string? state) in new[] { (1, Curve, "state"), (2, null, null), (3, "", null), (4, "damaged", "state") })
            connection.Execute("insert into EmulatorRun (Id, StartedAt, ConfigJson, EquityCurveJson, RunStateJson) values (@id, @started, '{}', @curve, @state)",
                new { id, started = $"2026-01-0{id} 00:00:00", curve, state });
    }

    private static void CheckValues(SqliteConnection connection)
    {
        List<RunRow> rows = connection.Query<RunRow>(RunResultsViewModel.RunSelect + RunResultsViewModel.RunSelectAll).AsList();
        CollectionAssert.AreEqual(new[] { 4, 3, 2, 1 }, rows.Select(r => r.Id).ToArray());
        Assert.AreEqual(100000m, rows[3].EquityStart);
        Assert.AreEqual(101234.25m, rows[3].EquityEnd);
        Assert.IsTrue(rows.Take(3).All(r => r.EquityStart == null && r.EquityEnd == null));
    }

    [TestMethod]
    public void GridNeverReadsTheRunRow()
    {
        using var connection = Open();
        connection.Execute(EmulatorRunTable.CreateSql("EmulatorRun"));
        connection.Execute(EmulatorRunTable.CreateGridIndexSql);
        connection.Execute(EmulatorRunStateTable.CreateSql);
        AddRuns(connection);
        CheckValues(connection);

        List<long> tableRoots = connection.Query<long>("select rootpage from sqlite_master where name in ('EmulatorRun', 'EmulatorRunState')").AsList();
        foreach (string sql in new[]
                 {
                     RunResultsViewModel.RunSelect + RunResultsViewModel.RunSelectAll,
                     $"select {RunRow.QueueColumns}, {EmulatorRunStateTable.ExistsSql("EmulatorRun.Id")} from EmulatorRun indexed by {EmulatorRunTable.GridIndexName} where StartedAt >= '' and +Id in (1, 2)",
                 })
        {
            // The program SQLite makes of the query: no column may come from the cursor on the table
            var program = connection.Query("explain " + sql).Select(o => ((string)o.opcode, (long)o.p1, (long)o.p2)).ToList();
            List<long> tableCursors = [.. program.Where(o => o.Item1 == "OpenRead" && tableRoots.Contains(o.Item3)).Select(o => o.Item2)];
            Assert.IsTrue(program.Any(o => o.Item1 == "Column"));
            Assert.IsFalse(program.Any(o => o.Item1 is "Column" or "NotExists" or "SeekRowid" && tableCursors.Contains(o.Item2)), sql);
        }
    }

    [TestMethod]
    public void ValuesFollowTheCurveOnAnUpdateOfTheWholeRow()
    {
        using var connection = Open();
        connection.Execute(EmulatorRunTable.CreateSql("EmulatorRun"));
        connection.Execute(EmulatorRunTable.CreateGridIndexSql);
        AddRuns(connection);

        CryptoEmulatorRun run = connection.Get<CryptoEmulatorRun>(2);
        run.EquityCurveJson = Curve;
        connection.Update(run);
        Assert.AreEqual(101234.25, connection.ExecuteScalar<double>("select EquityEnd from EmulatorRun where Id = 2"));
        Assert.AreEqual(2, connection.ExecuteScalar<int>("select count(*) from EmulatorRun where EquityEnd > 0"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)] // a database that had an early build of version 126
    public void MigrationFrom125AddsColumnsAndMovesTheState(bool early126)
    {
        using var database = new CryptoDatabase();
        database.Connection.Dispose();
        database.Connection = Open();
        CryptoDatabase.CreateTables(database);
        // Back to the table as version 125 had it
        database.Connection.Execute($"drop index {EmulatorRunTable.GridIndexName}");
        foreach ((string name, _) in EmulatorRunTable.GeneratedColumns)
            database.Connection.Execute($"alter table EmulatorRun drop column {name}");
        database.Connection.Execute("drop table EmulatorRunState");
        database.Connection.Execute("update Version set Version = 125");
        AddRuns(database.Connection);
        if (early126)
        {
            DatabaseMigration.Execute(database, 126);
            database.Connection.Execute("alter table EmulatorRun add HasRunState INTEGER GENERATED ALWAYS AS (typeof(RunStateJson) = 'text') VIRTUAL");
            database.Connection.Execute($"drop index {EmulatorRunTable.GridIndexName}");
            database.Connection.Execute($"create index {EmulatorRunTable.GridIndexName} on EmulatorRun(StartedAt, HasRunState)");
        }

        DatabaseMigration.Execute(database, 127);

        Assert.AreEqual(127, database.Connection.ExecuteScalar<int>("select Version from Version"));
        CheckValues(database.Connection);
        CollectionAssert.AreEqual(new[] { 1, 4 }, database.Connection.Query<int>("select RunId from EmulatorRunState order by RunId").ToArray());
        Assert.AreEqual("state", EmulatorRunStateTable.Load(database.Connection, 4));
        Assert.AreEqual(0, database.Connection.ExecuteScalar<int>("select count(*) from EmulatorRun where RunStateJson is not null"));

        // Saving again replaces the state, and deleting the run takes it along
        EmulatorRunStateTable.Save(database.Connection, 4, "newer");
        Assert.AreEqual("newer", EmulatorRunStateTable.Load(database.Connection, 4));
        database.Connection.Execute("delete from EmulatorRun where Id = 4");
        Assert.IsNull(EmulatorRunStateTable.Load(database.Connection, 4));
    }
}
