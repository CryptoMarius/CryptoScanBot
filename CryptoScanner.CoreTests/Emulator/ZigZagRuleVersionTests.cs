using System.Text.Json;
using System.Text.Json.Nodes;

using CryptoScanner.Analyzers.Choch;
using CryptoScanner.Analyzers.Dlz;
using CryptoScanner.Analyzers.Stobb;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trend;
using CryptoScanner.Emulator.Engine;

using Dapper;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// A run whose trades depend on the ZigZag is replayed from its start when the rules of the ZigZag changed
/// since its state was stored; every other run goes on from that state (31-12-2026).
/// </summary>
[TestClass]
[DoNotParallelize]
public class ZigZagRuleVersionTests : TestBase
{
    private static readonly DateTime StateTime = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = new(2026, 10, 7, 0, 0, 0, DateTimeKind.Utc);

    private SettingsSignal _signal = null!;
    private SettingsTrading _trading = null!;
    private string _savedFolder = "";
    private string _folder = "";

    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        RegisterPlugin(new StobbPlugin());
        RegisterPlugin(new ChochPlugin());
        RegisterPlugin(new DlzPlugin());

        _signal = GlobalData.Settings.Signal;
        _trading = GlobalData.Settings.Trading;
        GlobalData.Settings.Signal = new SettingsSignal();
        GlobalData.Settings.Trading = new SettingsTrading();
        Enable("stobb");

        _savedFolder = GlobalData.AppDataFolder;
        _folder = Path.Combine(_savedFolder, "ZigZagRules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        GlobalData.AppDataFolder = _folder;
    }

    [TestCleanup]
    public void Cleanup()
    {
        GlobalData.Settings.Signal = _signal;
        GlobalData.Settings.Trading = _trading;
        GlobalData.AppDataFolder = _savedFolder;
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    /// <summary>Only this strategy, on the long side, without trend filters (the defaults have one).</summary>
    private static void Enable(string strategy)
    {
        SettingsBasic settings = GlobalData.Settings;
        foreach (SettingsTextual side in new[] { settings.Signal.Long, settings.Signal.Short, settings.Trading.Long, settings.Trading.Short })
        {
            side.Strategy.Clear();
            side.IntervalTrend.List.Clear();
            side.SymbolTrend.List.Clear();
            side.SymbolTrendSecondary.List.Clear();
        }
        settings.Signal.Long.Strategy.Add(strategy);
        settings.Trading.Long.Strategy.Add(strategy);
    }

    private static string State(int? rules, bool stopped = false)
    {
        JsonObject state = new()
        {
            ["v"] = RunStateSnapshot.FormatVersion,
            ["time"] = StateTime,
            ["stopped"] = stopped,
            ["store"] = JsonNode.Parse(JsonSerializer.Serialize(new RunStore.State())),
        };
        if (rules != null)
            state["zigZagRules"] = rules;
        return PositionDigest.Pack(state.ToJsonString())!;
    }

    [TestMethod]
    public void AStrategyWithoutTrendDoesNotUseTheZigZag()
    {
        Assert.IsNull(ZigZagUse.Reason());

        // A filter on a side that trades nothing changes nothing
        GlobalData.Settings.Trading.Short.IntervalTrend.List.Add("1h");
        Assert.IsNull(ZigZagUse.Reason());
    }

    [TestMethod]
    public void StrategiesAndConditionsThatReadTheZigZagAreFound()
    {
        Enable("choch.secondary.pullback");
        Assert.AreEqual("strategy choch", ZigZagUse.Reason());
        Enable("dlz");
        Assert.AreEqual("the dominant level zones", ZigZagUse.Reason());

        Enable("stobb");
        SettingsTrading trading = GlobalData.Settings.Trading;
        trading.Long.IntervalTrend.List.Add("1h");
        Assert.AreEqual("Trading.Long.IntervalTrend", ZigZagUse.Reason());
        trading.Long.IntervalTrend.List.Clear();
        GlobalData.Settings.Signal.Long.SymbolTrend.List.Add((0m, 100m));
        Assert.AreEqual("Signal.Long.SymbolTrend", ZigZagUse.Reason());
        GlobalData.Settings.Signal.Long.SymbolTrend.List.Clear();
        trading.Long.SymbolTrendSecondary.List.Add((0m, 100m));
        Assert.AreEqual("Trading.Long.SymbolTrendSecondary", ZigZagUse.Reason());
        trading.Long.SymbolTrendSecondary.List.Clear();
        trading.EntryConditions.CheckTrendPrimaryDirection = true;
        Assert.AreEqual("Trading.EntryConditions.CheckTrendPrimaryDirection", ZigZagUse.Reason());
        trading.EntryConditions.CheckTrendPrimaryDirection = false;
        trading.EntryConditions.SkipShortAboveSupport = true;
        Assert.AreEqual("Trading.EntryConditions.SkipShortAboveSupport", ZigZagUse.Reason());
    }

    [TestMethod]
    public void AStateWithoutAVersionIsFromTheOldRules()
    {
        using RunStateRestore old = RunStateRestore.Parse(State(null));
        Assert.AreEqual(1, old.ZigZagRules);

        var exchange = GlobalData.ExchangeListName.Values.First();
        using RunStateRestore now = RunStateRestore.Parse(
            RunStateSnapshot.Build(exchange, [], StateTime, stopped: false, new RunStore.State(), target: null)!);
        Assert.AreEqual(ZigZagIndicator.RuleVersion, now.ZigZagRules);
    }

    [TestMethod]
    public void OnlyARunThatUsesTheZigZagAndHasOldRulesStartsAgain()
    {
        using (var database = new CryptoDatabase())
        {
            database.Open();
            CryptoDatabase.CreateTables(database);
            for (int id = 1; id <= 3; id++)
                database.Connection.Execute("insert into EmulatorRun (Id, StartedAt, FromDate, ToDate, Label, ConfigJson) " +
                    "values (@id, '2026-06-01 00:00:00', '2026-01-01 00:00:00', '2026-10-01 00:00:00', 'run', '{}')", new { id });
            EmulatorRunStateTable.Save(database.Connection, 1, State(null));
            EmulatorRunStateTable.Save(database.Connection, 2, State(ZigZagIndicator.RuleVersion));
            EmulatorRunStateTable.Save(database.Connection, 3, State(null, stopped: true));
        }

        // stobb without a trend condition goes on, also over the old state
        Assert.IsNull(EmulatorDb.FreshReplayReason(1, Later));

        Enable("choch.primary");
        StringAssert.Contains(EmulatorDb.FreshReplayReason(1, Later), "strategy choch");
        Assert.IsNull(EmulatorDb.FreshReplayReason(2, Later), "made with the rules of now");
        Assert.IsNull(EmulatorDb.FreshReplayReason(1, StateTime), "it already goes up to that date");
        Assert.IsNull(EmulatorDb.FreshReplayReason(3, Later), "it ended on a Stop");
        Assert.IsNull(EmulatorDb.FreshReplayReason(99, Later), "it has no state");

        EmulatorDb.ClearForFreshReplay(1);
        using (var database = new CryptoDatabase())
        {
            database.Open();
            Assert.IsNull(EmulatorRunStateTable.Load(database.Connection, 1));
            Assert.IsNotNull(EmulatorRunStateTable.Load(database.Connection, 2));
            Assert.AreEqual(3, database.Connection.ExecuteScalar<int>("select count(*) from EmulatorRun"));
        }
    }
}
