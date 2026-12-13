using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using System.Collections.Concurrent;

namespace CryptoScanner.Core.Barometer;

/// <summary>
/// How far the whole market of a quote moved between two moments: the average % change of every
/// coin from the last whole hour before the first moment to the last whole hour before the second.
/// Used by the market exit (close a position when the market turned against it since the entry).
/// <para>
/// Measured on Session2 (14-10-2026, study market-regime): positions during which the market moved
/// 3% against them lost money in every strategy (dbr long -8.778 over 876 positions, failedbreakout
/// long -14.114, candlepattern long -12.403), while all the other positions earned.
/// </para>
/// <para>
/// Whole hours, with the same "previous minute" convention as <see cref="MarketState"/>: the 1h
/// candle that closes at T is not reliably there for every coin yet. Same coin selection as the
/// barometer. The results are cached per quote for the current hour, so every open position that
/// asks within that hour shares the work.
/// </para>
/// <para>
/// The 1h closes of an entry hour are remembered from the first time a position asks for it
/// (07-12-2026), so the move can still be measured after the candle lists have dropped that hour.
/// While the candles are there the outcome is the same as reading them directly.
/// </para>
/// </summary>
public static class MarketMove
{
    /// <summary>Fewer coins than this and there is no market move, the same floor the barometer uses.</summary>
    public const int MinimumSymbols = 5;

    /// <summary>
    /// How long a remembered entry hour is kept after the last position asked for it. Every open
    /// position asks once per whole hour, so an entry hour nobody asked for during this long belongs
    /// to positions that are gone.
    /// </summary>
    private const uint RememberedHourGraceMinutes = 24 * 60;

    /// <summary>
    /// The 1h closes of one entry hour, kept from the first time a position asked for it. The candle
    /// lists only keep a limited depth (the emulator about 270 hours, pruned per chunk; the live
    /// scanner 500): without this, a position open longer than that lost its market exit, because
    /// fewer than <see cref="MinimumSymbols"/> coins still had the entry hour (run 2592, RAVEUSDT,
    /// open from 02-03 to 09-04-2026, did not leave on the -3.3% of 02-04 04:00).
    /// </summary>
    private sealed class RememberedHour
    {
        public readonly Dictionary<string, double> Closes = [];
        public CandleTime LastUsed;
    }

    private sealed class QuoteCache
    {
        public readonly object Gate = new();
        public CandleTime NowHourOpen = CandleTime.MinValue;
        public Dictionary<CandleTime, double?> SinceHour = [];
        public Dictionary<CandleTime, RememberedHour> EntryHours = [];
        public Dictionary<CandleTime, RememberedHour> BtcEntryHours = [];
    }


    /// <summary>
    /// The 1h close of <paramref name="symbol"/> at <paramref name="hour"/>: from the candle list while
    /// it is there (and then remembered), otherwise the remembered close.
    /// </summary>
    private static bool TryGetEntryClose(CryptoCandleList candles, CryptoSymbol symbol, CandleTime hour,
        RememberedHour remembered, out double close)
    {
        if (candles.TryGetValue(hour, out CryptoCandle candle) && candle.Close > 0)
        {
            close = (double)candle.Close;
            remembered.Closes[symbol.Name] = close;
            return true;
        }
        return remembered.Closes.TryGetValue(symbol.Name, out close);
    }


    /// <summary>The remembered entry hour, created on first use, marked as used at <paramref name="nowHour"/>.</summary>
    private static RememberedHour Remember(Dictionary<CandleTime, RememberedHour> hours, CandleTime fromHour, CandleTime nowHour)
    {
        if (!hours.TryGetValue(fromHour, out RememberedHour? remembered))
        {
            remembered = new RememberedHour();
            hours[fromHour] = remembered;
        }
        remembered.LastUsed = nowHour;
        return remembered;
    }


    /// <summary>Forget the entry hours no position asked for during <see cref="RememberedHourGraceMinutes"/>.</summary>
    private static void ForgetUnused(Dictionary<CandleTime, RememberedHour> hours, CandleTime nowHour)
    {
        if (nowHour.Minutes <= RememberedHourGraceMinutes)
            return;
        CandleTime limit = new(nowHour.Minutes - RememberedHourGraceMinutes);
        List<CandleTime> stale = [];
        foreach (var pair in hours)
        {
            if (pair.Value.LastUsed < limit)
                stale.Add(pair.Key);
        }
        foreach (CandleTime key in stale)
            hours.Remove(key);
    }

