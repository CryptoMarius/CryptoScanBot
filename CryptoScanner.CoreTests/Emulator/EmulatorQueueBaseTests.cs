using CryptoScanner.Analyzers.Dbr;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using System.Text.Json;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The base configuration of the queue (30-12-2026): defaults of the code, then the base, then the entry,
/// and the settings of the session exactly as they were afterwards.
/// </summary>
[TestClass]
public class EmulatorQueueBaseTests : TestBase
{
    private string _savedFolder = "";
    private string _folder = "";

    private const string BaseJson = """
        {
          "Label": "test base",
          "BaseInterval": "1m", "FromDate": "2026-01-01", "ToDate": "2026-10-01", "Funding": false,
          "EntryAmount": 19,
          "MinimalVolume": 7500000,
          "Long": {"Barometer": {}}, "Short": {"Barometer": {}},
          "TradingOverrides": {
            "SlotsMaximalLong": 15, "SlotsMaximalShort": 50,
            "PaperAssetDefaults": [{"Name": "USDT", "Total": 2000}],
            "Long.Interval": ["1h", "4h", "8h"], "Short.Interval": ["1h", "4h", "8h"],
            "Long.IntervalTrend.List": [], "Short.IntervalTrend.List": [],
            "Long.Barometer.List": {}, "Short.Barometer.List": {},
            "PauseTradingRules": []
          }
        }
        """;


    [TestInitialize]
    public void CreateFolder()
    {
        InitTestSession();
        RegisterAndEnablePlugin(new DbrPlugin());
        _savedFolder = GlobalData.AppDataFolder;
        _folder = Path.Combine(Path.GetTempPath(), "queue-base-" + Guid.NewGuid().ToString("N"));
        GlobalData.AppDataFolder = _folder;
        Directory.CreateDirectory(EmulatorQueueBase.Folder);
        Put("hlp-1", BaseJson);
    }


    [TestCleanup]
    public void RemoveFolder()
    {
        GlobalData.AppDataFolder = _savedFolder;
        Directory.Delete(_folder, true);
    }


    private static void Put(string name, string json)
        => File.WriteAllText(Path.Combine(EmulatorQueueBase.Folder, name + ".json"), json);


    private static EmulatorQueueEntry Read(string json)
        => JsonSerializer.Deserialize<List<EmulatorQueueEntry>>("[" + json + "]")![0];


    /// <summary>Runs <paramref name="check"/> with the entry in place, the way the batch does.</summary>
    private static void WithEntry(EmulatorQueueEntry entry, Action check)
    {
        List<SignalGridExpander.Override> overrides = [];
        QueueBaseline.Install();
        try
        {
            overrides = QueueEntryApplier.Apply(entry);
            check();
        }
        finally
        {
            SignalGridExpander.Revert(overrides);
            QueueBaseline.Restore();
        }
    }


    [TestMethod]
    public void EntryOnlyNamesItsDifferences()
    {
        EmulatorQueueEntry entry = Read("""
            {"Base": "hlp-1", "Algorithm": "dbr", "Long": {"Intervals": ["8h"]}, "Short": {"Enabled": false},
             "TradingOverrides": {"SlotsMaximalLong": 20}}
            """);
        Assert.IsNull(EmulatorQueueBase.Resolve(entry));

        WithEntry(entry, () =>
        {
            var trading = GlobalData.Settings.Trading;
            var signal = GlobalData.Settings.Signal;
            // the entry wins, the rest is the base
            Assert.AreEqual(20, trading.SlotsMaximalLong);
            Assert.AreEqual(50, trading.SlotsMaximalShort);
            Assert.AreEqual(2000m, trading.PaperAssetDefaults.Single().Total);
            Assert.AreEqual(0, trading.PauseTradingRules.Count);
            Assert.AreEqual(0, trading.Long.IntervalTrend.List.Count);
            Assert.AreEqual(0, trading.Long.Barometer.List.Count);
            CollectionAssert.AreEqual(new List<string> { "1h", "4h", "8h" }, trading.Long.Interval);
            // the Long block of the entry does not put back what the Long block of the base set
            CollectionAssert.AreEqual(new List<string> { "8h" }, signal.Long.Interval);
            Assert.AreEqual(0, signal.Long.Barometer.List.Count);
            Assert.AreEqual(0, signal.Short.Strategy.Count);
            foreach (CryptoQuoteData quote in GlobalData.Settings.QuoteCoins.Values)
            {
                Assert.AreEqual(19m, quote.EntryAmount);
                Assert.AreEqual(7500000d, quote.MinimalVolume);
            }
            // what neither of them names is the default of the code
            Assert.AreEqual(new CryptoScanner.Core.Settings.SettingsTrading().EntryRemoveTime, trading.EntryRemoveTime);
        });
    }


