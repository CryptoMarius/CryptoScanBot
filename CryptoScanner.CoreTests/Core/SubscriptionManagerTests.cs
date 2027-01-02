using CryptoExchange.Net.Objects;
using CryptoExchange.Net.Objects.Sockets;

using CryptoScanner.Core.Core;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;

namespace CryptoScanner.CoreTests.Core;

/// <summary>
/// The subscription layout used to be decided once at startup and never revisited, so a symbol that
/// passed the volume threshold later never got a websocket subscription and had to lean on the hourly
/// REST catch-up. These tests cover SynchronizeSymbolsAsync, which brings the layout back in line.
///
/// Subscribe/StartAsync/StopAsync are stubbed out - the exchange side is not what is being tested here,
/// the bookkeeping of symbols over subscriptions and bundles is.
/// </summary>
[TestClass]
public class SubscriptionManagerTests
{
    /// <summary>
    /// Stands in for an exchange subscription: counts how often it was started and stopped instead of
    /// talking to a socket.
    /// </summary>
    public class FakeSubscription(ExchangeOptions exchangeOptions) : Subscription(exchangeOptions)
    {
        public int StartCount;
        public int StopCount;

        public override Task<WebSocketResult<UpdateSubscription>?> Subscribe()
            => Task.FromResult<WebSocketResult<UpdateSubscription>?>(null);

        public override Task StartAsync()
        {
            StartCount++;
            return Task.CompletedTask;
        }

        public override Task StopAsync()
        {
            StopCount++;
            return Task.CompletedTask;
        }

        /// <summary>Something arrived from the exchange: counts a ticker and marks the activity.</summary>
        public void SimulateUpdate() => IncrementTickerCount();

        /// <summary>A (re)start marks the activity without delivering anything, like the real one.</summary>
        public void SimulateStart() => MarkActivity();
    }


    /// <summary>
    /// Stands in for a cached kline ticker (HyperLiquid, Kraken, Kucoin, Mexc, BitMart, Coinbase,
    /// Bitvavo). No socket, but the same bookkeeping: the cache is (re)initialised on a start, and the
    /// minute flush marks a ticker count for every real or invented candle it produces.
    /// </summary>
    public class FakeCachedSubscription(ExchangeOptions exchangeOptions) : SubscriptionKLineCachedTicker(exchangeOptions)
    {
        public override Task<WebSocketResult<UpdateSubscription>?> Subscribe()
            => Task.FromResult<WebSocketResult<UpdateSubscription>?>(null);

        public override Task StartAsync()
        {
            // What Subscribe() does on a real exchange, without the socket part
            InitializeCache(SymbolList);
            return Task.CompletedTask;
        }

        public override Task StopAsync() => Task.CompletedTask;

        /// <summary>One minute of the flush that found nothing in the cache and invented a flat candle.</summary>
        public void SimulateInventedMinute() => IncrementTickerCount();

        /// <summary>One kline update from the exchange.</summary>
        public void SimulateSocketUpdate()
            => UpdateCacheFromKline(ExchangeNames[0], GlobalData.Clock.UtcNow, 10m, 10m, 10m, 10m, 1m);
    }


    /// <summary>A clock the test moves by hand, so the inactivity check can be judged without waiting.</summary>
    private sealed class FixedClock : IClock
    {
        public DateTime UtcNow { get; set; }
    }


    private const string Quote = "TSTQ";

    private static CryptoQuoteData PrepareQuote()
    {
        // A quote of its own, so the test cannot be disturbed by whatever the settings contain
        CryptoQuoteData quoteData = new()
        {
            Name = Quote,
            FetchCandles = true,
            MinimalVolume = 0, // every symbol has enough volume unless the test says otherwise
        };
        GlobalData.Settings.QuoteCoins[Quote] = quoteData;
        return quoteData;
    }

