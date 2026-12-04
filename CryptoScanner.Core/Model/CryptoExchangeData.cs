using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;

using System.Collections.Concurrent;

namespace CryptoScanner.Core.Model;

public class CryptoExchangeData
{
    // Trade rulez
    // Pausing because of trading rules
    // Per side since 04-12-2026: a rule with a direction pauses only one side (see CryptoPauseDirection)
    public PauseTradingRule PauseTradingLong { get; } = new();
    public PauseTradingRule PauseTradingShort { get; } = new();

    // The rules are calculated once per minute for both sides together, and the emulator asks from
    // several symbol threads at once
    public object PauseTradingLock { get; } = new();

    public PauseTradingRule GetPauseTrading(CryptoTradeSide side)
        => side == CryptoTradeSide.Long ? PauseTradingLong : PauseTradingShort;

    /// <summary>True while either side is paused, for the status icon on the dashboard.</summary>
    public bool IsPausedByTradingRules(DateTime utcNow)
        => !PauseTradingLong.Calculated.HasValue
        || (PauseTradingLong.Until.HasValue && PauseTradingLong.Until > utcNow)
        || (PauseTradingShort.Until.HasValue && PauseTradingShort.Until > utcNow);


    // Symbols
    /// <summary>
    /// Scanner names for which this exchange currently publishes MORE than one instrument. Binance
    /// offers BTCUSDT (perpetual) next to BTCUSDT_261225 (quarterly), and both carry base BTC and
    /// quote USDT, so both parse to the scanner name "BTCUSDT". Filled by the exchange's
    /// GetSymbolsAsync from the instruments it rejected; empty until that has run once.
    ///
    /// Used by the candle database migration: candles stored under such a name cannot be assumed to
    /// come from the instrument we use today, so they are not adopted but fetched again.
    /// </summary>
    public HashSet<string> AmbiguousSymbolNames { get; } = new(StringComparer.OrdinalIgnoreCase);


    // Quotes
    // Account data per quote for the barometer and pauzing rules
    // Key = QuoteName
    public Dictionary<string, CryptoQuoteData> QuoteDataList { get; set; } = [];

    // Guards the lazy creation of QuoteDataList entries in GetQuoteData. The emulator processes the
    // symbols of one minute in parallel, and several share the same quote (e.g. USDT), so they would
    // otherwise concurrently insert into this non-thread-safe Dictionary and corrupt it.
    private readonly object quoteDataLock = new();


    // Assets
    // Assets + locking (unused as we are aiming for Altrady as platform)
    // Key = assetName
    // ConcurrentDictionary (was SortedList): asset updates arrive from several threads at once
    // (exchange balance callbacks, PaperAssets.Change on order fills, PositionMonitor reads), and
    // SortedList is not thread-safe - a concurrent Add/Remove could resize its internal arrays while
    // another thread's TryGetValue was mid-read, occasionally handing back a matched key with a still-
    // null value slot (NullReferenceException in PositionMonitor.HandleEntryPart). AssetListSemaphore
    // is kept for the compound multi-asset transactions in PaperAssets.Change/CreateAsset - that's
    // about business-logic atomicity, not collection safety.
    public SemaphoreSlim AssetListSemaphore { get; set; } = new(1);
    public DateTime? LastRefreshAssets { get; set; } = null;
    public ConcurrentDictionary<string, CryptoAsset> AssetList { get; } = new();


    // Open positions
    // Open positions Key = symbolName
    // (for speed we have removed this from the symbol data)
    // ConcurrentDictionary (was SortedList): the emulator processes symbols in parallel, so positions
    // are added/looked up/removed from several threads at once. Keys are per symbol, so different
    // threads never touch the same entry; the concurrent collection just keeps the structural
    // operations (TryAdd/TryRemove/enumerate) safe. No code relied on the sorted order (only the
    // Telegram ShowPositions display, which is cosmetic).
    // Since 23-10-2026 a strategy with parallel positions files each of its positions under
    // "symbol#id" instead (PositionTools.PositionListKey); PositionTools.PositionsOf finds them all.
    public ConcurrentDictionary<string, CryptoPosition> PositionList { get; } = new();



    /// <summary>
    /// Clear cached information (after change of exchange), assets, orders, trades and positions
    /// </summary>
    public void Clear()
    {
        PauseTradingLong.Clear();
        PauseTradingShort.Clear();

        AssetList.Clear();
        LastRefreshAssets = null;

        QuoteDataList.Clear();

        PositionList.Clear();
    }


    private CryptoQuoteData GetQuoteData(string quoteName)
    {
        // Lock the whole read+lazy-add: a Dictionary is unsafe for a concurrent read while another
        // thread is inserting, so reads must be inside the lock too. Few quotes + trivial body, so
        // contention is negligible. Without this the emulator's parallel symbol processing corrupts
        // QuoteDataList (InvalidOperationException in Dictionary.TryInsert).
        lock (quoteDataLock)
        {
            if (!QuoteDataList.TryGetValue(quoteName, out CryptoQuoteData? quoteData))
            {
                quoteData = new() { Name = quoteName };
                QuoteDataList[quoteName] = quoteData;
            }
            return quoteData;
        }
    }


    public CryptoBarometerData GetBarometer(string quoteName, CryptoIntervalPeriod intervalPeriod)
    {
        CryptoQuoteData quoteData = GetQuoteData(quoteName);
        return quoteData.BarometerDataList[intervalPeriod];
    }


    public CryptoPauseBarometer GetPauseRule(string quoteName, CryptoTradeSide side)
    {
        CryptoQuoteData quoteData = GetQuoteData(quoteName);
        return quoteData.PauseBarometerList[side];
    }


    //public CryptoSymbolData GetSymbolData(string symbolName)
    //{
    //    if (!SymbolDataList.TryGetValue(symbolName, out CryptoSymbolData? symbolData))
    //    {
    //        symbolData = new() { SymbolName = symbolName };
    //        SymbolDataList.TryAdd(symbolName, symbolData);
    //    }
    //    return symbolData;
    //}


    //public AccountSymbolInterval GetSymbolTrendData(string symbolName, CryptoIntervalPeriod intervalPeriod)
    //{
    //    AccountSymbol symbolData = GetSymbolData(symbolName);
    //    return symbolData.Get(intervalPeriod);
    //}


    //public static void GetAssetsFromDatabase(CryptoDatabase database, CryptoPosition position)
    //{
    //    // De parts
    //    string sql = string.Format("select * from asset where TradeAccountId={0}", accountId);
    //    foreach (CryptoPositionPart part in database.Connection.Query<CryptoPositionPart>(sql))
    //    {
    //        if (part.IntervalId.HasValue && GlobalData.IntervalListId.TryGetValue((int)position.IntervalId!, out CryptoInterval? interval))
    //            part.Interval = interval!;
    //        AddPositionPart(position, part);
    //    }

    //}

}
