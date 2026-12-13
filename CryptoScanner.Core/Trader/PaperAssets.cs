using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;

using Dapper;
using Dapper.Contrib.Extensions;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.Core.Trader;

/// <summary>
/// Papertrading asset management
/// <para>
/// Two values, two very different mechanisms:
/// <list type="bullet">
/// <item><b>Total</b> is booked incrementally, and only when an order actually fills. A fill is a
/// one-off event guarded by <see cref="CryptoPositionStep.IsCalculated"/>, so it can be added up
/// safely.</item>
/// <item><b>Locked</b> is DERIVED - recomputed from the orders that are open right now (see
/// <see cref="RecalculateLocked"/>). It is never accumulated, because accumulating it is exactly
/// what broke the old implementation.</item>
/// </list>
/// </para>
/// </summary>
public class PaperAssets
{
    /// <summary>
    /// The amount the paper-assets screen offers as a reset amount, and the amount an emulator run
    /// starts with when its configuration does not say otherwise. It is a starting point for a screen
    /// and for a run, deliberately not a setting: the starting balances of a paper account are said
    /// in <see cref="Settings.SettingsTrading.PaperAssetDefaults"/>, coin by coin.
    /// </summary>
    public const decimal DefaultStartCapital = 10000m;


    /// <summary>
    /// Hand out the balances a paper account starts with - on an empty database and on every reset.
    /// <para>
    /// A filled <see cref="Settings.SettingsTrading.PaperAssetDefaults"/> IS the starting point, coin
    /// by coin, and may hold coins that are never traded as a quote coin. It always wins.
    /// </para>
    /// <para>
    /// Only when that list is empty does <paramref name="fallback"/> apply: the amount typed in the
    /// paper-assets screen, or the start capital of an emulator run, handed out to every traded quote
    /// coin. Zero says there is no such amount - the scanner passes zero, so a paper account whose
    /// default asset list is empty starts at nothing and says so instead of inventing money.
    /// </para>
    /// <para>
    /// <paramref name="defaults"/> replaces the saved list for this one call - the trader settings
    /// screen resets with the rows it shows, which may not have been saved yet.
    /// </para>
    /// </summary>
    private static void SeedStartBalances(Model.CryptoExchange activeExchange, decimal fallback, bool logToTab,
        List<CryptoPaperAssetDefault>? defaults = null)
    {
        defaults ??= GlobalData.Settings.Trading.PaperAssetDefaults;
        if (defaults.Count > 0)
        {
            foreach (CryptoPaperAssetDefault entry in defaults)
            {
                // An entry without a coin or without an amount is a half-filled row in the settings
                // screen, not an instruction to hand out nothing.
                if (string.IsNullOrWhiteSpace(entry.Name) || entry.Total <= 0)
                    continue;

                // In capitals, the way coins are administered everywhere else - "btc" typed in the
                // settings screen would otherwise land next to the real BTC balance.
                string name = entry.Name.Trim().ToUpperInvariant();
                CreateAsset(activeExchange, name, entry.Total);
                if (logToTab)
                    GlobalData.AddTextToLogTab($"Paper asset {name} started at {entry.Total.ToString0()}");
            }

            // A default list without the coin this exchange trades in leaves every signal refused
            if (logToTab)
            {
                foreach (string missing in TradedQuotesMissing(GlobalData.Settings.QuoteCoins.Values, defaults))
                    GlobalData.AddTextToLogTab($"Warning: the default paper assets hold no {missing}, the coin this exchange " +
                        $"trades in - no position can be opened until {missing} is booked or given a default " +
                        "under Paper assets (column Default)");
            }
            return;
        }

        if (fallback <= 0)
        {
            if (logToTab)
                GlobalData.AddTextToLogTab("No default paper assets configured, the paper account starts empty " +
                    "(Tools -> Paper assets, column Default)");
            return;
        }

        foreach (CryptoQuoteData quoteData in GlobalData.Settings.QuoteCoins.Values)
        {
            if (quoteData.FetchCandles)
            {
                CreateAsset(activeExchange, quoteData.Name, fallback);
                if (logToTab)
                    GlobalData.AddTextToLogTab($"Paper asset {quoteData.Name} started at {fallback.ToString0()}");
            }
        }
    }


    /// <summary>
    /// The quote coins that are traded (FetchCandles) but have no amount in the default paper assets.
    /// </summary>
    internal static List<string> TradedQuotesMissing(IEnumerable<CryptoQuoteData> quotes, List<CryptoPaperAssetDefault> defaults)
    {
        HashSet<string> present = new(defaults
            .Where(d => !string.IsNullOrWhiteSpace(d.Name) && d.Total > 0)
            .Select(d => d.Name.Trim().ToUpperInvariant()));
        return quotes.Where(q => q.FetchCandles && !present.Contains(q.Name.ToUpperInvariant()))
            .Select(q => q.Name.ToUpperInvariant()).ToList();
    }


