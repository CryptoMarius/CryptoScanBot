using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

using System.Text.Json;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The quote coins of a queue run come from the entry or its base (31-12-2026), not from what happens to
/// be switched on in the session: USDC was on in the Binance session and traded along in runs 3586-3594.
/// </summary>
[TestClass]
public class QueueQuotesTests : TestBase
{
    private const string QuoteA = "QTA";
    private const string QuoteB = "QTB";
    private const string QuoteWithoutCoins = "QTC";

    private global::CryptoScanner.Core.Model.CryptoExchange exchange = null!;
    private readonly List<CryptoSymbol> added = [];
    private Dictionary<string, bool> sessionSwitches = [];


    [TestInitialize]
    public void AddQuotes()
    {
        InitTestSession();
        exchange = GlobalData.ActiveExchange!;
        sessionSwitches = GlobalData.Settings.QuoteCoins.Values.ToDictionary(q => q.Name, q => q.FetchCandles);
        foreach (string quote in new[] { QuoteA, QuoteB, QuoteWithoutCoins })
            GlobalData.Settings.QuoteCoins[quote] = new CryptoQuoteData { Name = quote, FetchCandles = true };
        AddCoin(QuoteA);
        AddCoin(QuoteB);
    }


    [TestCleanup]
    public void RemoveQuotes()
    {
        QueueBaseline.Restore();
        foreach (CryptoSymbol symbol in added)
            exchange.SymbolListName.Remove(symbol.Name);
        foreach (string quote in new[] { QuoteA, QuoteB, QuoteWithoutCoins })
            GlobalData.Settings.QuoteCoins.Remove(quote);
        foreach (var (name, on) in sessionSwitches)
            GlobalData.Settings.QuoteCoins[name].FetchCandles = on;
    }


    private void AddCoin(string quote)
    {
        CryptoSymbol symbol = new()
        {
            Exchange = exchange, ExchangeId = exchange.Id, Name = "COIN" + quote, ExchangeName = "COIN" + quote,
            Base = "COIN", Quote = quote, QuoteData = GlobalData.Settings.QuoteCoins[quote], Status = 1,
        };
        exchange.SymbolListName.Add(symbol.Name, symbol);
        added.Add(symbol);
    }


    private static bool On(string quote) => GlobalData.Settings.QuoteCoins[quote].FetchCandles;


    private static EmulatorQueueEntry Entry(string? capital, params string[] quotes)
    {
        EmulatorQueueEntry entry = new() { Quotes = [.. quotes] };
        if (capital != null)
            entry.TradingOverrides["PaperAssetDefaults"] = JsonDocument.Parse(capital).RootElement;
        return entry;
    }


    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void OnlyTheQuotesOfTheEntryTakePartAndTheSessionComesBack(bool onInSession)
    {
        GlobalData.Settings.QuoteCoins[QuoteA].FetchCandles = onInSession;

        QueueBaseline.Install();
        List<SignalGridExpander.Override> overrides = QueueEntryApplier.Apply(Entry(null, QuoteA.ToLowerInvariant()));

        CollectionAssert.AreEqual(new[] { QuoteA },
            GlobalData.Settings.QuoteCoins.Values.Where(q => q.FetchCandles).Select(q => q.Name).ToList());
        // The coins of the run follow
        CollectionAssert.AreEqual(new[] { "COIN" + QuoteA }, RunSymbols.WholeExchange(exchange).Select(s => s.Name).ToList());

        SignalGridExpander.Revert(overrides);
        QueueBaseline.Restore();
        Assert.AreEqual(onInSession, On(QuoteA));
        Assert.IsTrue(On(QuoteB));
        foreach (var (name, on) in sessionSwitches)
            Assert.AreEqual(on, On(name), name);
    }


    [TestMethod]
    public void TheBaseGivesTheQuotesUnlessTheEntryNamesThem()
    {
        EmulatorQueueEntry entry = new() { Base = "test", BaseEntry = Entry(null, QuoteA) };
        QueueBaseline.Install();
        QueueEntryApplier.Apply(entry);
        Assert.IsTrue(On(QuoteA));
        Assert.IsFalse(On(QuoteB));

        entry.Quotes = [QuoteB];
        QueueBaseline.Install();
        QueueEntryApplier.Apply(entry);
        Assert.IsFalse(On(QuoteA));
        Assert.IsTrue(On(QuoteB));

        // Without the key the switches of the session stay
        QueueBaseline.Install();
        QueueEntryApplier.Apply(new EmulatorQueueEntry());
        Assert.IsTrue(On(QuoteA));
        Assert.IsTrue(On(QuoteB));
    }


    [TestMethod]
    public void ARepeatOfARunLeavesTheSameQuoteOut()
    {
        QueueBaseline.Install();
        QueueEntryApplier.Apply(Entry(null, QuoteA));
        string snapshot = QueueSourceCheck.CaptureSettingsJson();
        QueueBaseline.Restore();

        QueueBaseline.Install(snapshot);
        Assert.IsTrue(On(QuoteA));
        Assert.IsFalse(On(QuoteB));
        QueueBaseline.Restore();
        Assert.IsTrue(On(QuoteB));

        // A quote the session has off since stays off, also when the run had it on
        QueueBaseline.Install();
        snapshot = QueueSourceCheck.CaptureSettingsJson();
        QueueBaseline.Restore();
        GlobalData.Settings.QuoteCoins[QuoteB].FetchCandles = false;
        QueueBaseline.Install(snapshot);
        Assert.IsFalse(On(QuoteB));
    }


    [TestMethod]
    public void AMistakeIsRefusedWithTheReason()
    {
        const string moneyA = """[{"Name": "QTA", "Total": 100}]""";
        const string moneyAB = """[{"Name": "QTA", "Total": 100}, {"Name": "QTB", "Total": 100}]""";

        Assert.IsNull(QueueQuotes.Validate(new EmulatorQueueEntry()));
        Assert.IsNull(QueueQuotes.Validate(Entry(null, QuoteA)));
        Assert.IsNull(QueueQuotes.Validate(Entry(moneyA, QuoteA)));
        Assert.IsNull(QueueQuotes.Validate(Entry(moneyAB, QuoteA, QuoteB)));

        StringAssert.Contains(QueueQuotes.Validate(Entry(null)), "no quote coin");
        StringAssert.Contains(QueueQuotes.Validate(Entry(null, "NOPE")), "no active coins on NOPE");
        StringAssert.Contains(QueueQuotes.Validate(Entry(null, QuoteWithoutCoins)), "no active coins");
        StringAssert.Contains(QueueQuotes.Validate(Entry(moneyA, QuoteB)), "no start capital");
        StringAssert.Contains(QueueQuotes.Validate(Entry(moneyAB, QuoteA)), "start capital in QTB");
        StringAssert.Contains(QueueQuotes.Validate(Entry("\"x\"", QuoteA)), "cannot be read");

        // Quotes and capital may each come from the base
        EmulatorQueueEntry entry = new() { Base = "test", BaseEntry = Entry(moneyA, QuoteA) };
        Assert.IsNull(QueueQuotes.Validate(entry));
        entry.Quotes = [QuoteB];
        StringAssert.Contains(QueueQuotes.Validate(entry), "no start capital");
    }


    [TestMethod]
    public void TheKeyIsReadFromAQueueFile()
        => CollectionAssert.AreEqual(new[] { "USDT" },
            JsonSerializer.Deserialize<EmulatorQueueEntry>("""{"Quotes": ["USDT"]}""")!.Quotes);
}
