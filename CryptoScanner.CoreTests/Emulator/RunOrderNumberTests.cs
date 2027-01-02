using System.Collections.Concurrent;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

using Dapper;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The numbers of paper orders and trades: a run counts them in memory and saves the last one with its
/// state, outside a run (the live scanner) the database hands out each number.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RunOrderNumberTests : TestBase
{
    [TestInitialize]
    public void Prepare()
    {
        InitTestSession();
        RunStore.Clear();
    }

    [TestCleanup]
    public void Cleanup() => RunStore.Clear();

    private static CryptoDatabase OpenDatabase()
    {
        CryptoDatabase database = new();
        database.Open();
        return database;
    }

    private static long Sequence(CryptoDatabase database) =>
        database.Connection.ExecuteScalar<long?>("select seq from sqlite_sequence where name = 'Sequence'") ?? 0;

    [TestMethod]
    public void OutsideARunTheDatabaseHandsOutEveryNumber()
    {
        using CryptoDatabase database = OpenDatabase();
        long first = long.Parse(database.CreateNewUniqueId());
        for (int i = 1; i <= 5; i++)
            Assert.AreEqual(first + i, long.Parse(database.CreateNewUniqueId()));
        Assert.AreEqual(first + 5, Sequence(database));
    }

    [TestMethod]
    public void ARunCountsAboveTheDatabaseAndWritesNothing()
    {
        using CryptoDatabase database = OpenDatabase();
        long before = long.Parse(database.CreateNewUniqueId());
        RunStore.Start(database, 1);

        long previous = before;
        for (int i = 0; i < 1000; i++)
        {
            long id = long.Parse(database.CreateNewUniqueId());
            Assert.IsTrue(id > previous, $"{id} after {previous}");
            previous = id;
        }
        Assert.AreEqual(before, Sequence(database));
    }

    [TestMethod]
    public void ARunThatGoesOnContinuesAfterItsLastNumber()
    {
        using CryptoDatabase database = OpenDatabase();
        RunStore.Start(database, 1);
        // Far above the counter of this process, as after a restart of the emulator
        RunStore.State state = RunStore.CaptureState();
        Assert.IsTrue(state.LastIds.ContainsKey(nameof(CryptoSequence)));
        long last = state.LastIds[nameof(CryptoSequence)] + 50_000;
        state.LastIds[nameof(CryptoSequence)] = last;

        RunStore.Start(database, 1);
        RunStore.Resume(state, [], [], new Dictionary<Type, long>());
        Assert.AreEqual(last + 1, long.Parse(database.CreateNewUniqueId()));
    }

    /// <summary>An extension of a run from before 01-01-2027: its numbers came from the database.</summary>
    [TestMethod]
    public void AnOldRunWithoutItsLastNumberContinuesAboveTheDatabase()
    {
        using CryptoDatabase database = OpenDatabase();
        long old = long.Parse(database.CreateNewUniqueId());
        RunStore.Start(database, 1);
        RunStore.State state = RunStore.CaptureState();
        state.LastIds.Remove(nameof(CryptoSequence));

        RunStore.Start(database, 1);
        RunStore.Resume(state, [], [], new Dictionary<Type, long>());
        Assert.IsTrue(long.Parse(database.CreateNewUniqueId()) > old);
    }

    [TestMethod]
    public void NumbersStayUniqueOverThreads()
    {
        using CryptoDatabase start = OpenDatabase();
        RunStore.Start(start, 1);
        ConcurrentDictionary<string, byte> seen = new();
        Parallel.For(0, 8, _ =>
        {
            using CryptoDatabase database = OpenDatabase();
            for (int i = 0; i < 3000; i++)
                Assert.IsTrue(seen.TryAdd(database.CreateNewUniqueId(), 0));
        });
        Assert.AreEqual(24000, seen.Count);
    }
}