    [TestMethod]
    public void PeriodAndBaseIntervalComeFromTheBaseUnlessTheEntryHasThem()
    {
        EmulatorQueueEntry entry = Read("""{"Base": "hlp-1", "ToDate": "2026-05-01", "Funding": true}""");
        Assert.IsNull(EmulatorQueueBase.Resolve(entry));
        Assert.AreEqual("1m", entry.BaseInterval);
        Assert.AreEqual(new DateTime(2026, 1, 1), entry.FromDate);
        Assert.AreEqual(new DateTime(2026, 5, 1), entry.ToDate);
        Assert.AreEqual(true, entry.Funding);
    }


    /// <summary>
    /// The runs that are started by hand go on with the settings of the session: every one of them has to
    /// be what it was, also when the entry fails halfway.
    /// </summary>
    [TestMethod]
    public void TheSessionSettingsAreExactlyWhatTheyWere()
    {
        var trading = GlobalData.Settings.Trading;
        int savedLong = trading.SlotsMaximalLong;
        decimal savedStop = trading.StopLossPercentage;
        try
        {
            trading.SlotsMaximalLong = 7;
            trading.StopLossPercentage = 33m;
            string before = QueueSourceCheck.CaptureSettingsJson();

            EmulatorQueueEntry entry = Read("""{"Base": "hlp-1", "Algorithm": "dbr", "TradingOverrides": {"Leverage": 3}}""");
            Assert.IsNull(EmulatorQueueBase.Resolve(entry));
            WithEntry(entry, () => Assert.AreNotEqual(before, QueueSourceCheck.CaptureSettingsJson()));
            Assert.AreEqual(before, QueueSourceCheck.CaptureSettingsJson());
            Assert.AreSame(trading, GlobalData.Settings.Trading);

            EmulatorQueueEntry broken = Read("""{"Base": "hlp-1", "TradingOverrides": {"Leverage": "x"}}""");
            Assert.IsNull(EmulatorQueueBase.Resolve(broken));
            bool failed = false;
            try
            {
                WithEntry(broken, () => { });
            }
            catch (Exception)
            {
                failed = true;
            }
            Assert.IsTrue(failed);
            Assert.AreEqual(before, QueueSourceCheck.CaptureSettingsJson());
        }
        finally
        {
            trading.SlotsMaximalLong = savedLong;
            trading.StopLossPercentage = savedStop;
        }
    }


    /// <summary>Everything that would quietly put a run on other settings than it says is refused.</summary>
    [TestMethod]
    public void AWrongBaseIsRefused()
    {
        Put("typo", """{"TradingOverrides": {}, "EntryAmmount": 100}""");
        Put("single", """{"Algorithm": "dbr", "Force": true}""");
        Put("unknown-section", """{"SignalOverrides": {"nosuchsection": {"X": 1}}}""");

        StringAssert.Contains(EmulatorQueueBase.Resolve(new() { Base = "missing" }), "does not exist");
        StringAssert.Contains(EmulatorQueueBase.Resolve(new() { Base = "../hlp-1" }), "path");
        StringAssert.Contains(EmulatorQueueBase.Resolve(new() { Base = "typo" }), "EntryAmmount");
        StringAssert.Contains(EmulatorQueueBase.Resolve(new() { Base = "single" }), "Algorithm, Force");
        StringAssert.Contains(EmulatorQueueBase.Resolve(new() { Base = "unknown-section" }), "nosuchsection");
        StringAssert.Contains(EmulatorQueueBase.Resolve(new() { Base = "hlp-1", SettingsFromRun = "12" }), "SettingsFromRun");

        // Applied without having been read: an error, not a run on the defaults
        Assert.ThrowsExactly<InvalidOperationException>(() => QueueEntryApplier.Apply(new() { Base = "missing" }));
    }


    [TestMethod]
    public void AnEntryWithoutBaseIsLeftAlone()
    {
        EmulatorQueueEntry entry = Read("""{"Algorithm": "dbr"}""");
        Assert.IsNull(EmulatorQueueBase.Resolve(entry));
        Assert.IsNull(entry.BaseEntry);
        Assert.IsNull(entry.BaseInterval);
        Assert.IsNull(entry.FromDate);
        WithEntry(entry, () => Assert.AreEqual(
            new CryptoScanner.Core.Settings.SettingsTrading().SlotsMaximalLong, GlobalData.Settings.Trading.SlotsMaximalLong));
    }


    /// <summary>The folder queue must never start a base as if it were a queue file.</summary>
    [TestMethod]
    public void ABaseIsNotPickedUpAsAQueueFile()
        => Assert.IsNull(EmulatorQueueFolder.PickNext(EmulatorQueueFolder.Folder, DateTime.UtcNow.AddHours(1), TimeSpan.Zero));
}