    private static CryptoSymbol CreateSymbol(CryptoQuoteData quoteData, string baseAsset, double volume = 1000)
    {
        return new()
        {
            Exchange = GlobalData.ActiveExchange!,
            Name = baseAsset + Quote,
            ExchangeName = $"{baseAsset}-{Quote}",
            Base = baseAsset,
            Quote = Quote,
            QuoteData = quoteData,
            Status = 1,
            Volume = volume,
        };
    }

    private static CryptoSymbol AddSymbol(CryptoQuoteData quoteData, string baseAsset, double volume = 1000)
    {
        CryptoSymbol symbol = CreateSymbol(quoteData, baseAsset, volume);
        quoteData.SymbolList.Add(symbol);
        return symbol;
    }

    private static SubscriptionManager CreateManager(int symbolsPerSubscription, int subscriptionsPerBundle = 10)
    {
        ExchangeOptions options = new() { ExchangeName = "TestExchange" };
        options.SetDefaultOptions("TestExchange", Quote, 500, true, symbolsPerSubscription, subscriptionsPerBundle);
        return new SubscriptionManager(options, typeof(FakeSubscription), CryptoTickerType.kline);
    }

    private static List<FakeSubscription> AllSubscriptions(SubscriptionManager manager)
    {
        List<FakeSubscription> result = [];
        foreach (var bundle in manager.SubscriptionBundleList)
        {
            foreach (var subscription in bundle.SubscriptionList)
                result.Add((FakeSubscription)subscription);
        }
        return result;
    }

    private static List<string> AllSymbolNames(SubscriptionManager manager)
    {
        List<string> result = [];
        foreach (var subscription in AllSubscriptions(manager))
        {
            foreach (var symbol in subscription.SymbolList)
                result.Add(symbol.Name);
        }
        result.Sort();
        return result;
    }

    private static List<string> TestQuoteSymbolNames(SubscriptionManager manager)
    {
        return AllSymbolNames(manager).Where(x => x.EndsWith(Quote)).ToList();
    }

    [TestInitialize]
    public void Init() => TestBase.InitTestSession();

    [TestCleanup]
    public void Cleanup()
    {
        GlobalData.Settings.QuoteCoins.Remove(Quote);
    }


    [TestMethod]
    public async Task NewSymbolGetsASubscription()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");
        AddSymbol(quoteData, "BBB");

        SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
        await manager.StartAsync();

        CollectionAssert.AreEqual(new List<string> { "AAATSTQ", "BBBTSTQ" }, AllSymbolNames(manager));

        // A coin passes the volume threshold an hour later
        AddSymbol(quoteData, "CCC");
        await manager.SynchronizeSymbolsAsync();

