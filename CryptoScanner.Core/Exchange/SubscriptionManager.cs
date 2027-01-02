using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Exchange;

public enum CryptoTickerType
{
    user,
    price,
    kline
}

/// <summary>
/// Owns all subscriptions of one kind (kline, price or user) for one exchange, and keeps them alive.
///
/// The layout is three levels deep:
///
///   SubscriptionManager              one per kind, per exchange
///   └── SubscriptionBundle           one socket client, holds up to SubscriptionsPerBundle
///       └── Subscription             one subscription at the exchange
///           └── SymbolList           up to SymbolLimitPerSubscription symbols
///
/// So 500 symbols with SymbolLimitPerSubscription 50 and SubscriptionsPerBundle 10 become
/// 10 subscriptions of 50 symbols, all riding on the socket client of a single bundle. The user
/// subscription has no symbols at all: it listens to the account, so there is one of everything.
///
/// A bundle is not the websocket connection itself - the exchange library owns those and decides
/// how many subscriptions share one. In practice they share a single connection per bundle, which
/// is why losing a connection marks every subscription in that bundle at the same time.
///
/// Correction, measured 24-08-2026: only when the exchange sets SocketSubscriptionsCombineTarget to
/// the same number as SubscriptionsPerBundle. Left on the library default a client spreads its
/// subscriptions over connections of ten, so a bundle of thirty is three connections and a drop
/// marks ten subscriptions, not thirty. See the note above ExchangeOptions.SubscriptionsPerBundle.
/// </summary>
public class SubscriptionManager(ExchangeOptions exchangeOptions, Type subscriptionType, CryptoTickerType tickerType)
{
    internal ExchangeOptions ExchangeOptions { get; set; } = exchangeOptions;
    internal List<SubscriptionBundle> SubscriptionBundleList { get; set; } = [];
    internal Type SubscriptionType { get; set; } = subscriptionType;
    internal CryptoTickerType TickerType { get; set; } = tickerType;
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// One at a time through the four paths that start, stop or rearrange subscriptions:
    /// <see cref="StartAsync"/>, <see cref="StopAsync"/>, <see cref="CheckSubscriptions"/> and
    /// <see cref="SynchronizeSymbolsAsync"/>.
    /// <para>
    /// Two of them run from timers that know nothing of each other - TimerCheckDataStream_Tick (every
    /// 5 minutes, 30 seconds while there is trouble) and the hourly refresh cycle, which calls
    /// CheckSubscriptions and SynchronizeSymbolsAsync one after the other. Two overlapping restart
    /// rounds both pass the "already started" test in Subscription.StartAsync, both subscribe, and
    /// the second assignment overwrites the first: that first UpdateSubscription is never
    /// unsubscribed, keeps delivering into the same callback and keeps counting against the
    /// subscription limit of the exchange (HyperLiquid allows 1000 per address). The same two paths
    /// also walk SubscriptionBundleList while the synchronisation removes entries from it, which
    /// throws "Collection was modified" on the timer thread where System.Timers.Timer swallows it
    /// and that check silently stops happening.
    /// </para>
    /// <para>
    /// These four never call each other, so there is no recursion to worry about. NeedsRestart and
    /// DumpSubscriptionInfo only read and stay outside.
    /// </para>
    /// </summary>
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    /// <summary>
    /// Voor de user subscription
    /// </summary>
    private List<Subscription> CreateUserSubscription(ref int symbolCount)
    {
        symbolCount = 0;
        List<Subscription> subscriptionList = [];

        if (Activator.CreateInstance(SubscriptionType, [ExchangeOptions]) is Subscription subscription)
        {
            subscription.BaseName = "*";
            subscription.TickerType = TickerType;
            subscriptionList.Add(subscription);
        }

        return subscriptionList;
    }


    // Running number for the subscription names, so a subscription added later never reuses the name
    // of one that was removed earlier - that would make the log very hard to follow.
    private int _nameCounter = 0;

