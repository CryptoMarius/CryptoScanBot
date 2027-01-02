using CryptoScanner.Analyzers.Dbr;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using System.Text.Json;

using Dapper;
using Dapper.Contrib.Extensions;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// "Run again" takes the minimum volume and the quotes from the base configuration and the rest from the run
/// (01-01-2027): 193 HyperLiquid runs stood on 1 million after the series had gone to 7.5 million, and
/// repeating them gave 1 million again.
/// </summary>
[TestClass]
public class RerunVolumeTests : TestBase
{
    private CryptoDatabase database = null!;
    private int runId;


    [TestInitialize]
    public void AddRun()
    {
        InitTestSession();
        RegisterAndEnablePlugin(new DbrPlugin());
        RemoveBases();
        Directory.CreateDirectory(EmulatorQueueBase.Folder);

        // The settings of the session with one strategy, a stop of its own and the old volume
        var settings = JsonSerializer.SerializeToNode(GlobalData.Settings, global::CryptoScanner.Core.Json.JsonTools.JsonSerializerIndented)!;
        foreach (string part in new[] { "Signal", "Trading" })
        {
            settings[part]!["Long"]!["Strategy"] = new System.Text.Json.Nodes.JsonArray("dbr");
            settings[part]!["Short"]!["Strategy"] = new System.Text.Json.Nodes.JsonArray();
        }
        settings["Trading"]!["StopLossPercentage"] = 17;
        settings["QuoteCoins"] = System.Text.Json.Nodes.JsonNode.Parse(
            """{"USDT": {"Name": "USDT", "FetchCandles": true, "MinimalVolume": 1000000, "EntryAmount": 40}}""");

        database = new CryptoDatabase();
        database.Open();
        runId = (int)database.Connection.Insert(new CryptoEmulatorRun
        {
            FromDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ToDate = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            Label = "old run",
            FinishedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Result = "completed",
            Profit = 12,
            ConfigJson = """{"FromDate": "2026-01-01", "ToDate": "2026-10-01", "BaseInterval": "1m"}""",
            SettingsJson = settings.ToJsonString(),
        });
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


    private static void Put(string name, string json)
        => File.WriteAllText(Path.Combine(EmulatorQueueBase.Folder, name + ".json"), json);


    private CryptoEmulatorRun Repeat()
    {
        EmulatorRerunQueue.RepeatResult result = EmulatorRerunQueue.QueueRepeat([runId]);
        CollectionAssert.AreEqual(new List<int> { runId }, result.Queued, string.Join("; ", result.Skipped));
        return database.Connection.Get<CryptoEmulatorRun>(runId);
    }


    private static (double Volume, decimal Entry, decimal Stop, bool Fetch) Effective(CryptoEmulatorRun run)
    {
        QueueBaseline.Install(run.SettingsJson);
        try
        {
            CollectionAssert.AreEqual(new List<string> { "dbr" }, GlobalData.Settings.Trading.Long.Strategy);
            Assert.IsEmpty(GlobalData.Settings.Trading.Short.Strategy);
            CryptoQuoteData quote = GlobalData.Settings.QuoteCoins["USDT"];
            return (quote.MinimalVolume, quote.EntryAmount, GlobalData.Settings.Trading.StopLossPercentage, quote.FetchCandles);
        }
        finally
        {
            QueueBaseline.Restore();
        }
    }


    [TestMethod]
    public void TheVolumeComesFromTheBaseAndTheRestFromTheRun()
    {
        // The highest number counts, not the alphabet: 10 after 9
        Put("hlp-9", """{"MinimalVolume": 5000000, "EntryAmount": 19}""");
        Put("hlp-10", """{"MinimalVolume": 7500000, "EntryAmount": 19, "Quotes": ["USDT"]}""");

        Assert.AreEqual((7500000d, 40m, 17m, true), Effective(Repeat()));
    }


    [TestMethod]
    public void TheRunIsQueuedOnItsOwnRowWithoutAFile()
    {
        int before = database.Connection.ExecuteScalar<int>("select count(*) from EmulatorRun");
        int files = Directory.GetFiles(EmulatorQueueFolder.Folder).Length;

        CryptoEmulatorRun run = Repeat();

        Assert.AreEqual(EmulatorDb.QueuedResult, run.Result);
        Assert.IsNull(run.FinishedAt);
        Assert.AreEqual("old run", run.Label);
        Assert.AreEqual(new DateTime(2026, 10, 1), run.ToDate);
        Assert.AreEqual(12m, run.Profit, "the results stay until the run starts");
        Assert.AreEqual(before, database.Connection.ExecuteScalar<int>("select count(*) from EmulatorRun"));
        Assert.AreEqual(files, Directory.GetFiles(EmulatorQueueFolder.Folder).Length);

        // Already in line: not a second time
        Assert.IsEmpty(EmulatorRerunQueue.QueueRepeat([runId]).Queued);
    }


    [TestMethod]
    public void ARepeatOfAnExtendedRunStartsFromTheBeginning()
    {
        database.Connection.Execute("update EmulatorRun set ConfigJson = @config where Id = @runId", new
        {
            runId,
            config = $$"""{"FromDate": "2026-01-01", "ToDate": "2026-10-01", "BaseInterval": "1m", "ExtendRunId": {{runId}}}""",
        });
        Assert.IsNull(JsonSerializer.Deserialize<EmulatorRunConfig>(Repeat().ConfigJson)!.ExtendRunId);
    }


    [TestMethod]
    public void ClearingARunKeepsItsRowAndTheOtherRuns()
    {
        int other = (int)database.Connection.Insert(new CryptoEmulatorRun { Label = "other" });
        try
        {
            EmulatorRunStateTable.Save(database.Connection, runId, "state");
            EmulatorRunStateTable.Save(database.Connection, other, "state");

            EmulatorDb.ClearRunData(runId);

            Assert.IsNotNull(database.Connection.Get<CryptoEmulatorRun>(runId));
            CollectionAssert.AreEqual(new List<int> { other }, database.Connection.Query<int>(
                "select RunId from EmulatorRunState where RunId in (@runId, @other)", new { runId, other }).AsList());
        }
        finally
        {
            EmulatorDb.DeleteRuns([other]);
        }
    }


    [TestMethod]
    public void WithoutAVolumeInTheBaseTheRunKeepsItsOwn()
    {
        Put("binance-1", """{"EntryAmount": 100}""");
        Assert.AreEqual(1000000d, Effective(Repeat()).Volume);
    }


    [TestMethod]
    public void ABaseThatCannotBeReadStopsTheRepeat()
    {
        Put("hlp-1", """{"MinimalVolum": 7500000}""");
        EmulatorRerunQueue.RepeatResult result = EmulatorRerunQueue.QueueRepeat([runId]);
        Assert.IsEmpty(result.Queued);
        StringAssert.Contains(result.Skipped.Single(), "hlp-1");
        Assert.AreEqual("completed", database.Connection.Get<CryptoEmulatorRun>(runId).Result);
    }


    [TestMethod]
    public void AnExtensionKeepsTheVolumeOfItsRun()
    {
        Put("hlp-1", """{"MinimalVolume": 7500000}""");
        EmulatorQueueEntry? full = EmulatorRerunQueue.ExpandExtend(
            new EmulatorQueueEntry { Extend = runId, ToDate = new DateTime(2026, 11, 1) }, out string? reason);
        Assert.IsNotNull(full, reason);
        Assert.IsNull(full.MinimalVolume);
    }
}