        CollectionAssert.AreEqual(new List<string> { "AAATSTQ", "BBBTSTQ", "CCCTSTQ" }, AllSymbolNames(manager),
            "the symbol that was added later should be part of a subscription");
        Assert.AreEqual(1, manager.SubscriptionBundleList.Count, "it fits in the existing subscription");
        Assert.AreEqual(2, AllSubscriptions(manager)[0].StartCount, "the subscription is resubscribed once");
    }


    /// <summary>
    /// Okx Perpetual, night of 02/03-09-2026: two coins listed during the night had their history
    /// fetched at every hourly refresh but never got a kline subscription. The fetch reads the symbol
    /// table of the exchange, the synchronisation reads the per-quote index, and that index was only
    /// built at startup. The hourly refresh now rebuilds it; this test covers that rebuild.
    /// </summary>
    [TestMethod]
    public async Task SymbolListedAfterStartupGetsASubscription()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        var exchange = GlobalData.ActiveExchange!;
        CryptoSymbol aaa = AddSymbol(quoteData, "AAA");
        exchange.SymbolListName[aaa.Name] = aaa;
        CryptoSymbol bbb = CreateSymbol(quoteData, "BBB");

        // The rebuild below re-indexes every quote in the settings from the symbol table of the test
        // exchange, and drops quotes that end up empty. The other tests in this class expect the
        // quotes exactly as they found them, so keep the quotes and their lists and put them back.
        var savedQuotes = GlobalData.Settings.QuoteCoins.Values.Select(q => (Quote: q, q.SymbolList)).ToList();
        try
        {
            SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
            await manager.StartAsync();
            CollectionAssert.AreEqual(new List<string> { "AAATSTQ" }, TestQuoteSymbolNames(manager));

            // A new listing arrives with the hourly symbol refresh: it lands in the symbol table of
            // the exchange, not in the per-quote index the synchronisation reads
            exchange.SymbolListName[bbb.Name] = bbb;
            await manager.SynchronizeSymbolsAsync();
            CollectionAssert.AreEqual(new List<string> { "AAATSTQ" }, TestQuoteSymbolNames(manager),
                "without rebuilding the index the new listing is invisible to the synchronisation");

            // This is what the hourly refresh does right after GetSymbolsAsync. The rebuild also
            // indexes the other quotes of the test session (their symbols come along in the
            // subscriptions), hence the assertions look at the test quote only.
            ThreadLoadData.IndexQuoteDataSymbols(exchange, notifyUserInterface: false);
            await manager.SynchronizeSymbolsAsync();
            CollectionAssert.AreEqual(new List<string> { "AAATSTQ", "BBBTSTQ" }, TestQuoteSymbolNames(manager),
                "after the rebuild the new listing gets its subscription");
        }
        finally
        {
            exchange.SymbolListName.Remove(aaa.Name);
            exchange.SymbolListName.Remove(bbb.Name);
            foreach (var (savedQuote, savedList) in savedQuotes)
            {
                savedQuote.SymbolList = savedList;
                GlobalData.Settings.QuoteCoins[savedQuote.Name] = savedQuote;
            }
        }
    }


    /// <summary>
    /// The other half of the listing scenario (open point 120). STORJUSDT on Binance Perpetual was
    /// settled on 26-08-2026 09:00 UTC and kept its subscription for hours, which was mistaken for a
    /// dead stream. The route out is the hourly refresh: GetSymbolsAsync puts a symbol the exchange
    /// no longer trades (missing, or a status other than trading such as SETTLING) on status 0, the
    /// index rebuild leaves it out, and the synchronisation drops it. When the exchange trades it
    /// again it comes back the same way a new listing does.
    /// </summary>
    [TestMethod]
    public async Task DelistedSymbolLeavesItsSubscriptionAndComesBackWhenRelisted()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        var exchange = GlobalData.ActiveExchange!;
        CryptoSymbol aaa = AddSymbol(quoteData, "AAA");
        CryptoSymbol bbb = AddSymbol(quoteData, "BBB");
        exchange.SymbolListName[aaa.Name] = aaa;
        exchange.SymbolListName[bbb.Name] = bbb;

        // Same reason as in SymbolListedAfterStartupGetsASubscription: the rebuild touches every quote
        var savedQuotes = GlobalData.Settings.QuoteCoins.Values.Select(q => (Quote: q, q.SymbolList)).ToList();
        try
        {
            SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
            await manager.StartAsync();
            CollectionAssert.AreEqual(new List<string> { "AAATSTQ", "BBBTSTQ" }, TestQuoteSymbolNames(manager));

            // The hourly symbol refresh finds BBB delisted (what the exchange's GetSymbolsAsync does)
            bbb.Status = 0;
            await manager.SynchronizeSymbolsAsync();
            CollectionAssert.AreEqual(new List<string> { "AAATSTQ", "BBBTSTQ" }, TestQuoteSymbolNames(manager),
                "without rebuilding the index the delisted symbol keeps its subscription");

            ThreadLoadData.IndexQuoteDataSymbols(exchange, notifyUserInterface: false);
            await manager.SynchronizeSymbolsAsync();
            CollectionAssert.AreEqual(new List<string> { "AAATSTQ" }, TestQuoteSymbolNames(manager),
                "after the rebuild the delisted symbol is out of the subscriptions");

            // The exchange trades it again
            bbb.Status = 1;
            ThreadLoadData.IndexQuoteDataSymbols(exchange, notifyUserInterface: false);
            await manager.SynchronizeSymbolsAsync();
            CollectionAssert.AreEqual(new List<string> { "AAATSTQ", "BBBTSTQ" }, TestQuoteSymbolNames(manager),
                "a relisted symbol gets its subscription back");
        }
        finally
        {
            exchange.SymbolListName.Remove(aaa.Name);
            exchange.SymbolListName.Remove(bbb.Name);
            foreach (var (savedQuote, savedList) in savedQuotes)
            {
                savedQuote.SymbolList = savedList;
                GlobalData.Settings.QuoteCoins[savedQuote.Name] = savedQuote;
            }
        }
    }


    [TestMethod]
    public async Task DroppedSymbolIsRemoved()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA", volume: 100000);
        CryptoSymbol bbb = AddSymbol(quoteData, "BBB");

        SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
        await manager.StartAsync();

        // Volume of BBB drops below the threshold, AAA stays well above it
        quoteData.MinimalVolume = 5000;
        bbb.VolumeAboveThreshold = false;

        await manager.SynchronizeSymbolsAsync();

        CollectionAssert.AreEqual(new List<string> { "AAATSTQ" }, AllSymbolNames(manager));
    }


    [TestMethod]
    public async Task NothingChangedMeansNoResubscribe()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
        await manager.StartAsync();
        int startCount = AllSubscriptions(manager)[0].StartCount;

        await manager.SynchronizeSymbolsAsync();

        Assert.AreEqual(startCount, AllSubscriptions(manager)[0].StartCount,
            "an unchanged symbol list must not disturb a running subscription");
    }


    [TestMethod]
    public async Task FullSubscriptionGetsAnExtraOne()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");
        AddSymbol(quoteData, "BBB");

        // Two symbols, two per subscription: full after the initial layout
        SubscriptionManager manager = CreateManager(symbolsPerSubscription: 2);
        await manager.StartAsync();
        Assert.AreEqual(1, AllSubscriptions(manager).Count);

        AddSymbol(quoteData, "CCC");
        await manager.SynchronizeSymbolsAsync();

        Assert.AreEqual(2, AllSubscriptions(manager).Count, "a second subscription is needed");
        CollectionAssert.AreEqual(new List<string> { "AAATSTQ", "BBBTSTQ", "CCCTSTQ" }, AllSymbolNames(manager));
    }


    [TestMethod]
    public async Task EmptiedSubscriptionAndBundleAreDropped()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA", volume: 100000);
        CryptoSymbol bbb = AddSymbol(quoteData, "BBB");

        // One symbol per subscription, one subscription per bundle: two bundles
        SubscriptionManager manager = CreateManager(symbolsPerSubscription: 1, subscriptionsPerBundle: 1);
        await manager.StartAsync();
        Assert.AreEqual(2, manager.SubscriptionBundleList.Count);

        quoteData.MinimalVolume = 5000;
        bbb.Volume = 10;
        bbb.VolumeAboveThreshold = false;
        await manager.SynchronizeSymbolsAsync();

        Assert.AreEqual(1, manager.SubscriptionBundleList.Count, "the emptied bundle should be gone");
        CollectionAssert.AreEqual(new List<string> { "AAATSTQ" }, AllSymbolNames(manager));
    }


    [TestMethod]
    public async Task NameKeepsTrackOfTheSymbolCount()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
        await manager.StartAsync();
        Assert.IsTrue(AllSubscriptions(manager)[0].Name.EndsWith("(1)"), "one symbol");

        AddSymbol(quoteData, "BBB");
        await manager.SynchronizeSymbolsAsync();

        Assert.IsTrue(AllSubscriptions(manager)[0].Name.EndsWith("(2)"),
            $"the name should follow the symbol count, but is {AllSubscriptions(manager)[0].Name}");
    }


    [TestMethod]
    public async Task LookupFollowsTheAddedSymbol()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
        await manager.StartAsync();

        AddSymbol(quoteData, "BBB");
        await manager.SynchronizeSymbolsAsync();

        // The socket callback resolves an incoming update through this lookup
        var subscription = AllSubscriptions(manager)[0];
        Assert.IsTrue(subscription.SymbolByExchangeName.ContainsKey($"BBB-{Quote}"),
            "an update for the added symbol would be dropped without this entry");
        Assert.AreEqual(subscription.SymbolList.Count, subscription.SymbolByExchangeName.Count);
        Assert.AreEqual(subscription.SymbolList.Count, subscription.ExchangeNames.Count);
    }


    private static (SubscriptionManager Manager, ExchangeOptions Options) CreateCachedManager()
    {
        ExchangeOptions options = new() { ExchangeName = "TestExchange" };
        options.SetDefaultOptions("TestExchange", Quote, 500, true, 10, 10);
        return (new SubscriptionManager(options, typeof(FakeCachedSubscription), CryptoTickerType.kline), options);
    }


    /// <summary>
    /// Flat candles count as activity, on purpose: a HIP-3 deployed market on HyperLiquid Perpetual
    /// (DRAMUSDC.IO, IONQUSDC.IO, USTECHUSDC.MKTS) routinely goes 30 to over 300 minutes between real
    /// trades, measured against its own candle history on 26-09-2026 - nowhere near a broken feed. A
    /// brief experiment (commit 8ae5cf4e) split this out into a separate LastSocketActivity that
    /// ignored invented candles, which restarted HyperLiquid Perpetual repeatedly for exactly those
    /// symbols. Reverted the same day: a market can legitimately stay silent far longer than any
    /// threshold we would want to set here, and TimerRestartStreams already rebuilds every
    /// subscription once every 24 hours regardless, so there is an outer bound without this check
    /// having to guess one.
    /// </summary>
    [TestMethod]
    public async Task CachedTickerWithOnlyInventedCandlesIsNotReportedInactive()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        IClock previousClock = GlobalData.Clock;
        FixedClock clock = new() { UtcNow = new DateTime(2026, 9, 19, 8, 0, 0, DateTimeKind.Utc) };
        GlobalData.Clock = clock;
        try
        {
            var (manager, options) = CreateCachedManager();
            await manager.StartAsync();
            var subscription = (FakeCachedSubscription)manager.SubscriptionBundleList[0].SubscriptionList[0];

            // The exchange genuinely has no trade to report while the connection stays up. The flush
            // keeps inventing a flat candle every minute, and each one marks a ticker count.
            for (int minute = 1; minute <= 30; minute++)
            {
                clock.UtcNow = clock.UtcNow.AddMinutes(1);
                subscription.SimulateInventedMinute();
            }

            Assert.IsTrue(subscription.LastActivity > clock.UtcNow - options.MaximumTickerInactivity,
                "the invented candles keep LastActivity fresh - that is what trusts the subscription");
            Assert.IsFalse(manager.NeedsRestart(),
                "a market that is simply quiet must not be rebuilt, however many minutes it stays that way");
        }
        finally
        {
            GlobalData.Clock = previousClock;
        }
    }


    [TestMethod]
    public async Task CachedTickerThatKeepsReceivingIsLeftAlone()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        IClock previousClock = GlobalData.Clock;
        FixedClock clock = new() { UtcNow = new DateTime(2026, 9, 19, 8, 0, 0, DateTimeKind.Utc) };
        GlobalData.Clock = clock;
        try
        {
            var (manager, _) = CreateCachedManager();
            await manager.StartAsync();
            var subscription = (FakeCachedSubscription)manager.SubscriptionBundleList[0].SubscriptionList[0];

            for (int minute = 1; minute <= 30; minute++)
            {
                clock.UtcNow = clock.UtcNow.AddMinutes(1);
                subscription.SimulateSocketUpdate();
                subscription.SimulateInventedMinute();
            }

            Assert.IsFalse(manager.NeedsRestart(),
                "a market that keeps delivering must not be rebuilt");
        }
        finally
        {
            GlobalData.Clock = previousClock;
        }
    }


    /// <summary>
    /// Binance Perpetual, night of 19-11-2026: a connection dropped at 22:26:48, the five minute check
    /// fired at 22:27:01, the restart round it started cut through the recovery the package was
    /// already making, and at 22:28:51 the whole session was restarted. Eleven other drops that night
    /// recovered on their own within 1 to 41 seconds. A connection that has only just dropped is
    /// therefore neither a reason for a round nor part of one.
    /// </summary>
    [TestMethod]
    public async Task ConnectionThatJustDroppedIsLeftToThePackage()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        IClock previousClock = GlobalData.Clock;
        FixedClock clock = new() { UtcNow = new DateTime(2026, 11, 19, 21, 26, 48, DateTimeKind.Utc) };
        GlobalData.Clock = clock;
        try
        {
            SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
            await manager.StartAsync();
            FakeSubscription subscription = AllSubscriptions(manager)[0];

            subscription.MarkConnectionLost();
            clock.UtcNow = clock.UtcNow.AddSeconds(13);

            Assert.IsFalse(manager.NeedsRestart(), "13 seconds after the drop the package is still reconnecting");
            Assert.IsTrue(manager.HasReconnectingSubscriptions, "the session has to know it should look again soon");

            await manager.CheckSubscriptions();
            Assert.AreEqual(0, subscription.StopCount, "a round must not stop a subscription that is reconnecting");
            Assert.AreEqual(1, subscription.StartCount, "and so it is not started a second time either");

            // The package brings it back, as it did eleven times that night
            subscription.ConnectionIsLost = false;
            clock.UtcNow = clock.UtcNow.AddSeconds(30);
            subscription.SimulateUpdate();
            Assert.IsFalse(manager.NeedsRestart(), "a recovered connection is no reason for a restart");
            Assert.IsFalse(manager.HasReconnectingSubscriptions, "and nothing is reconnecting any more");
        }
        finally
        {
            GlobalData.Clock = previousClock;
        }
    }


    [TestMethod]
    public async Task ConnectionThatStaysDownIsRestartedAfterTheGracePeriod()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        IClock previousClock = GlobalData.Clock;
        FixedClock clock = new() { UtcNow = new DateTime(2026, 11, 19, 21, 26, 48, DateTimeKind.Utc) };
        GlobalData.Clock = clock;
        try
        {
            SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
            await manager.StartAsync();
            FakeSubscription subscription = AllSubscriptions(manager)[0];

            subscription.MarkConnectionLost();

            // A failed resubscribe makes the package drop the connection again and report it again.
            // That must not start the period anew, or a connection that never comes back would be
            // left alone for ever.
            clock.UtcNow = clock.UtcNow.AddSeconds(50);
            subscription.MarkConnectionLost();
            Assert.IsFalse(manager.NeedsRestart(), "50 seconds is still inside the grace period");

            clock.UtcNow = clock.UtcNow.AddSeconds(11);
            Assert.IsTrue(manager.NeedsRestart(), "61 seconds after the FIRST report the package has had its chance");
            Assert.IsFalse(manager.HasReconnectingSubscriptions);

            await manager.CheckSubscriptions();
            Assert.AreEqual(1, subscription.StopCount, "now the round restarts it");
            Assert.AreEqual(2, subscription.StartCount);
        }
        finally
        {
            GlobalData.Clock = previousClock;
        }
    }


    /// <summary>
    /// The flag can also be raised without a moment (a subscription class doing its own bookkeeping).
    /// Such a loss has no known age and gets no grace: it counts at once, as it always did.
    /// </summary>
    [TestMethod]
    public async Task LostConnectionOfUnknownAgeCountsAtOnce()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
        await manager.StartAsync();
        FakeSubscription subscription = AllSubscriptions(manager)[0];

        subscription.ConnectionIsLost = true;

        Assert.IsTrue(manager.NeedsRestart());
        Assert.IsFalse(manager.HasReconnectingSubscriptions);
    }


    /// <summary>
    /// HyperLiquid Perpetual, 27-11-2026 23:57:32: the check ran a second after a drop, so the session
    /// looked again 30 seconds later. Nothing had been delivered in those 30 seconds, which is normal
    /// for a 1m stream, and 61 healthy subscriptions were restarted for it.
    /// </summary>
    [TestMethod]
    public async Task TwoChecksShortlyAfterEachOtherDoNotFlagAHealthySubscription()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        IClock previousClock = GlobalData.Clock;
        FixedClock clock = new() { UtcNow = new DateTime(2026, 11, 27, 22, 57, 0, DateTimeKind.Utc) };
        GlobalData.Clock = clock;
        try
        {
            SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
            await manager.StartAsync();
            FakeSubscription subscription = AllSubscriptions(manager)[0];

            subscription.SimulateUpdate();
            clock.UtcNow = clock.UtcNow.AddSeconds(5);
            Assert.IsFalse(manager.NeedsRestart());

            clock.UtcNow = clock.UtcNow.AddSeconds(30);
            Assert.IsFalse(manager.NeedsRestart(), "30 seconds without a message is normal for a 1m stream");
            Assert.IsFalse(subscription.NeedsRestart, "and the flag must not be left standing either");
        }
        finally
        {
            GlobalData.Clock = previousClock;
        }
    }


    /// <summary>
    /// Binance Perpetual, 29-11-2026 16:05: one subscription had failed to start, the round restarted it
    /// successfully, and the check right after the round still said no because the count was the same as
    /// at the check before the round. That one was more than five minutes old, so time between two
    /// checks alone is not enough: the start of the subscription has to count.
    /// </summary>
    [TestMethod]
    public async Task SubscriptionThatWasJustRestartedIsNotFlaggedAgain()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        IClock previousClock = GlobalData.Clock;
        FixedClock clock = new() { UtcNow = new DateTime(2026, 11, 29, 15, 0, 5, DateTimeKind.Utc) };
        GlobalData.Clock = clock;
        try
        {
            SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
            await manager.StartAsync();
            FakeSubscription subscription = AllSubscriptions(manager)[0];

            subscription.SimulateUpdate();
            Assert.IsFalse(manager.NeedsRestart());

            // The start at the hourly symbol change fails, the five minute check finds it
            subscription.NeedsRestart = true;
            subscription.ErrorDuringStartup = true;
            clock.UtcNow = clock.UtcNow.AddMinutes(5);
            Assert.IsTrue(manager.NeedsRestart());

            await manager.CheckSubscriptions();
            Assert.AreEqual(1, subscription.StopCount);

            // What Subscription.StartAsync does, the fake only counts
            subscription.NeedsRestart = false;
            subscription.ErrorDuringStartup = false;
            subscription.SimulateStart();
            Assert.IsFalse(manager.NeedsRestart(), "the round succeeded, nothing arrived yet");

            clock.UtcNow = clock.UtcNow.AddSeconds(30);
            Assert.IsFalse(manager.NeedsRestart(), "nor 30 seconds later, at the check that used to escalate");
        }
        finally
        {
            GlobalData.Clock = previousClock;
        }
    }


    /// <summary>The reason the check exists: a socket that stays up but stops delivering is still found.</summary>
    [TestMethod]
    public async Task SubscriptionThatReallyFellSilentIsStillRestarted()
    {
        CryptoQuoteData quoteData = PrepareQuote();
        AddSymbol(quoteData, "AAA");

        IClock previousClock = GlobalData.Clock;
        FixedClock clock = new() { UtcNow = new DateTime(2026, 11, 29, 15, 0, 0, DateTimeKind.Utc) };
        GlobalData.Clock = clock;
        try
        {
            SubscriptionManager manager = CreateManager(symbolsPerSubscription: 10);
            await manager.StartAsync();
            AllSubscriptions(manager)[0].SimulateUpdate();
            Assert.IsFalse(manager.NeedsRestart());

            clock.UtcNow = clock.UtcNow.AddMinutes(4);
            Assert.IsFalse(manager.NeedsRestart(), "four minutes is still inside the limit");

            clock.UtcNow = clock.UtcNow.AddMinutes(2);
            Assert.IsTrue(manager.NeedsRestart(), "six minutes without anything is a dead subscription");
        }
        finally
        {
            GlobalData.Clock = previousClock;
        }
    }
}