    private Subscription CreateSubscription(string quoteName)
    {
        if (Activator.CreateInstance(SubscriptionType, [ExchangeOptions]) is not Subscription subscription)
            throw new InvalidOperationException($"Could not create a {SubscriptionType.Name}");

        subscription.BaseName = $"{quoteName}#{_nameCounter++}";
        subscription.TickerType = TickerType;
        return subscription;
    }


    /// <summary>
    /// The symbols that should be subscribed to right now, per quote. Both the initial layout and the
    /// later synchronisation read from here, so they can never disagree about who belongs.
    /// </summary>
    private List<(CryptoQuoteData QuoteData, List<CryptoSymbol> Symbols)> GetWantedSymbolsPerQuote()
    {
        List<(CryptoQuoteData, List<CryptoSymbol>)> result = [];
        foreach (CryptoQuoteData quoteData in GlobalData.Settings.QuoteCoins.Values.ToList())
        {
            if (!quoteData.FetchCandles || quoteData.SymbolList.Count == 0)
                continue;

            List<CryptoSymbol> symbols = [];
            foreach (CryptoSymbol symbol in quoteData.SymbolList.ToList())
            {
                // Limit the amount of symbols (this has impact on the barometer)
                if (ExchangeOptions.LimitAmountOfSymbols && !symbol.EnoughVolume() && !symbol.IsTrading())
                    continue;
                symbols.Add(symbol);
            }

            if (symbols.Count > 0)
                result.Add((quoteData, symbols));
        }
        return result;
    }


    /// <summary>
    /// Prepare the kline subscription groups
    /// </summary>
    private List<Subscription> CreateTheSubscriptions(ref int symbolCount)
    {
        // Splits de symbols
        symbolCount = 0;
        List<Subscription> subscriptionList = [];
        foreach (var (quoteData, symbols) in GetWantedSymbolsPerQuote())
        {
            List<Subscription> subscriptions = [];

            int x = symbols.Count;
            while (x > 0)
            {
                subscriptions.Add(CreateSubscription(quoteData.Name));
                x -= ExchangeOptions.SymbolLimitPerSubscription;
            }

            // Divide the symbols evenly
            List<List<CryptoSymbol>> buckets = [];
            foreach (var _ in subscriptions)
                buckets.Add([]);

            x = 0;
            foreach (CryptoSymbol symbol in symbols)
            {
                buckets[x].Add(symbol);

                x++;
                if (x >= subscriptions.Count)
                    x = 0;
                symbolCount++;
            }

            // kan gecombineerd worden ^^
            for (int i = 0; i < subscriptions.Count; i++)
            {
                subscriptions[i].SetSymbols(buckets[i]);
                subscriptionList.Add(subscriptions[i]);
            }
        }
        return subscriptionList;
    }

