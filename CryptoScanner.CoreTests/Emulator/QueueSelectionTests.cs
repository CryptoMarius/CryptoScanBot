using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Emulator.Engine;

using Dapper;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// Hold, release and "Extend to…" for a selection of runs (30-12-2026): the end date of the row stands in
/// for the stored state, which is never read, and a run the queue took in the meantime is left alone.
/// </summary>
[TestClass]
[DoNotParallelize]
public class QueueSelectionTests
{
    private string _savedFolder = "";
    private string _folder = "";

    [TestInitialize]
    public void Setup()
    {
        _savedFolder = GlobalData.AppDataFolder;
        _folder = Path.Combine(_savedFolder, "QueueSelection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        GlobalData.AppDataFolder = _folder;

        using var database = new CryptoDatabase();
        database.Open();
        database.Connection.Execute(EmulatorRunTable.CreateSql("EmulatorRun"));
        database.Connection.Execute(EmulatorRunTable.CreateGridIndexSql);
        database.Connection.Execute(EmulatorRunStateTable.CreateSql);
        // The stored state is deliberately no valid state: reading it would fail
        Add(database, 1, "completed", finished: true, state: "not a state");
        Add(database, 2, "completed", finished: true, state: null);
        Add(database, 3, "interrupted, saved up to 2026-05-01", finished: true, state: "not a state");
        Add(database, 4, "cancelled", finished: true, state: "not a state");
        Add(database, 5, "queued", finished: false, state: "not a state");
        Add(database, 6, "draft", finished: false, state: null);
        Add(database, 7, "saved up to 2026-05-01", finished: false, state: "not a state");
    }

    [TestCleanup]
    public void Cleanup()
    {
        GlobalData.AppDataFolder = _savedFolder;
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    private static void Add(CryptoDatabase database, int id, string result, bool finished, string? state)
    {
        database.Connection.Execute(
            "insert into EmulatorRun (Id, StartedAt, FinishedAt, Label, FromDate, ToDate, Result, ConfigJson, SettingsJson, StartCapital) " +
            "values (@id, '2026-06-01 00:00:00', @finishedAt, 'run', '2026-01-01 00:00:00', '2026-05-01 00:00:00', @result, '{}', '{\"a\":1}', 500)",
            new { id, result, finishedAt = finished ? "2026-06-02 00:00:00" : null });
        if (state != null)
            EmulatorRunStateTable.Save(database.Connection, id, state);
    }

    private static (string Result, int? Priority) Status(int id)
    {
        using var database = new CryptoDatabase();
        database.Open();
        return database.Connection.QuerySingle<(string, int?)>("select Result, QueuePriority from EmulatorRun where Id = @id", new { id });
    }

    [TestMethod]
    public void ReasonsComeFromTheRow()
    {
        int[] ids = [1, 2, 3, 4, 5, 7, 99];
        using var database = new CryptoDatabase();
        database.Open();
        var rows = EmulatorRerunQueue.LoadExtendRows(ids, database);

        var later = EmulatorRerunQueue.ExtendReasons(ids, new DateTime(2026, 6, 1), rows);
        Assert.AreEqual((null, true), later[1]);
        Assert.AreEqual((null, false), later[2]);
        Assert.AreEqual((null, true), later[3]);
        foreach (int id in new[] { 4, 5, 7, 99 })
            Assert.IsNotNull(later[id].Reason, $"run {id}");

        var same = EmulatorRerunQueue.ExtendReasons(ids, new DateTime(2026, 5, 1), rows);
        Assert.AreEqual("the run already goes up to 2026-05-01", same[1].Reason);
        Assert.IsNull(same[2].Reason);
    }

    [TestMethod]
    public void ExtendQueuesInOrderAndKeepsTheRest()
    {
        var result = EmulatorRerunQueue.QueueExtend([3, 4, 1], new DateTime(2026, 6, 1), first: false);

        CollectionAssert.AreEqual(new[] { 3, 1 }, result.Queued);
        Assert.HasCount(1, result.Skipped);
        Assert.AreEqual("queued", Status(3).Result);
        Assert.IsTrue(Status(3).Priority < Status(1).Priority);
        using var database = new CryptoDatabase();
        database.Open();
        var row = database.Connection.QuerySingle<(string State, string Settings, double Capital, DateTime ToDate, string? Finished)>(
            "select StateJson, SettingsJson, StartCapital, ToDate, FinishedAt from EmulatorRun join EmulatorRunState on RunId = EmulatorRun.Id where EmulatorRun.Id = 1");
        Assert.AreEqual(("not a state", "{\"a\":1}", 500d, new DateTime(2026, 6, 1), (string?)null), row);
    }

    [TestMethod]
    public void HoldAndReleaseOnlyTouchPreparedRuns()
    {
        Assert.AreEqual(2, EmulatorDb.SetQueueStatuses([5, 6, 7, 1], EmulatorDb.HoldResult, null));
        Assert.AreEqual("hold", Status(5).Result);
        Assert.AreEqual("hold", Status(6).Result);
        Assert.AreEqual("saved up to 2026-05-01", Status(7).Result);
        Assert.AreEqual("completed", Status(1).Result);

        Assert.AreEqual(2, EmulatorDb.SetQueueStatuses([6, 5], EmulatorDb.QueuedResult, 10));
        Assert.AreEqual(("queued", (int?)10), Status(6));
        Assert.AreEqual(("queued", (int?)11), Status(5));

        EmulatorDb.HoldIfQueued(5);
        EmulatorDb.HoldIfQueued(1);
        Assert.AreEqual("hold", Status(5).Result);
        Assert.AreEqual("completed", Status(1).Result);
    }

    /// <summary>Avalonia drops the binding of a row out of view while it handles an event (30-12-2026).</summary>
    [TestMethod]
    public void ListenerMayLeaveDuringTheNotifications()
    {
        CryptoScanner.Emulator.ViewModels.RunRow row = new() { Id = 1 };
        int calls = 0;
        void Leave(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            calls++;
            row.PropertyChanged -= Leave;
        }
        row.PropertyChanged += Leave;

        row.CopyQueueFieldsFrom(new() { Id = 1, Description = "new", Result = "queued", QueuePriority = 3 });

        Assert.AreEqual(1, calls);
        Assert.AreEqual(("new", "queued", (int?)3), (row.Description, row.Result, row.QueuePriority));
    }
}
