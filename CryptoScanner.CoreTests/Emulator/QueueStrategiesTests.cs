using CryptoScanner.Analyzers.Dbr;
using CryptoScanner.Analyzers.Stobb;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using Dapper.Contrib.Extensions;

using System.Text.Json;
using System.Text.Json.Nodes;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// A run and a queue entry can hold several strategies, also another one per side, like the scanner
/// (02-01-2027). "Run again" refused HyperLiquid run 289 (stobb long, stobb.multi short).
/// </summary>
[TestClass]
public class QueueStrategiesTests : TestBase
{
    private CryptoDatabase database = null!;
    private int runId;


    [TestInitialize]
    public void AddRun()
    {
        InitTestSession();
        RegisterAndEnablePlugin(new DbrPlugin());
        RegisterAndEnablePlugin(new StobbPlugin());
        RemoveBases();
        database = new CryptoDatabase();
        database.Open();
        runId = Insert(["stobb", "dbr"], ["stobb.multi"]);
    }


    [TestCleanup]
    public void RemoveRun()
    {
        QueueBaseline.Restore();
        database.Connection.Delete(new CryptoEmulatorRun { Id = runId });
        database.Dispose();
        RemoveBases();
    }


    private static void RemoveBases()
    {
        if (Directory.Exists(EmulatorQueueBase.Folder))
            Directory.Delete(EmulatorQueueBase.Folder, true);
    }


    private int Insert(string[] longs, string[] shorts)
    {
        JsonNode settings = JsonSerializer.SerializeToNode(GlobalData.Settings, global::CryptoScanner.Core.Json.JsonTools.JsonSerializerIndented)!;
        foreach (string part in new[] { "Signal", "Trading" })
        {
            settings[part]!["Long"]!["Strategy"] = JsonSerializer.SerializeToNode(longs);
            settings[part]!["Short"]!["Strategy"] = JsonSerializer.SerializeToNode(shorts);
        }
        return (int)database.Connection.Insert(new CryptoEmulatorRun
        {
            Label = "two strategies",
            FinishedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Result = "completed",
            ConfigJson = """{"FromDate": "2026-01-01", "ToDate": "2026-10-01", "BaseInterval": "1m"}""",
            SettingsJson = settings.ToJsonString(),
        });
    }


    private static void AssertSides(string[] longs, string[] shorts)
    {
        CollectionAssert.AreEqual(longs, GlobalData.Settings.Signal.Long.Strategy);
        CollectionAssert.AreEqual(longs, GlobalData.Settings.Trading.Long.Strategy);
        CollectionAssert.AreEqual(shorts, GlobalData.Settings.Signal.Short.Strategy);
        CollectionAssert.AreEqual(shorts, GlobalData.Settings.Trading.Short.Strategy);
    }


    /// <summary>The steps of the queue loop for one entry.</summary>
    private static void AssertEntry(EmulatorQueueEntry entry, string? snapshot, string[] longs, string[] shorts)
    {
        List<SignalGridExpander.Override> overrides = [];
        QueueBaseline.Install(snapshot);
        try
        {
            QueueStrategies.Install(entry);
            overrides = QueueEntryApplier.Apply(entry);
            AssertSides(longs, shorts);
        }
        finally
        {
            SignalGridExpander.Revert(overrides);
            QueueBaseline.Restore();
        }
    }


    private static EmulatorQueueEntry Read(string json)
    {
        string file = Path.Combine(Path.GetTempPath(), $"queue-strategies-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, json);
        try
        {
            return EmulatorQueueFile.LoadFrom(file).Single();
        }
        finally
        {
            File.Delete(file);
        }
    }


    [TestMethod]
    public void RunAgainKeepsTheStrategiesOfEachSide()
    {
        EmulatorRerunQueue.RepeatResult result = EmulatorRerunQueue.QueueRepeat([runId]);
        CollectionAssert.AreEqual(new List<int> { runId }, result.Queued, string.Join("; ", result.Skipped));

        QueueBaseline.Install(database.Connection.Get<CryptoEmulatorRun>(runId).SettingsJson);
        AssertSides(["stobb", "dbr"], ["stobb.multi"]);
    }


    [TestMethod]
    public void AnExtensionKeepsTheStrategiesOfEachSide()
    {
        EmulatorQueueEntry? full = EmulatorRerunQueue.ExpandExtend(
            new EmulatorQueueEntry { Extend = runId, ToDate = new DateTime(2026, 11, 1) }, out string? reason);
        Assert.IsNotNull(full, reason);
        AssertEntry(full, database.Connection.Get<CryptoEmulatorRun>(runId).SettingsJson, ["stobb", "dbr"], ["stobb.multi"]);
    }


    [TestMethod]
    public void AnUnknownStrategyIsStillRefusedByName()
    {
        int other = Insert(["stobb", "nosuchstrategy"], []);
        try
        {
            EmulatorRerunQueue.RepeatResult result = EmulatorRerunQueue.QueueRepeat([other]);
            Assert.IsEmpty(result.Queued);
            StringAssert.Contains(result.Skipped.Single(), "nosuchstrategy");
        }
        finally
        {
            database.Connection.Delete(new CryptoEmulatorRun { Id = other });
        }
    }


    [TestMethod]
    public void AnEntryWithSeveralAlgorithmsTradesThemTogether()
    {
        EmulatorQueueEntry entry = Read("""[{"Label": "x", "Algorithm": "Stobb,dbr"}]""");
        Assert.AreEqual("stobb, dbr", entry.Algorithm);
        Assert.IsNull(SignalGridExpander.Validate(entry));
        AssertEntry(entry, null, ["stobb", "dbr"], ["stobb", "dbr"]);
    }


    [TestMethod]
    public void AnEntryCanNameAnotherStrategyPerSide()
    {
        EmulatorQueueEntry entry = Read(
            """[{"Label": "x", "Algorithm": "stobb", "Long": {"Strategy": ["stobb", "dbr"]}, "Short": {"Strategy": ["STOBB.multi"]}}]""");
        Assert.IsNull(QueueStrategies.ValidateSides(entry));
        AssertEntry(entry, null, ["stobb", "dbr"], ["stobb.multi"]);
    }


    [TestMethod]
    public void AMisspelledStrategyOnASideIsRefused()
    {
        EmulatorQueueEntry entry = Read("""[{"Label": "x", "Algorithm": "stobb", "Short": {"Strategy": ["stob.multi"]}}]""");
        StringAssert.Contains(QueueStrategies.ValidateSides(entry), "stob.multi");
    }


    [TestMethod]
    public void TheSourceCheckComparesEveryStrategy()
    {
        EmulatorQueueEntry entry = new() { Algorithm = "stobb, nosuchstrategy", SourceRun = runId.ToString() };
        StringAssert.Contains(QueueSourceCheck.CheckEntry(entry), "nosuchstrategy");
    }
}