    private static readonly ConcurrentDictionary<string, QuoteCache> Caches = new();


    /// <summary>
    /// Forget every cached value. The emulator calls this at the start of each run: two runs can
    /// replay the same hours with a different set of coins.
    /// </summary>
    public static void Reset() => Caches.Clear();


    /// <summary>One remembered entry hour, for the stored state of an emulator run. Times in minutes.</summary>
    public sealed class RememberedHourState
    {
        public uint Hour { get; set; }
        public uint LastUsed { get; set; }
        public Dictionary<string, double> Closes { get; set; } = [];
    }


    /// <summary>The remembered entry hours of one quote, for the stored state of an emulator run.</summary>
    public sealed class QuoteState
    {
        public string Quote { get; set; } = "";
        public List<RememberedHourState> EntryHours { get; set; } = [];
        public List<RememberedHourState> BtcEntryHours { get; set; } = [];
    }


    /// <summary>
    /// The remembered entry hours of every quote. A run that is extended gets them back
    /// (<see cref="RestoreState"/>): the candle lists of the warmup do not reach back to the entry hour
    /// of a position that has been open for longer than about eleven days, and without them that
    /// position has no market exit any more (12-12-2026). The cache per hour is left out: it is
    /// measured again from the candles and these closes.
    /// </summary>
    public static List<QuoteState> CaptureState()
    {
        List<QuoteState> result = [];
        foreach (var (quote, cache) in Caches.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            lock (cache.Gate)
            {
                QuoteState state = new()
                {
                    Quote = quote,
                    EntryHours = Hours(cache.EntryHours),
                    BtcEntryHours = Hours(cache.BtcEntryHours),
                };
                if (state.EntryHours.Count > 0 || state.BtcEntryHours.Count > 0)
                    result.Add(state);
            }
        }
        return result;

        static List<RememberedHourState> Hours(Dictionary<CandleTime, RememberedHour> hours) => hours
            .OrderBy(kv => kv.Key)
            .Select(kv => new RememberedHourState
            {
                Hour = kv.Key.Minutes,
                LastUsed = kv.Value.LastUsed.Minutes,
                Closes = new Dictionary<string, double>(kv.Value.Closes),
            })
            .ToList();
    }


    /// <summary>Put the remembered entry hours of <see cref="CaptureState"/> back, after <see cref="Reset"/>.</summary>
    public static void RestoreState(IEnumerable<QuoteState> states)
    {
        foreach (QuoteState state in states)
        {
            QuoteCache cache = Caches.GetOrAdd(state.Quote, _ => new QuoteCache());
            lock (cache.Gate)
            {
                Fill(cache.EntryHours, state.EntryHours);
                Fill(cache.BtcEntryHours, state.BtcEntryHours);
            }
        }

        static void Fill(Dictionary<CandleTime, RememberedHour> hours, List<RememberedHourState> items)
        {
            foreach (RememberedHourState item in items)
            {
                RememberedHour remembered = new() { LastUsed = new CandleTime(item.LastUsed) };
                foreach (var (symbol, close) in item.Closes)
                    remembered.Closes[symbol] = close;
                hours[new CandleTime(item.Hour)] = remembered;
            }
        }
    }


    /// <summary>The open time of the last whole hour that had closed at the minute before <paramref name="moment"/>.</summary>
    public static CandleTime LastHourOpen(CandleTime moment) => (moment - 1u).AlignToIntervalMinutes(60) - 60u;