    public virtual async Task StartAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StartInternalAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }


    private async Task StartInternalAsync()
    {
        if (!Enabled)
        {
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} {TickerType} subscriptions are disabled");
            return;
        }

        // Is al gestart
        if (SubscriptionBundleList.Count > 0)
        {
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} {TickerType} is already started");
            return;
        }

        List<string> list = [];
        foreach (CryptoQuoteData quoteData in GlobalData.Settings.QuoteCoins.Values.ToList())
        {
            if (quoteData.FetchCandles && quoteData.SymbolList.Count > 0)
            {
                list.Add(quoteData.Name);
            }
        }
        string textQuotes = String.Join(",", list);
        GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} starting {TickerType} subscriptions for ({textQuotes})");


        // Splits de symbols (user subscription is much simpler)
        int symbolCount = 0;
        List<Subscription> subscriptionList;
        if (TickerType == CryptoTickerType.user)
            subscriptionList = CreateUserSubscription(ref symbolCount);
        else
            subscriptionList = CreateTheSubscriptions(ref symbolCount);


        // Vanwege technische limiet reduceren we het aantal subscriptions per client
        while (subscriptionList.Count > 0)
        {
            SubscriptionBundle bundle = new();
            SubscriptionBundleList.Add(bundle);
            bundle.SocketClient = null; // todo

            // Dit zou ook met een Take() kunnen, maar ach dit werkt ook
            while (subscriptionList.Count > 0 && bundle.SubscriptionList.Count < ExchangeOptions.SubscriptionsPerBundle)
            {
                var subscription = subscriptionList[0];
                subscription.SubscriptionBundle = bundle;
                bundle.SubscriptionList.Add(subscription);
                subscriptionList.Remove(subscription);
            }
        }


        // Maak er taken van
        List<Subscription> toStart = [];
        foreach (var bundle in SubscriptionBundleList)
        {
            foreach (var subscription in bundle.SubscriptionList)
                toStart.Add(subscription);
        }
        List<Task> taskList = await StartStaggeredAsync(toStart);


        string text = "";
        if (taskList.Count != 0)
        {
            await Task.WhenAll(taskList).ConfigureAwait(false);
            if (TickerType != CryptoTickerType.user)
                text = $" for {symbolCount} symbols";
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} started {TickerType} subscriptions{text} over {SubscriptionBundleList.Count} bundles");
        }
        else
        {
            if (TickerType != CryptoTickerType.user)
                text = $" with 0 symbols!";
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} started {TickerType} subscriptions{text}");
        }




        // Herkansing? (de echte vraag is waarom er fouten ontstaan tijdens het opstarten)
        // Die vraag is op 18-08-2026 beantwoord: de golf hierboven ging in één keer de deur uit, en
        // een beurs die het aantal berichten per seconde begrenst weigert dan een deel. Sinds de
        // spreiding in StartStaggeredAsync hoort deze herkansing zeldzaam te worden.
        symbolCount = 0;
        List<Subscription> toRetry = [];
        foreach (var bundle in SubscriptionBundleList)
        {
            foreach (var subscription in bundle.SubscriptionList)
            {
                if (subscription.ErrorDuringStartup || subscription.NeedsRestart)
                {
                    toRetry.Add(subscription);
                    symbolCount += subscription.SymbolList.Count;
                }
            }
        }
        taskList = await StartStaggeredAsync(toRetry);
        if (taskList.Count != 0)
        {
            await Task.WhenAll(taskList).ConfigureAwait(false);
            if (TickerType != CryptoTickerType.user)
                text = $" for {symbolCount} symbols";
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} retry - started {TickerType} subscriptions{text} over {SubscriptionBundleList.Count} bundles");
        }
    }


    // How long the whole set of subscriptions may take to go out, and the largest gap between two of
    // them. The budget is what bounds a big set: 307 subscriptions (HyperLiquid Spot) leave 32
    // milliseconds between two, so about 30 messages a second instead of 307 in one burst. The cap
    // is what keeps a small set quick: without it seven subscriptions would sit 1.4 seconds apart for
    // no reason, with it they are done in under two seconds.
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(10);
    private const int MaximumStaggerMilliseconds = 250;

    /// <summary>
    /// Start every subscription in the list, spread out over <see cref="SubscribeBudget"/> instead of
    /// all at once.
    /// <para>
    /// Every subscription is one message to the exchange, and they all used to leave in the same
    /// instant. Exchanges that bound the number of messages per second answer that with a refusal for
    /// part of the set - on the night of 17-08-2026 HyperLiquid Perpetual logged "retry - started for 55
    /// symbols" after a restart of 70, and those refusals set the restart flag again, which triggered
    /// the next restart. Spreading them costs at most ten seconds of a run that lasts all night.
    /// </para>
    /// <para>
    /// The returned tasks are NOT awaited here; the caller decides when to wait for them, exactly as
    /// it did when they were started in a plain loop.
    /// </para>
    /// </summary>
    private static async Task<List<Task>> StartStaggeredAsync(List<Subscription> subscriptions)
    {
        List<Task> taskList = [];
        if (subscriptions.Count == 0)
            return taskList;

        int stagger = Math.Min(MaximumStaggerMilliseconds,
            (int)(SubscribeBudget.TotalMilliseconds / subscriptions.Count));

        for (int index = 0; index < subscriptions.Count; index++)
        {
            var subscription = subscriptions[index];
            taskList.Add(Task.Run(subscription.StartAsync));

            // Not after the last one - that would only add a pause before the caller starts waiting.
            if (stagger > 0 && index < subscriptions.Count - 1)
                await Task.Delay(stagger).ConfigureAwait(false);
        }
        return taskList;
    }


    public virtual async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }


    private async Task StopInternalAsync()
    {
        if (!Enabled)
            return;

        if (SubscriptionBundleList.Count != 0)
        {
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} {TickerType} subscriptions stopping");
            List<Task> taskList = [];
            foreach (var bundle in SubscriptionBundleList)
            {
                foreach (var subscription in bundle.SubscriptionList)
                {
                    Task task = Task.Run(subscription.StopAsync);
                    taskList.Add(task);
                }
            }
            await Task.WhenAll(taskList).ConfigureAwait(false);
            ScannerLog.Logger.Trace($"{ExchangeOptions.ExchangeName} {TickerType} subscriptions stopped");
            SubscriptionBundleList.Clear();
        }
        else
            ScannerLog.Logger.Trace($"{ExchangeOptions.ExchangeName} {TickerType} subscriptions already stopped");
    }


    public virtual void Reset()
    {
        // Over a copy of both lists, for the same reason as NeedsRestart: this is called from the
        // user interface while SynchronizeSymbolsAsync may be removing a subscription or a bundle.
        foreach (var bundle in SubscriptionBundleList.ToList())
        {
            foreach (var subscription in bundle.SubscriptionList.ToList())
            {
                Interlocked.Exchange(ref subscription.TickerCount, 0);
                // Also reset TickerCountLast so NeedsRestart() doesn't false-trigger
                // when the new count reaches the same value as before the reset.
                subscription.TickerCountLast = 0;
            }
        }
    }


    public virtual int Count()
    {
        int tickerCount = 0;
        // Over a copy of both lists, see Reset.
        foreach (var bundle in SubscriptionBundleList.ToList())
        {
            foreach (var subscription in bundle.SubscriptionList.ToList())
            {
                tickerCount += subscription.TickerCount;
            }
        }
        return tickerCount;
    }

    // A 1m subscription that has not delivered anything for this long is considered dead. The check runs
    // in UTC so a daylight saving switch cannot make a healthy subscription look inactive for an hour.
    //
    // Five minutes since 18-08-2026, and since then this is the ONLY inactivity check we do ourselves: the
    // SocketNoDataTimeout of one minute in every Api.cs is switched off (see the remarks there). That
    // one fired on coins that were merely untraded, and each time it did, the reconnect cost the cached
    // ticker the 1m candle it was filling.
    //
    // Five minutes is a deliberate guess, not a measurement, and Marius knows it: no exchange documents
    // how long a coin may go without a trade, because that is a property of the market and not of the
    // API. What we do know is the shape of the risk. Too short and we rebuild healthy subscriptions of
    // quiet coins, which is what we just stopped doing. Too long and a socket that stays up but stops
    // delivering is noticed later - and that case is already covered from the other side by the ping,
    // every 10 seconds. So the cost of being generous here is small and the cost of being strict is
    // what we measured. Worth revisiting with a real number: the longest gap per subscription over a
    // night, which the nightly report can produce from the stored 1m candles.
    //
    // That night arrived on 21/22-08-2026 and the number said five minutes is too strict for the thin
    // markets, so the value moved to ExchangeOptions.MaximumTickerInactivity and each exchange states its
    // own. The default there is still five minutes, so an exchange that says nothing behaves as before.
    public virtual bool NeedsRestart()
    {
        // this get called every 4 or 5 candles, if there was no activity in that period we will schedule a restart

        int count = 0;
        bool restart = false;
        bool reconnecting = false;
        DateTime now = GlobalData.Clock.UtcNow;
        DateTime deadline = now - ExchangeOptions.MaximumTickerInactivity;

        // Over a COPY of both lists. This runs on the timer thread while SynchronizeSymbolsAsync can
        // be removing an emptied subscription or bundle, and an enumerator over a List<T> that is
        // modified throws "Collection was modified". TimerCheckDataStream_Tick is a plain void, so
        // System.Timers.Timer swallows that and this whole check silently does not happen. Copying
        // does not enumerate (List<T> copies through its array), so it cannot throw; a subscription
        // that disappears while we judge it is judged for nothing, which costs nothing.
        foreach (var bundle in SubscriptionBundleList.ToList())
        {
            foreach (var subscription in bundle.SubscriptionList.ToList())
            {
                count++;

                // A connection that dropped a moment ago is the package's to bring back, not ours:
                // see Subscription.ConnectionLossGracePeriod. That goes for the NeedsRestart flag as
                // well, because a resubscribe attempt that fails during that recovery raises it and
                // the restore that follows takes it down again. Not a reason for a restart, and not
                // judged on inactivity either - it cannot deliver while it is down.
                if (subscription.IsReconnecting(now))
                {
                    reconnecting = true;
                    continue;
                }

                // Also restart subscriptions that lost their connection (flag set by TickerConnectionLost/TickerException)
                if (subscription.NeedsRestart || subscription.ConnectionIsLost)
                {
                    restart = true;
                    continue;
                }

                // A market that is closed delivers nothing, and both checks below would read that as a
                // broken subscription: the inactivity check because nothing came in, and the ticker count
                // check because the count has not moved. Only the stock broker ever says no here; every
                // crypto exchange trades around the clock.
                if (!subscription.IsExpectingData)
                    continue;

                // Nothing received for a while? Then restart it. This also covers a subscription that never
                // delivered a single candle, which the TickerCount comparison below cannot detect because it
                // only looks at subscriptions that were already running. Only for the kline subscription: a user subscription
                // can legitimately stay quiet for hours when there is no order activity.
                //
                // LastActivity, not just the exchange's own messages: a cached ticker's flat candles count
                // too, on purpose. Reverted 26-09-2026 - splitting them out (LastSocketActivity, commit
                // 8ae5cf4e) restarted HyperLiquid Perpetual repeatedly for DRAMUSDC.IO/IONQUSDC.IO/
                // USTECHUSDC.MKTS, HIP-3 deployed markets that routinely go 30 to over 300 minutes between
                // trades (measured against their own candle history) - nowhere near a broken feed. A market
                // can legitimately stay silent far longer than any threshold we would want to set here, and
                // TimerRestartStreams already rebuilds every subscription once every 24 hours regardless, so
                // there is an outer bound without this check having to guess one.
                if (TickerType == CryptoTickerType.kline && subscription.LastActivity < deadline)
                {
                    restart = true;
                    subscription.NeedsRestart = true;
                    ScannerLog.Logger.Trace($"{TickerType} subscription {subscription.Name} inactive since {subscription.LastActivity} (utc) {subscription.SymbolOverview}");
                    continue;
                }

                // Is this subscription already receiving data?
                if (subscription.TickerCount != 0)
                {
                    // Is there still activity (otherwise restart it)
                    //
                    // An unchanged count only means something when enough time went by. This comparison
                    // assumed five minutes between two calls, but ScannerSession also asks right after a
                    // restart round and again 30 seconds later, and a 1m candle stream often has nothing
                    // to deliver in 30 seconds. Every healthy subscription was then flagged, the flag
                    // stayed up, and the whole session was restarted: HyperLiquid Perpetual 27-11-2026
                    // 23:58 (61 subscriptions, "inactive for 1 minutes") and Binance Perpetual 29-11-2026
                    // 16:05, after a round that had succeeded. So look at the time as well.
                    // LastActivity and not the moment of the previous comparison: a round starts the
                    // subscription again and with that LastActivity, while TickerCountLast is still the
                    // value from before the round.
                    if (subscription.TickerCount == subscription.TickerCountLast && subscription.LastActivity < deadline)
                    {
                        restart = true;
                        subscription.NeedsRestart = true;
                    }
                    subscription.TickerCountLast = subscription.TickerCount;
                }
            }
        }

        //if (restart)
        //    GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeSymbol} check for restart {count} {TickerType} subscriptions {restart}");
        HasReconnectingSubscriptions = reconnecting;
        return restart;
    }

    /// <summary>
    /// Did the last <see cref="NeedsRestart"/> pass over a subscription because its connection dropped
    /// less than <see cref="Subscription.ConnectionLossGracePeriod"/> ago? ScannerSession then looks
    /// again after 30 seconds instead of after five minutes, so a connection the package does not
    /// bring back is noticed shortly after the grace period and not one full check later.
    /// </summary>
    public bool HasReconnectingSubscriptions { get; private set; }


    public virtual async Task CheckSubscriptions()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await CheckSubscriptionsInternalAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }


    private async Task CheckSubscriptionsInternalAsync()
    {
        // Only the subscriptions that reported a problem are restarted. They share a socket client per
        // group, but stopping and starting a single subscription does not disturb its neighbours, so
        // there is no reason to interrupt the healthy ones as well.
        //
        // A connection that is down RIGHT NOW is a reason to restart, a connection that was down an
        // hour ago is not: the package reconnects and resubscribes on its own. This used to look at
        // ConnectionLostCount, which only grows until the next restart, so one short hiccup made every
        // refresh cycle after it rebuild that subscription for nothing - and each rebuild costs the
        // cached tickers the 1m candle they were filling at that moment.
        //
        // And a connection that went down less than Subscription.ConnectionLossGracePeriod ago is not a
        // reason yet either: the package is busy bringing it back, and stopping the subscription in the
        // middle of that is what turned a hiccup of seconds into a restart of the whole session (see
        // the remarks at that constant). This method is also called from the hourly refresh, without
        // NeedsRestart in front of it, so the test has to be here as well.
        DateTime roundStart = GlobalData.Clock.UtcNow;
        List<Subscription> subscriptions = [];
        foreach (var bundle in SubscriptionBundleList)
        {
            foreach (var subscription in bundle.SubscriptionList)
            {
                if (subscription.IsReconnecting(roundStart))
                    continue;
                if (subscription.ConnectionIsLost || subscription.ErrorDuringStartup || subscription.NeedsRestart)
                    subscriptions.Add(subscription);
            }
        }

        if (subscriptions.Count != 0)
        {
            // Name the subscriptions and say WHY each one is being restarted. Without this the log only
            // said how many, and a market that restarts the same handful every time is then
            // indistinguishable from one that restarts a different set each round. Kucoin Perpetual did
            // exactly that on the night of 24/25-08-2026: eleven rounds, exactly fifty minutes apart,
            // always three subscriptions - and nothing in the log or the stored candles could say which
            // three, because the only line carrying the name sits at Trace level in NeedsRestart.
            //
            // Inactivity also prints how long, since that is the number ExchangeOptions
            // .MaximumTickerInactivity has to be measured against.
            DateTime now = GlobalData.Clock.UtcNow;
            List<string> reasons = [];
            foreach (var subscription in subscriptions)
            {
                string reason;
                if (subscription.ConnectionLostFor(now) is TimeSpan lostFor)
                    // With the time, so the log shows the package had its chance before we stepped in
                    reason = $"connection lost {lostFor.TotalSeconds:N0}s ago";
                else if (subscription.ConnectionIsLost)
                    reason = "connection lost";
                else if (subscription.ErrorDuringStartup)
                    reason = "error during startup";
                else
                    // The same moment NeedsRestart judged, so the number in the log matches the decision.
                    reason = $"inactive for {(now - subscription.LastActivity).TotalMinutes:N0} minutes";
                // The counters of the ticker itself, when it keeps any. They say whether the minute
                // timer ran at all, whether the socket delivered anything, and which flush branch
                // fired - see Subscription.ActivityDiagnostics.
                string diagnostics = subscription.ActivityDiagnostics;
                if (diagnostics != "")
                    reasons.Add($"{subscription.Name} {subscription.SymbolOverview} ({reason}; {diagnostics})");
                else
                    reasons.Add($"{subscription.Name} {subscription.SymbolOverview} ({reason})");
            }

            // Stop de getrande subscriptions
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} restarting {subscriptions.Count} {TickerType} subscriptions (stopping): {string.Join(", ", reasons)}");

            List<Task> taskList = [];
            foreach (var subscription in subscriptions)
            {
                Task task = Task.Run(subscription.StopAsync);
                taskList.Add(task);
            }
            await Task.WhenAll(taskList).ConfigureAwait(false);


            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} restarting {subscriptions.Count} {TickerType} subscriptions (stopped)");


            // Start de getrande subscriptions opnieuw
            // We hergebruiken de group nu (de indeling is ingewikkelder geworden)
            //TickerKLineItemBase tickerNew = (TickerKLineItemBase)Activator.CreateInstance(ExchangeOptions.KLineTickerItemType, [ExchangeOptions]);
            //tickerNew.Symbols = subscription.Symbols;
            // Gespreid, om dezelfde reden als bij het opstarten: een herstartronde was juist het
            // moment waarop een golf abonnementen tegelijk de deur uit ging.
            taskList = await StartStaggeredAsync(subscriptions);
            await Task.WhenAll(taskList).ConfigureAwait(false);
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} restarting {subscriptions.Count} {TickerType} subscriptions (finished)");
        }

        // En de applicatie status herstellen (niet 100% zuiver)
        if (GlobalData.ApplicationStatus == Enums.CryptoApplicationStatus.Initializing)
            GlobalData.ApplicationStatus = Enums.CryptoApplicationStatus.Running;

    }

    /// <summary>
    /// Bring the subscribed symbols back in line with the ones that qualify right now. The layout is
    /// decided once in StartAsync, but the symbol list moves: a coin can pass the volume threshold hours
    /// later, or drop below it. Without this, such a symbol never got a subscription and had to lean on
    /// the hourly REST catch-up for its 1m candles - which hit exactly the coins that just became
    /// interesting because their volume spiked.
    ///
    /// Call it after the volumes have been refreshed (CandleBase.UpdateVolumeDecisions) but BEFORE the
    /// candles are fetched, so the live 1m stream of an added symbol and the REST catch-up overlap. The
    /// other way around leaves a gap for every minute boundary that passes in between, and that candle
    /// only arrives an hour later with the next catch-up. Does nothing at all when nothing changed.
    /// </summary>
    public virtual async Task SynchronizeSymbolsAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await SynchronizeSymbolsInternalAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }


    private async Task SynchronizeSymbolsInternalAsync()
    {
        if (!Enabled || TickerType == CryptoTickerType.user || SubscriptionBundleList.Count == 0)
            return;

        // What we serve now, and what we should be serving
        Dictionary<string, Subscription> currentBySymbol = [];
        foreach (var bundle in SubscriptionBundleList)
        {
            foreach (var subscription in bundle.SubscriptionList)
            {
                foreach (var symbol in subscription.SymbolList)
                    currentBySymbol[symbol.Name] = subscription;
            }
        }

        List<CryptoSymbol> added = [];
        List<CryptoSymbol> removed = [];
        HashSet<string> wantedNames = [];
        // Subscriptions that need to be resubscribed because their symbol set changed
        Dictionary<Subscription, List<CryptoSymbol>> newContent = [];

        foreach (var (quoteData, symbols) in GetWantedSymbolsPerQuote())
        {
            foreach (CryptoSymbol symbol in symbols)
            {
                wantedNames.Add(symbol.Name);
                if (!currentBySymbol.ContainsKey(symbol.Name))
                    added.Add(symbol);
            }
        }

        foreach (var entry in currentBySymbol)
        {
            if (!wantedNames.Contains(entry.Key))
            {
                CryptoSymbol? symbol = entry.Value.SymbolList.Find(x => x.Name == entry.Key);
                if (symbol != null)
                    removed.Add(symbol);
            }
        }

        if (added.Count == 0 && removed.Count == 0)
            return;

        // Take the symbols out first, that frees room for the new ones
        foreach (CryptoSymbol symbol in removed)
        {
            Subscription subscription = currentBySymbol[symbol.Name];
            List<CryptoSymbol> content = ContentOf(newContent, subscription);
            content.RemoveAll(x => x.Name == symbol.Name);
        }

        foreach (CryptoSymbol symbol in added)
        {
            Subscription? target = FindSubscriptionWithRoom(symbol, newContent);
            if (target == null)
            {
                // Everything is full, add a subscription and place it in a bundle with room
                target = CreateSubscription(symbol.QuoteData.Name);
                SubscriptionBundle bundle = SubscriptionBundleList.Find(x => x.SubscriptionList.Count < ExchangeOptions.SubscriptionsPerBundle)
                    ?? AddBundle();
                target.SubscriptionBundle = bundle;
                bundle.SubscriptionList.Add(target);
            }
            ContentOf(newContent, target).Add(symbol);
        }

        GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} {TickerType} symbols changed: " +
            $"{added.Count} added, {removed.Count} removed, {newContent.Count} subscriptions affected");
        if (added.Count > 0)
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} added: {string.Join(',', added.Select(x => x.Name))}");
        if (removed.Count > 0)
            GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} removed: {string.Join(',', removed.Select(x => x.Name))}");

        // Stop, rewrite, start again. In that order: the exchange still knows the old symbol set until
        // we resubscribe, and the socket callback must not read the lookup while it is being replaced.
        List<Task> taskList = [];
        foreach (var entry in newContent)
        {
            taskList.Add(Task.Run(entry.Key.StopAsync));
        }
        await Task.WhenAll(taskList).ConfigureAwait(false);

        List<Subscription> emptied = [];
        foreach (var entry in newContent)
        {
            entry.Key.SetSymbols(entry.Value);
            if (entry.Value.Count == 0)
                emptied.Add(entry.Key);
        }

        // Drop the subscriptions that have no symbols left, and the bundles that ran out of subscriptions
        foreach (Subscription subscription in emptied)
        {
            subscription.SubscriptionBundle?.SubscriptionList.Remove(subscription);
            subscription.SubscriptionBundle = null;
        }
        SubscriptionBundleList.RemoveAll(x => x.SubscriptionList.Count == 0);

        taskList.Clear();
        foreach (var entry in newContent)
        {
            if (entry.Value.Count > 0)
                taskList.Add(Task.Run(entry.Key.StartAsync));
        }
        await Task.WhenAll(taskList).ConfigureAwait(false);

        GlobalData.AddTextToLogTab($"{ExchangeOptions.ExchangeName} {TickerType} now serving " +
            $"{currentBySymbol.Count - removed.Count + added.Count} symbols over {SubscriptionBundleList.Count} bundles");
    }


    /// <summary>
    /// The symbols a subscription will serve after this synchronisation, starting from what it serves now.
    /// </summary>
    private static List<CryptoSymbol> ContentOf(Dictionary<Subscription, List<CryptoSymbol>> newContent, Subscription subscription)
    {
        if (!newContent.TryGetValue(subscription, out List<CryptoSymbol>? content))
        {
            content = [.. subscription.SymbolList];
            newContent[subscription] = content;
        }
        return content;
    }


    /// <summary>
    /// An existing subscription of the same quote that still has room for one more symbol.
    /// </summary>
    private Subscription? FindSubscriptionWithRoom(CryptoSymbol symbol, Dictionary<Subscription, List<CryptoSymbol>> newContent)
    {
        foreach (var bundle in SubscriptionBundleList)
        {
            foreach (var subscription in bundle.SubscriptionList)
            {
                if (!subscription.BaseName.StartsWith(symbol.QuoteData.Name + "#", StringComparison.Ordinal))
                    continue;

                int count = newContent.TryGetValue(subscription, out List<CryptoSymbol>? content)
                    ? content.Count
                    : subscription.SymbolList.Count;
                if (count < ExchangeOptions.SymbolLimitPerSubscription)
                    return subscription;
            }
        }
        return null;
    }


    private SubscriptionBundle AddBundle()
    {
        SubscriptionBundle bundle = new();
        SubscriptionBundleList.Add(bundle);
        return bundle;
    }


}
