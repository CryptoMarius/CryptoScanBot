using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Which coins of a run have their candles in memory (30-12-2026).
/// <para>
/// A run replays the whole exchange, 533 coins on Binance Perpetual, of which about 126 have enough volume
/// at any one time. The others were never analysed, but their candles were loaded, handed over, fed to the
/// ZigZags and pruned all the same. The live scanner does not do that either: it only follows the coins
/// above the volume limit. A coin joins above 0.9 x the minimum volume and leaves at 0.75 x, the same two
/// factors (<see cref="CryptoSymbol.VolumeThresholdEnterFactor"/>).
/// </para>
/// <para>
/// Every coin keeps its 1h candles, because the volume is counted from them (<see cref="EmulatorVolume"/>);
/// so the moment a coin joins or leaves is always the close of an hour. Joining is well below the minimum
/// volume a coin needs to trade, and at the same limit as <see cref="CryptoSymbol.EnoughVolume"/>, so
/// everything that is measured over the coins with enough volume (barometer, market trend, market move,
/// market RSI, market state) finds the candles it reads.
/// </para>
/// <para>
/// A coin that leaves is parked (31-12-2026): it keeps its candles and its trend as they are, and when it
/// comes back it only gets what it missed. In run 3585 coins joined 5918 times, which took 594 of the 2464
/// seconds. At most <see cref="MaxParkedCoins"/> coins are parked; the one that left first goes first.
/// </para>
/// </summary>
internal sealed class CoinParticipation
{
    private readonly CryptoScanner.Core.Model.CryptoExchange exchange;
    private readonly HashSet<CryptoSymbol> active = [];
    // Read by the conditions of other coins, whatever their own volume is
    private readonly HashSet<CryptoSymbol> always = [];

    /// <summary>The only interval a coin keeps while it does not take part.</summary>
    public const CryptoIntervalPeriod KeptInterval = CryptoIntervalPeriod.interval1h;

    public int ActiveCount => active.Count;
    public int JoinedCount { get; private set; }
    public int LeftCount { get; private set; }

    /// <summary>
    /// The limit on the memory of the parked coins. A number of coins and not a number of megabytes: what is
    /// parked decides from which candle a trend is built, so a limit that depends on the machine or on the
    /// moment would make the same run give another result. Counted over the volumes of Binance Perpetual,
    /// January to October 2026: with 150 coins 68% of the joins finds the coin parked, with 300 88%, but
    /// those left so long ago that most of their intervals have to be built again anyway.
    /// </summary>
    public const int MaxParkedCoins = 150;

    // The coins that left but still hold their candles, the one that left first in front
    private readonly List<(CryptoSymbol Symbol, CandleTime LeftAt)> parked = [];

    public int ParkedCount => parked.Count;
    /// <summary>How many of the joins were of a coin that was still parked.</summary>
    public int ReturnedCount { get; private set; }


    public CoinParticipation(CryptoScanner.Core.Model.CryptoExchange exchange, IEnumerable<CryptoSymbol> symbols)
    {
        this.exchange = exchange;

        // BTC of every quote coin: entry filters, market move, market state, market exit
        foreach (string quote in symbols.Where(s => s.QuoteData != null).Select(s => s.QuoteData!.Name).Distinct())
            AddAlways("BTC" + quote);
        // The coins the pause rules watch, resolved as TradingRules does
        AddAlways(ExchangeBase.ExchangeOptions.PauseSymbol);
        foreach (var rule in GlobalData.Settings.Trading.PauseTradingRules)
            AddAlways(rule.Symbol);
    }


    private void AddAlways(string? pair)
    {
        if (!string.IsNullOrEmpty(pair) && exchange.TryGetSymbolByPair(pair, out CryptoSymbol? symbol) && symbol != null)
            always.Add(symbol);
    }


    public bool IsActive(CryptoSymbol symbol) => active.Contains(symbol);

    /// <summary>The names of the coins that take part, for the stored state of the run.</summary>
    public List<string> ActiveNames() => [.. active.Select(s => s.Name).Order(StringComparer.Ordinal)];


    /// <summary>
    /// Needed whatever its volume is: another coin reads it, there is a position on it, or its base coin
    /// is in the balances and the capital line needs its price.
    /// </summary>
    private bool IsNeeded(CryptoSymbol symbol)
        => always.Contains(symbol) || symbol.IsTrading()
            || (exchange.Data.AssetList.TryGetValue(symbol.Base, out CryptoAsset? asset) && asset.Total != 0);


    public bool ShouldJoin(CryptoSymbol symbol) => symbol.EnoughVolume() || IsNeeded(symbol);


    public bool ShouldLeave(CryptoSymbol symbol)
        => symbol.QuoteData != null && symbol.QuoteData.MinimalVolume > 0
            && symbol.Volume <= CryptoSymbol.VolumeThresholdLeaveFactor * symbol.QuoteData.MinimalVolume
            && !symbol.EnoughVolume() && !IsNeeded(symbol);


    /// <summary>
    /// Whether a coin takes part at the start of the replay. A run that goes on takes the coins of its
    /// stored state: between the two limits the volume alone does not say it. A state from before that was
    /// stored had every coin in memory, so there a coin only drops out below the lower limit.
    /// </summary>
    public bool TakesPartAtStart(CryptoSymbol symbol, bool goesOn, HashSet<string>? stored, HashSet<string> positionSymbols)
    {
        if (ShouldJoin(symbol) || positionSymbols.Contains(symbol.Name))
            return true;
        if (!goesOn)
            return false;
        return stored != null ? stored.Contains(symbol.Name) : !ShouldLeave(symbol);
    }