    /// <summary>
    /// The average % change of the coins of the quote from <paramref name="fromMoment"/> to
    /// <paramref name="toMoment"/>, both taken as the last whole hour before them. Zero when both
    /// fall in the same hour; null when fewer than <see cref="MinimumSymbols"/> coins have both hours.
    /// </summary>
    public static double? Since(CryptoQuoteData quoteData, CandleTime fromMoment, CandleTime toMoment)
    {
        CandleTime fromHour = LastHourOpen(fromMoment);
        CandleTime nowHour = LastHourOpen(toMoment);
        if (fromHour >= nowHour)
            return 0;

        QuoteCache cache = Caches.GetOrAdd(quoteData.Name, _ => new QuoteCache());
        lock (cache.Gate)
        {
            if (cache.NowHourOpen != nowHour)
            {
                cache.NowHourOpen = nowHour;
                cache.SinceHour.Clear();
                ForgetUnused(cache.EntryHours, nowHour);
                ForgetUnused(cache.BtcEntryHours, nowHour);
            }
            RememberedHour remembered = Remember(cache.EntryHours, fromHour, nowHour);
            if (cache.SinceHour.TryGetValue(fromHour, out double? cached))
                return cached;

            double sum = 0;
            int count = 0;
            List<CryptoSymbol> symbolList = quoteData.SymbolList;
            for (int i = 0; i < symbolList.Count; i++)
            {
                CryptoSymbol symbol = symbolList[i];
                if (symbol.QuoteData == null || !symbol.QuoteData.FetchCandles || symbol.IsBarometerSymbol() || !symbol.EnoughVolume())
                    continue;

                CryptoCandleList candles = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1h).CandleList;
                //if (candles.TryGetValue(fromHour, out CryptoCandle from) && from.Close > 0
                //    && candles.TryGetValue(nowHour, out CryptoCandle now))
                //{
                //    sum += ((double)now.Close / (double)from.Close - 1.0) * 100.0;
                //    count++;
                //}
                if (TryGetEntryClose(candles, symbol, fromHour, remembered, out double fromClose)
                    && candles.TryGetValue(nowHour, out CryptoCandle now))
                {
                    sum += ((double)now.Close / fromClose - 1.0) * 100.0;
                    count++;
                }
            }

            double? value = count >= MinimumSymbols ? sum / count : null;
            cache.SinceHour[fromHour] = value;
            return value;
        }
    }


    /// <summary>
    /// The % change of BTC of the quote between the same two whole hours as <see cref="Since"/>, for
    /// the market exit that watches BTC instead of all coins. Null when BTC or its candles are missing.
    /// </summary>
    public static double? BtcSince(CryptoQuoteData quoteData, CandleTime fromMoment, CandleTime toMoment)
    {
        CandleTime fromHour = LastHourOpen(fromMoment);
        CandleTime nowHour = LastHourOpen(toMoment);
        if (fromHour >= nowHour)
            return 0;
        var exchange = GlobalData.ActiveExchange;
        if (exchange == null || !exchange.TryGetSymbolByPair("BTC" + quoteData.Name, out CryptoSymbol? btc))
            return null;
        CryptoCandleList candles = btc.GetSymbolInterval(CryptoIntervalPeriod.interval1h).CandleList;
        //if (candles.TryGetValue(fromHour, out CryptoCandle from) && from.Close > 0 && candles.TryGetValue(nowHour, out CryptoCandle now))
        //    return ((double)now.Close / (double)from.Close - 1.0) * 100.0;
        //return null;
        QuoteCache cache = Caches.GetOrAdd(quoteData.Name, _ => new QuoteCache());
        lock (cache.Gate)
        {
            // The same hour change as in Since: with the BTC exit Since is never asked
            if (cache.NowHourOpen != nowHour)
            {
                cache.NowHourOpen = nowHour;
                cache.SinceHour.Clear();
                ForgetUnused(cache.EntryHours, nowHour);
                ForgetUnused(cache.BtcEntryHours, nowHour);
            }
            RememberedHour remembered = Remember(cache.BtcEntryHours, fromHour, nowHour);
            if (TryGetEntryClose(candles, btc, fromHour, remembered, out double fromClose) && candles.TryGetValue(nowHour, out CryptoCandle now))
                return ((double)now.Close / fromClose - 1.0) * 100.0;
            return null;
        }
    }


    /// <summary>
    /// The market move seen from one side: positive when the market went the way of the position,
    /// negative when it went against it.
    /// </summary>
    public static double ForSide(double marketMove, CryptoTradeSide side)
        => side == CryptoTradeSide.Long ? marketMove : -marketMove;
}