    public static void LoadAssets(Model.CryptoExchange activeExchange)
    {
        ScannerLog.Logger.Trace($"PaperAssets.LoadAssets: account {activeExchange.Name}");

        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            using CryptoDatabase database = new();
            database.Open();

            activeExchange.Data.AssetList.Clear();

            //foreach (CryptoAsset asset in database.Connection.GetAll<CryptoAsset>())
            // Only the balances of this exchange (since 31-10-2026). Reading them all put the paper
            // account of the previous exchange on the new one after a switch.
            foreach (CryptoAsset asset in database.Connection.Query<CryptoAsset>(
                "select * from Asset where ExchangeId = @id", new { id = activeExchange.Id }))
            {
                activeExchange.Data.AssetList.TryAdd(asset.Name, asset);
            }

            // Hand out the starting balances only when there is nothing at all - a fresh database.
            // Seeding per missing coin instead would top the balance up again on every restart, which
            // silently hands free money to a paper session that had traded itself down to zero.
            // Starting over on purpose goes through ResetAssets (Tools -> Paper assets, or the
            // emulator at the start of a run). No fallback amount here: the scanner reads its starting
            // balances from the default asset list and nowhere else.
            // A row that only carries a default (DefaultTotal, no balance) does not count as a balance:
            // before 31-10-2026 such a coin had no row at all, and the account counted as empty.
            if (activeExchange.Data.AssetList.Values.All(a => a.Total == 0 && a.Locked == 0))
            {
                SeedStartBalances(activeExchange, 0m, logToTab: true);
            }

            RecalculateLocked(activeExchange);
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }
    }

    public static CryptoAsset CreateAsset(Model.CryptoExchange activeExchange, string name, decimal defaultTotal)
    {
        if (!activeExchange.Data.AssetList.TryGetValue(name, out CryptoAsset? asset))
        {
            asset = new()
            {
                ExchangeId = activeExchange.Id,
                Name = name,
                Locked = 0,
                Free = defaultTotal,
                Total = defaultTotal,
            };
            activeExchange.Data.AssetList.TryAdd(asset.Name, asset);

            SaveCreatedAsset(asset);

            // Money that appears without a trade behind it, so the capital line can tell the start
            // capital apart from something that was earned.
            AssetAdjustmentTools.Record(activeExchange, asset.Name, 0, defaultTotal,
                CryptoAssetAdjustmentReason.StartCapital);
        }
        else if (asset.Total == 0 && asset.Locked == 0 && defaultTotal != 0)
        {
            // A row that only held its default (see ResetAssets): the start capital goes into it,
            // a second row for the same coin would be read back as two balances
            asset.ExchangeId = activeExchange.Id;
            asset.Total = defaultTotal;
            asset.Free = defaultTotal;

            SaveCreatedAsset(asset);

            AssetAdjustmentTools.Record(activeExchange, asset.Name, 0, defaultTotal,
                CryptoAssetAdjustmentReason.StartCapital);
        }
        return asset;
    }

    /// <summary>
    /// The row of an asset that got its start capital: in the table, or in memory during an emulator
    /// run (RunStore, 11-12-2026).
    /// </summary>
    private static void SaveCreatedAsset(CryptoAsset asset)
    {
        if (RunStore.Holds(asset))
        {
            RunStore.Save(asset);
            return;
        }

        using CryptoDatabase database = new();
        database.Open();

        if (asset.Id == 0)
            database.Connection.Insert(asset);
        else
            database.Connection.Update(asset);
    }

    internal static CryptoAsset FindOrCreateAsset(Model.CryptoExchange activeExchange, string name)
    {
        if (!activeExchange.Data.AssetList.TryGetValue(name, out CryptoAsset? assetBase))
        {
            assetBase = new()
            {
                ExchangeId = activeExchange.Id,
                Name = name,
                Free = 0,
                Total = 0,
                Locked = 0,
            };
            activeExchange.Data.AssetList.TryAdd(assetBase.Name, assetBase);
        }

        return assetBase;
    }

    /// <summary>
    /// Wipe every paper balance and hand out the starting balances again - the default asset list
    /// when there is one, and otherwise the traded quote coins at <paramref name="startCapital"/>
    /// (see <see cref="SeedStartBalances"/>). The emulator calls this at the start of a run so every
    /// run starts with the same money; the UI offers it as a "start over". <paramref name="defaults"/>
    /// takes the place of the saved default asset list, null keeps the saved one.
    /// </summary>
    public static void ResetAssets(Model.CryptoExchange activeExchange, decimal startCapital,
        List<CryptoPaperAssetDefault>? defaults = null)
    {
        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            // Scoped so the connection is closed again before CreateAsset opens its own one below
            using (CryptoDatabase database = new())
            {
                database.Open();
                //database.Connection.Execute("delete from Asset");
                // Only this exchange, and the Default column stays: it is a setting, not a balance
                // (since 31-10-2026). A row with a default keeps its place with nothing in it.
                database.Connection.Execute("delete from Asset where ExchangeId = @id and cast(DefaultTotal as REAL) = 0",
                    new { id = activeExchange.Id });
                database.Connection.Execute("update Asset set Total = '0', Free = '0', Locked = '0' where ExchangeId = @id",
                    new { id = activeExchange.Id });
            }

            // Everything that is thrown away here leaves the account, so it belongs in the ledger -
            // read before the list is cleared, because after that the amounts are gone.
            foreach (CryptoAsset removed in activeExchange.Data.AssetList.Values)
                AssetAdjustmentTools.Record(activeExchange, removed.Name, removed.Total, 0,
                    CryptoAssetAdjustmentReason.Reset);

            activeExchange.Data.AssetList.Clear();

            // The rows that are left are the ones with a default, now empty. They go back into the
            // list, so the start capital below lands in them instead of in a second row per coin. The
            // list in memory cannot be trusted for that: the emulator clears it before every run
            // (ReplayRunner.ResetRunState), and that left two rows per default coin (31-10-2026).
            using (CryptoDatabase database = new())
            {
                database.Open();
                foreach (CryptoAsset asset in database.Connection.Query<CryptoAsset>(
                    "select * from Asset where ExchangeId = @id", new { id = activeExchange.Id }))
                {
                    activeExchange.Data.AssetList.TryAdd(asset.Name, asset);
                }
            }
            Overcommitted.Clear();

            // Silent: the emulator resets at the start of every run, and a line per coin per run
            // buries the log. The caller says what it handed out.
            SeedStartBalances(activeExchange, startCapital, logToTab: false, defaults);
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }
    }


    /// <summary>
    /// Set one asset to an exact amount - the manual correction from the UI.
    /// </summary>
    public static void SetAsset(Model.CryptoExchange activeExchange, string name, decimal total)
    {
        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            CryptoAsset asset = FindOrCreateAsset(activeExchange, name);
            decimal previousTotal = asset.Total;
            asset.Total = total;

            RecalculateLocked(activeExchange);

            using CryptoDatabase database = new();
            database.Open();
            using var transaction = database.BeginTransaction();
            UpdateAsset(activeExchange, database, transaction, asset);
            transaction.Commit();

            // Money in or out without a trade behind it. Correcting a balance to zero is how the
            // paper-assets screen deletes a coin, and UpdateAsset above then drops the row - which is
            // exactly why this is recorded in a table of its own and not next to the balance.
            AssetAdjustmentTools.Record(activeExchange, name, previousTotal, total,
                CryptoAssetAdjustmentReason.ManualCorrection);
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }
    }


    /// <summary>
    /// Bring the reservations up to date, taking the lock itself. For callers outside the trader that
    /// just want to look at the balances (the paper-assets window); inside the trader
    /// <see cref="RecalculateLocked"/> is called while the lock is already held.
    /// </summary>
    public static void RefreshLocked(Model.CryptoExchange activeExchange)
    {
        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            RecalculateLocked(activeExchange);
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }
    }


    /// <summary>
    /// Recompute the locked amount of every asset from the order steps that are open right now, and
    /// derive Free from it.
    /// <para>
    /// Locked is a DERIVED value, never a running total. It used to be tracked with +/- deltas: an
    /// order locked its value at the order price and released it again at the fill price. Those two
    /// are rarely equal - a market entry is placed at Symbol.LastPrice but filled at the candle
    /// close - so every trade left a little bit locked forever. The free balance kept shrinking until
    /// no new position could be opened, which is what made asset management look broken. Recomputing
    /// removes that failure mode by construction: whatever happened before, the locked amount always
    /// matches the orders that are actually on the book.
    /// </para>
    /// <para>The caller must hold the AssetListSemaphore.</para>
    /// </summary>
    internal static void RecalculateLocked(Model.CryptoExchange activeExchange)
    {
        // Real trading and Altrady get the balance INCLUDING the locked part from the exchange
        // itself, so recomputing here would overwrite the truth with our own guess.
        if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.RealTrading || GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.Altrady)
            return;

        // Build the new amounts first and only then apply them. The emulator walks symbols in
        // parallel and every thread mutates the part/step lists of its own position; those are plain
        // SortedLists, so enumerating another symbol's position can collide with that symbol's
        // thread. Computing into a separate dictionary keeps such a collision from leaving half-reset
        // amounts behind - we keep the previous ones and the next order event redoes the work.
        Dictionary<string, decimal>? lockedPerAsset = CalculateLockedAmounts(activeExchange);
        if (lockedPerAsset == null)
            return;

        foreach (string assetName in lockedPerAsset.Keys)
            FindOrCreateAsset(activeExchange, assetName);

        foreach (CryptoAsset asset in activeExchange.Data.AssetList.Values)
        {
            asset.Locked = lockedPerAsset.TryGetValue(asset.Name, out decimal locked) ? locked : 0;
            asset.Free = asset.Total - asset.Locked;
            WarnWhenOvercommitted(asset);
            // An asset cannot have more reserved than it holds - as long as asset management is what
            // hands out the money. With it switched off the trader spends money it does not have on
            // purpose, and flooring the result here would hide exactly the number the run is meant
            // to show.
            if (asset.Free < 0 && GlobalData.Settings.Trading.UseAssetManagement)
                asset.Free = 0;
        }
    }


    // Coins that are currently overcommitted, so the warning below is written once per episode and
    // not on every balance read
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Overcommitted = new();

    /// <summary>
    /// The watchdog for the whole reservation model: with asset management on, what is reserved can
    /// never be more than what is held. When it is, the checks let through something they should have
    /// refused - which is how both leaks of 30-09-2026 would have shown up on their first tight run
    /// (shorts that freed money, and ladders nobody held back). The floor to zero right after this
    /// hides that number, so it is read here, before.
    /// <para>
    /// One percent of the balance is tolerated: an entry is weighed at the price of the check and
    /// filled a moment later, and a quantity rounded up to the size grid adds a little on top.
    /// </para>
    /// </summary>
    private static void WarnWhenOvercommitted(CryptoAsset asset)
    {
        if (!GlobalData.Settings.Trading.UseAssetManagement)
            return;

        decimal tolerance = Math.Max(1m, asset.Total / 100m);
        if (asset.Free < -tolerance)
        {
            if (Overcommitted.TryAdd(asset.Name, true))
                GlobalData.AddErrorToLogTab($"Asset management: {asset.Name} is overcommitted - locked {asset.Locked.ToString0()} "
                    + $"against a balance of {asset.Total.ToString0()} ({asset.Free.ToString0()} short). A check let through "
                    + "an order or position it should have refused.");
        }
        else if (asset.Free >= 0)
            Overcommitted.TryRemove(asset.Name, out _);
    }


    /// <summary>
    /// The amount every asset has tied up in open orders. Returns null when the position
    /// administration kept changing underneath us (see <see cref="RecalculateLocked"/>).
    /// </summary>
    private static Dictionary<string, decimal>? CalculateLockedAmounts(Model.CryptoExchange activeExchange)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Dictionary<string, decimal> locked = [];
            try
            {
                foreach (CryptoPosition position in activeExchange.Data.PositionList.Values)
                {
                    CryptoSymbol symbol = position.Symbol;

                    // What a short has sold so far and bought back, counted from the fills
                    decimal shortSoldValue = 0;
                    decimal shortSoldQuantity = 0;
                    decimal shortBoughtQuantity = 0;

                    foreach (CryptoPositionPart part in position.PartList.Values)
                    {
                        foreach (CryptoPositionStep step in part.StepList.Values)
                        {
                            if (position.Side == CryptoTradeSide.Short && step.QuantityFilled > 0)
                            {
                                if (step.Side == CryptoOrderSide.Sell)
                                {
                                    shortSoldValue += step.QuoteQuantityFilled;
                                    shortSoldQuantity += step.QuantityFilled;
                                }
                                else
                                    shortBoughtQuantity += step.QuantityFilled;
                            }

                            // Only an order that is still on the book reserves anything
                            if (step.Status != CryptoOrderStatus.New && step.Status != CryptoOrderStatus.PartiallyFilled)
                                continue;

                            // Whatever is not filled yet stays reserved
                            decimal openQuantity = step.Quantity - step.QuantityFilled;
                            if (openQuantity <= 0)
                                continue;

                            if (position.Side == CryptoTradeSide.Long && step.Side == CryptoOrderSide.Sell)
                            {
                                // Long take profit or stop loss: the base coins themselves are on the book
                                AddLocked(locked, symbol.Base, openQuantity);
                            }
                            else if (position.Side == CryptoTradeSide.Short && step.Side == CryptoOrderSide.Buy)
                            {
                                // Short take profit or stop loss: closing reserves nothing of its own, the
                                // filled short below already holds its full value.
                            }
                            else
                            {
                                // Everything else reserves quote: a long entry pays quote, and a short entry
                                // or DCA sell puts up its value as collateral while it is on the book.
                                // A stop order carries its price in StopPrice, not in Price.
                                decimal price = step.Price > 0 ? step.Price : step.StopPrice ?? 0;
                                AddLocked(locked, symbol.Quote, openQuantity * price);
                            }
                        }
                    }

                    // A filled short books its sale proceeds onto the quote balance (see Change), but that
                    // money is owed: the coins still have to be bought back. So the open part of the short
                    // holds twice its entry value - once for the proceeds that are not ours, and once as
                    // the collateral a leverage 1 position puts up. The net effect on Free is the same as
                    // a long of the same size: the entry value leaves the free balance.
                    // Reserving only the pending buy-back order at its take profit price (the old reading)
                    // let every short ADD free money - 800 sold, about 645 reserved - so a run full of
                    // shorts could open far more positions than its start capital allowed.
                    decimal shortOpenQuantity = shortSoldQuantity - shortBoughtQuantity;
                    if (shortOpenQuantity > 0 && shortSoldQuantity > 0)
                    {
                        decimal shortOpenValue = shortOpenQuantity * shortSoldValue / shortSoldQuantity;
                        AddLocked(locked, symbol.Quote, 2 * shortOpenValue);
                    }

                    // What the position was promised but has not put on the book yet: the entry
                    // before its order is placed, and the DCA levels before theirs are.
                    decimal unplaced = UnplacedCommitment(position);
                    if (unplaced > 0)
                        AddLocked(locked, symbol.Quote, unplaced);
                }
                return locked;
            }
            catch (InvalidOperationException)
            {
                // "Collection was modified" - another symbol's thread changed its position while we
                // were walking it. Retry; whatever we computed so far is discarded.
            }
        }

        ScannerLog.Logger.Trace("PaperAssets.CalculateLockedAmounts: positions kept changing, keeping the previous amounts");
        return null;
    }


    /// <summary>
    /// What an open position has been promised but not yet put on the book, in quote.
    /// <para>
    /// The asset check at entry approves the entry AND every DCA level behind it
    /// (AssetTools.CheckAvailableAssets with reserveForDca). But only orders that are on the book are
    /// locked, and the DCA orders only go on the book once the entry has filled - for a limit entry
    /// that can take several candles, and even a market entry goes through the position thread first.
    /// In between, the next position saw that money as free: with 1000 capital and positions of
    /// 100 + a 200% level, eight positions passed the check where three fit, and most of them then
    /// found no money left for their ladder. Holding the promise back until the order exists closes
    /// that gap. The same holds for the entry itself between creating the position and placing its
    /// order.
    /// </para>
    /// <para>
    /// Only with asset management on - without it nothing is refused for lack of money anyway.
    /// </para>
    /// </summary>
    internal static decimal UnplacedCommitment(CryptoPosition position)
        => UnplacedEntryCommitment(position) + UnplacedDcaCommitment(position);


    /// <summary>The entry value of a position whose entry order has not been placed yet.</summary>
    internal static decimal UnplacedEntryCommitment(CryptoPosition position)
    {
        if (!IsHoldingPromises(position) || position.Invested > 0)
            return 0;

        foreach (CryptoPositionPart part in position.PartList.Values)
        {
            if (part.Purpose == CryptoPartPurpose.Entry && part.StepList.Count > 0)
                return 0; // the entry order exists and is locked (or filled) on its own
        }
        return position.PlannedEntryAmount ?? position.EntryAmount ?? 0;
    }


    /// <summary>
    /// The DCA levels a position will still place: the levels it has no part for yet (the same list
    /// PositionMonitor places from), plus parts that were created but whose order is not on the book yet.
    /// Nothing once the profit lock has armed, because no DCA order is placed after that.
    /// </summary>
    internal static decimal UnplacedDcaCommitment(CryptoPosition position)
    {
        if (!IsHoldingPromises(position) || position.SlMovedToBreakEven)
            return 0;

        decimal entryAmount = position.EntryAmount ?? position.PlannedEntryAmount ?? 0;
        if (entryAmount <= 0)
            return 0;

        List<CryptoDcaEntry> dcaList = TradeTools.EffectiveDcaList(position);
        decimal reserved = 0;
        foreach (int levelIndex in PositionMonitor.MissingDcaLevelIndexes(position))
            reserved += entryAmount * dcaList[levelIndex].Factor / 100m;

        foreach (CryptoPositionPart part in position.PartList.Values)
        {
            if (part.Purpose != CryptoPartPurpose.Dca || part.CloseTime.HasValue || part.StepList.Count > 0)
                continue;
            // PartNumber is the 1-based DCA level once the position has been recalculated, which
            // PositionMonitor does right after creating the parts and before placing their orders
            int levelIndex = part.PartNumber - 1;
            if (levelIndex >= 0 && levelIndex < dcaList.Count)
                reserved += entryAmount * dcaList[levelIndex].Factor / 100m;
        }
        return reserved;
    }


    private static bool IsHoldingPromises(CryptoPosition position)
    {
        if (!GlobalData.Settings.Trading.UseAssetManagement || position.CloseTime.HasValue)
            return false;
        return position.Status == CryptoPositionStatus.Waiting || position.Status == CryptoPositionStatus.Trading;
    }


    private static void AddLocked(Dictionary<string, decimal> locked, string assetName, decimal value)
    {
        locked[assetName] = locked.TryGetValue(assetName, out decimal current) ? current + value : value;
    }

    public static void UpdateAsset(Model.CryptoExchange activeExchange, CryptoDatabase? database, SqliteTransaction? transaction, CryptoAsset asset)
    {
        // Quote
        // The floors only apply while asset management guards the entries; without that guard a
        // balance is allowed to go negative, see RecalculateLocked.
        bool useAssetManagement = GlobalData.Settings.Trading.UseAssetManagement;
        if (asset.Total < 0 && useAssetManagement)
            asset.Total = 0; // fix
        if (asset.Locked < 0)
            asset.Locked = 0; // fix
        asset.Free = asset.Total - asset.Locked;
        if (asset.Free < 0 && useAssetManagement)
            asset.Free = 0; // fix

        // Only drop an asset once it is really gone: nothing left AND nothing reserved for an open
        // order. Deleting it while orders were still on the book threw their reservation away.
        // Nor while it carries a default: that is the setting of the next reset (since 31-10-2026).
        asset.ExchangeId = activeExchange.Id;
        bool gone = asset.Total == 0 && asset.Locked == 0 && asset.DefaultTotal == 0;
        if (gone)
            activeExchange.Data.AssetList.TryRemove(asset.Name, out _);

        // The emulator writes the row at the end of the minute (TradeWrites); the bookkeeping above
        // in memory is the same either way.
        if (database == null || transaction == null)
        {
            GlobalData.ThreadSaveObjects!.Defer(asset);
            return;
        }
        WriteAsset(database, transaction, asset, gone);
    }

    private static void WriteAsset(CryptoDatabase database, SqliteTransaction transaction, CryptoAsset asset, bool gone)
    {
        if (gone)
        {
            if (asset.Id > 0)
                database.Connection.Delete(asset, transaction);
        }
        else
        {
            if (asset.Id == 0)
                database.Connection.Insert(asset, transaction);
            else
                database.Connection.Update(asset, transaction);
        }
    }

    /// <summary>
    /// Write an asset that waited in the save queue (emulator). Whether it is still held is decided
    /// now, from the list in memory, not from its numbers: the asset may have been dropped from the
    /// list since it was queued, or a new object with the same name may have taken its place.
    /// </summary>
    internal static void WriteDeferredAsset(CryptoDatabase database, SqliteTransaction transaction, CryptoAsset asset)
    {
        //bool held = GlobalData.ExchangeListId.TryGetValue(asset.ExchangeId, out Model.CryptoExchange? exchange)
        //    && exchange.Data.AssetList.TryGetValue(asset.Name, out CryptoAsset? current)
        //    && ReferenceEquals(current, asset);
        bool held = IsHeld(asset);
        WriteAsset(database, transaction, asset, !held);
    }


    /// <summary>
    /// Whether this asset object is still the balance of its coin in the asset list: it may have been
    /// dropped since it was queued, or a new object with the same name may have taken its place.
    /// </summary>
    internal static bool IsHeld(CryptoAsset asset) =>
        GlobalData.ExchangeListId.TryGetValue(asset.ExchangeId, out Model.CryptoExchange? exchange)
        && exchange.Data.AssetList.TryGetValue(asset.Name, out CryptoAsset? current)
        && ReferenceEquals(current, asset);

    /// <summary>
    /// The rows of these assets after a change: in one transaction, or in the emulator at the end of
    /// the minute (TradeWrites).
    /// </summary>
    private static void PersistAssets(Model.CryptoExchange activeExchange, params CryptoAsset[] assets)
    {
        if (TradeWrites.Deferred)
        {
            foreach (CryptoAsset asset in assets)
                UpdateAsset(activeExchange, null, null, asset);
            return;
        }

        using CryptoDatabase database = new();
        database.Open();
        using var transaction = database.BeginTransaction();
        foreach (CryptoAsset asset in assets)
            UpdateAsset(activeExchange, database, transaction, asset);
        transaction.Commit();
    }

    /// <summary>
    /// Book the commission of a filled order. A commission is always a cost: it lowers the asset it
    /// was charged in, whatever the trade side or the order side was.
    /// <para>
    /// This used to be done by calling <see cref="Change"/> with negative quantities. Change applies
    /// a different sign per side, so that trick subtracted the fee on one side and ADDED it on the
    /// other (futures long entry, short take profit) - an error of twice the fee - and it counted the
    /// fee as a reservation on top of that.
    /// </para>
    /// </summary>
    public static void BookCommission(Model.CryptoExchange activeExchange, CryptoSymbol symbol,
        decimal commissionBase, decimal commissionQuote, string debugText)
    {
        // No asset management for these available (although, would be very nice for Altraady)
        if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.RealTrading || GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.Altrady)
            return;
        if (commissionBase == 0 && commissionQuote == 0)
            return;

        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            CryptoAsset assetBase = FindOrCreateAsset(activeExchange, symbol.Base); // Base asset (BTC)
            CryptoAsset assetQuote = FindOrCreateAsset(activeExchange, symbol.Quote); // Quote asset (USDT)

            assetBase.Total -= commissionBase;
            assetQuote.Total -= commissionQuote;

            RecalculateLocked(activeExchange);

            PersistAssets(activeExchange, assetBase, assetQuote);

            if (GlobalData.Settings.General.DebugAssetManagement)
                GlobalData.AddTextToLogTab($"Debug asset commission {symbol.Name} {assetBase.Name}=-{commissionBase} {assetQuote.Name}=-{commissionQuote} {debugText}");
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }
    }


    /// <summary>
    /// Book a funding settlement of an open position on the quote balance: received positive, paid
    /// negative. It is a result of the position, like a fill, so it is not recorded as an adjustment.
    /// </summary>
    public static void BookFunding(Model.CryptoExchange activeExchange, CryptoSymbol symbol, decimal amount, string debugText)
    {
        // Same reason as Change and BookCommission: with real trading or Altrady the balances are
        // kept at the exchange and none of this bookkeeping applies.
        if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.RealTrading || GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.Altrady)
            return;
        if (amount == 0)
            return;

        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            CryptoAsset assetQuote = FindOrCreateAsset(activeExchange, symbol.Quote);
            assetQuote.Total += amount;

            RecalculateLocked(activeExchange);

            PersistAssets(activeExchange, assetQuote);

            if (GlobalData.Settings.General.DebugAssetManagement)
                GlobalData.AddTextToLogTab($"Debug asset funding {symbol.Name} {assetQuote.Name}={amount} {debugText}");
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }
    }


    /// <summary>
    /// Undo what a position did to the balances, as if it had never been opened. For deleting a
    /// position from the database: the row disappears, so the money it moved has to disappear with it.
    ///
    /// <para>
    /// Only the FILLED part needs undoing. An order that is still on the book never moved anything, it
    /// only reserved - and the reservation is derived from the orders that are open right now (see
    /// <see cref="RecalculateLocked"/>), so it releases itself the moment the position leaves the
    /// position list.
    /// </para>
    /// <para>
    /// What a position moved is exactly what it administers, whichever way the fills went:
    /// <list type="bullet">
    /// <item><b>Long</b> - base changed by <c>Quantity</c> (already net of the base commission) and
    /// quote by <c>Returned - Invested - Commission</c>.</item>
    /// <item><b>Short</b> - a short never touches base except for a commission charged in it, and
    /// quote changed by <c>Invested - Returned - Commission</c>.</item>
    /// </list>
    /// Both are the profit formula of that side, which is no coincidence: what a position leaves
    /// behind in cash IS its result. Note that they are built from the raw fields and NOT from
    /// <see cref="CryptoPosition.Profit"/>, because that one is corrected for RemainingDust and would
    /// hand back a different amount than was ever booked.
    /// </para>
    /// <para>
    /// Where it matters most is a short. Its proceeds land on the balance at the entry while the coins
    /// it owes are only ever derived from the open position, so deleting one without this would leave
    /// the proceeds behind and let the debt evaporate - the full size of the position, as free money.
    /// </para>
    /// </summary>
    public static void ReversePosition(Model.CryptoExchange activeExchange, CryptoPosition position)
    {
        // Same reason as Change and BookCommission: with real trading or Altrady the balances are
        // kept at the exchange and none of this bookkeeping applies.
        if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.RealTrading || GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.Altrady)
            return;

        decimal baseChange, quoteChange;
        if (position.Side == CryptoTradeSide.Long)
        {
            baseChange = position.Quantity;
            quoteChange = position.Returned - position.Invested - position.Commission;
        }
        else
        {
            baseChange = -position.CommissionBase;
            quoteChange = position.Invested - position.Returned - position.Commission;
        }
        // The funding was booked on the quote balance as well (BookFunding)
        quoteChange += position.Funding;

        if (baseChange == 0 && quoteChange == 0)
            return; // nothing was ever filled

        CryptoSymbol symbol = position.Symbol;
        decimal previousBase, previousQuote;

        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            CryptoAsset assetBase = FindOrCreateAsset(activeExchange, symbol.Base);
            CryptoAsset assetQuote = FindOrCreateAsset(activeExchange, symbol.Quote);

            previousBase = assetBase.Total;
            previousQuote = assetQuote.Total;

            assetBase.Total -= baseChange;
            assetQuote.Total -= quoteChange;

            RecalculateLocked(activeExchange);

            using CryptoDatabase database = new();
            database.Open();
            using var transaction = database.BeginTransaction();
            UpdateAsset(activeExchange, database, transaction, assetBase);
            UpdateAsset(activeExchange, database, transaction, assetQuote);
            transaction.Commit();

            if (GlobalData.Settings.General.DebugAssetManagement)
                GlobalData.AddTextToLogTab($"Debug asset reversal {symbol.Name} {position.Side} position={position.Id} " +
                    $"{assetBase.Name}={-baseChange} {assetQuote.Name}={-quoteChange}");
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }

        // Outside the lock, because the ledger opens its own connection. Money that moves without a
        // trade behind it, so the capital line must not read it as a result - a deleted losing
        // position gives its loss back, and that is not profit.
        AssetAdjustmentTools.Record(activeExchange, symbol.Base, previousBase, previousBase - baseChange,
            CryptoAssetAdjustmentReason.PositionDeleted);
        AssetAdjustmentTools.Record(activeExchange, symbol.Quote, previousQuote, previousQuote - quoteChange,
            CryptoAssetAdjustmentReason.PositionDeleted);
    }


    public static void Change(Model.CryptoExchange activeExchange, CryptoSymbol symbol, CryptoTradeSide tradeSide, CryptoOrderSide side,
        CryptoOrderStatus status, decimal quantity, decimal quoteQuantity, string debugText)
    {
        // No asset management for these available (although, would be very nice for Altraady)
        if (GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.RealTrading || GlobalData.Settings.Trading.TradeVia == CryptoTradeVia.Altrady)
            return;

        activeExchange.Data.AssetListSemaphore.Wait();
        try
        {
            CryptoAsset assetBase = FindOrCreateAsset(activeExchange, symbol.Base); // Base asset (BTC)
            CryptoAsset assetQuote = FindOrCreateAsset(activeExchange, symbol.Quote); // Quote asset (USDT)
            if (GlobalData.Settings.General.DebugAssetManagement)
                GlobalData.AddTextToLogTab($"Debug asset before {symbol.Name} {tradeSide} {side} {assetBase.Name} total={assetBase.Total} locked={assetBase.Locked}  {assetQuote.Name} total={assetQuote.Total} locked={assetQuote.Locked} {debugText}");


            // Manipulate assets (example BTCUSDT)

            // Only a fill moves money. Placing an order and cancelling it again changes nothing but
            // the reservation, and that is derived from the open steps in RecalculateLocked below.
            // When an order is filled the total USDT will be higher and BTC will be lower


            if (status.IsFilled())
            {
                if (tradeSide == CryptoTradeSide.Long)
                {
                    // going long it will increase the quote (no changes needed)

                    if (side == CryptoOrderSide.Buy) // entry
                    {
                        assetBase.Total += quantity;
                        assetQuote.Total -= quoteQuantity;
                    }

                    if (side == CryptoOrderSide.Sell) // tp or sl
                    {
                        assetBase.Total -= quantity;
                        assetQuote.Total += quoteQuantity;
                    }
                }
                else
                {
                    // Short: tracked entirely via quote (USDT) — base is not modified.
                    // This matches both spot-margin and USDT-margined futures behaviour.
                    // Entry (Sell): receive sale proceeds in quote.
                    // TP/SL (Buy): pay buyback cost from quote.

                    if (side == CryptoOrderSide.Sell) // entry: sell base, receive quote proceeds
                        assetQuote.Total += quoteQuantity;     // quote increases (sale proceeds received)

                    if (side == CryptoOrderSide.Buy) // tp or sl: buy back base, spend quote
                        assetQuote.Total -= quoteQuantity;     // quote decreases (buyback cost paid)
                }
            }

            // The reservation of every open order, this one included
            RecalculateLocked(activeExchange);


            PersistAssets(activeExchange, assetBase, assetQuote);

            // Base
            //if (assetBase.Total < 0)
            //    assetBase.Total = 0; // fix
            //if (assetBase.Locked < 0)
            //    assetBase.Locked = 0; // fix

            //assetBase.Free = assetBase.Total - Math.Abs(assetBase.Locked);

            //if (assetBase.Total == 0)
            //{
            //    tradeAccount.Data.AssetList.Remove(assetBase.Name);
            //    if (assetBase.Id > 0)
            //        database.Connection.Delete(assetBase, transaction);
            //}
            //else
            //{
            //    if (assetBase.Id == 0)
            //        database.Connection.Insert(assetBase, transaction);
            //    else
            //        database.Connection.Update(assetBase, transaction);
            //}

            //// Quote
            //if (assetQuote.Total < 0)
            //    assetQuote.Total = 0; // fix
            //if (assetQuote.Locked < 0)
            //    assetQuote.Locked = 0; // fix

            //assetQuote.Free = assetQuote.Total - Math.Abs(assetQuote.Locked);

            //if (assetQuote.Total == 0)
            //{
            //    tradeAccount.Data.AssetList.Remove(assetQuote.Name);
            //    if (assetQuote.Id > 0)
            //        database.Connection.Delete(assetQuote, transaction);
            //}
            //else
            //{
            //    if (assetQuote.Id == 0)
            //        database.Connection.Insert(assetQuote, transaction);
            //    else
            //        database.Connection.Update(assetQuote, transaction);
            //}

            if (GlobalData.Settings.General.DebugAssetManagement)
                GlobalData.AddTextToLogTab($"Debug asset after {symbol.Name} {tradeSide} {side} {assetBase.Name} total={assetBase.Total} locked={assetBase.Locked}  {assetQuote.Name} total={assetQuote.Total} locked={assetQuote.Locked} {debugText}");
        }
        finally
        {
            activeExchange.Data.AssetListSemaphore.Release();
        }
    }


}