    public void AddAtStart(CryptoSymbol symbol) => active.Add(symbol);


    public void Join(CryptoSymbol symbol)
    {
        if (active.Add(symbol))
            JoinedCount++;
        if (parked.RemoveAll(p => ReferenceEquals(p.Symbol, symbol)) > 0)
            ReturnedCount++;
    }


    /// <summary>When a parked coin left; null for a coin that is not parked.</summary>
    public CandleTime? ParkedSince(CryptoSymbol symbol)
    {
        foreach (var (parkedSymbol, leftAt) in parked)
        {
            if (ReferenceEquals(parkedSymbol, symbol))
                return leftAt;
        }
        return null;
    }


    /// <summary>The parked coins with the moment they left, in their order, for the stored state of the run.</summary>
    public List<KeyValuePair<string, uint>> ParkedNames() => [.. parked.Select(p => KeyValuePair.Create(p.Symbol.Name, p.LeftAt.Minutes))];


    /// <summary>A coin that was parked in the stored state of a run that goes on. In the order of that state.</summary>
    public void ParkAtStart(CryptoSymbol symbol, CandleTime leftAt) => parked.Add((symbol, leftAt));


    //public void Leave(CryptoSymbol symbol)
    //{
    //    if (!active.Remove(symbol))
    //        return;
    //    LeftCount++;
    //    Release(symbol);
    //}
    /// <summary>
    /// The coin leaves at <paramref name="leftAt"/> and is parked. Its ZigZags must have been fed up to that
    /// moment. Returns the coin that had to go for it, which has let go of everything, or null.
    /// </summary>
    public CryptoSymbol? Leave(CryptoSymbol symbol, CandleTime leftAt)
    {
        if (!active.Remove(symbol))
            return null;
        LeftCount++;
        Park(symbol);
        parked.Add((symbol, leftAt));
        if (parked.Count <= MaxParkedCoins)
            return null;

        CryptoSymbol oldest = parked[0].Symbol;
        parked.RemoveAt(0);
        Release(oldest);
        return oldest;
    }


    /// <summary>
    /// What a coin lets go of when it is parked: the indicators, which are built again after any gap, and
    /// what is derived over all intervals. The candles, the trend with its ZigZags and the zones stay.
    /// </summary>
    internal static void Park(CryptoSymbol symbol)
    {
        foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
            ReleaseIndicators(symbolInterval);
        symbol.Data.ResetTrendData();
        symbol.Data.ZoneCandleWindows.Clear();
        symbol.Data.LastCandleSkipped = true;
    }


    /// <summary>
    /// Whether a coin that left at <paramref name="leftAt"/> missed more candles of an interval than are kept
    /// in memory. Then its trend cannot go on (the candles in between are pruned at a chunk boundary) and the
    /// interval is built from the warmup depth, as for a coin that was not parked.
    /// </summary>
    public static bool MissedTooMuch(CryptoInterval interval, CandleTime leftAt, CandleTime closeTime)
        => leftAt.AlignToIntervalMinutes(interval.Duration).Minutes + (uint)IndicatorWarmup.WarmupDepth(interval) * interval.Duration < closeTime.Minutes;


    /// <summary>
    /// Let go of everything a coin holds that its candles can build again: the candles themselves (but the
    /// 1h ones), the indicators and the trend with its ZigZags. What they cannot give back stays: the zones
    /// with their cursors (ZoneCatchUp brings them up to date), the waiting signals, the cooldown dates and
    /// the structure events a strategy already fired on.
    /// </summary>
    public static void Release(CryptoSymbol symbol)
    {
        foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
        {
            if (symbolInterval.IntervalPeriod != KeptInterval)
            {
                symbolInterval.CandleList.Clear();
                symbolInterval.SynthesizedFrom = null;
            }

            ReleaseIndicators(symbolInterval);
            ReleaseTrend(symbolInterval);
        }
        symbol.Data.ResetTrendData();
        symbol.Data.ZoneCandleWindows.Clear();
        symbol.Data.LastCandleSkipped = true;
    }


    private static void ReleaseIndicators(CryptoSymbolInterval symbolInterval)
    {
        symbolInterval.IndicatorHub = null;
        symbolInterval.IndicatorHubLastAdded = null;
        symbolInterval.IndicatorHubAddCount = 0;
        symbolInterval.Data.Clear();
    }


    /// <summary>
    /// The trend of one interval with its ZigZags, but not the structure events a strategy already fired on
    /// and not the cursor of the zones.
    /// </summary>
    internal static void ReleaseTrend(CryptoSymbolInterval symbolInterval)
    {
        CryptoTrendData[] slots = [symbolInterval.TrendPrimary, symbolInterval.TrendSecondary, symbolInterval.TrendBosPrimary, symbolInterval.TrendBosSecondary];
        List<KeyValuePair<string, CandleTime>>[] fired = [.. slots.Select(s => s.LastFiredStructureEventTimes.ToList())];
        symbolInterval.ResetTrendData();
        for (int i = 0; i < slots.Length; i++)
        {
            foreach (var (strategy, time) in fired[i])
                slots[i].LastFiredStructureEventTimes[strategy] = time;
        }

        // The verdicts on pivots that are gone. Not the cursor: that says which candles were missed
        symbolInterval.Dlz.CommittedPivotMarker = null;
        symbolInterval.Dlz.CommittedZones = [];
        symbolInterval.Dlz.Reset();
    }
}
