using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

using Kraken.Net.Clients;
using Kraken.Net.Enums;

namespace CryptoScanner.Core.Exchange.Kraken.Perpetual;

/// <summary>
/// Fetch klines/candles from the exchange
/// </summary>
public class Candle(ExchangeBase api) : CandleBase(api), ICandle
{
    /// <summary>
    /// Measured on 31-12-2026: "from" plus "count" gives the first candles at or after "from", and the 1m
    /// candles go back to the start of the contract (USDCUSD 11-03-2023). A stretch without trades has no
    /// candles at all (CATIUSD 02-01-2026 17:39 up to 04-01-2026 06:49 UTC, 2229 minutes), so the page for it
    /// only holds candles after it, and the hole stayed open every night.
    /// </summary>
    public override bool PageStartsAtWindow => true;


    public async Task<(bool, int, CandleTime)> GetCandlesForInterval(IDisposable clientBase,
        CryptoSymbol symbol, CryptoInterval interval, CandleTime fetchFrom)
    {
        // Remarks:
        // The maximum is 1000 candles per GetKlinesAsync call.
        // The results can be from new to old (wrong order).
        // The results can contain in progress candles.

        // Weird piece of code, unable todo: (!clientBase is BinanceRestClient client1)
        KrakenRestClient client;
        if (clientBase is KrakenRestClient client1)
            client = client1;
        else
            throw new Exception("Expected KrakenRestClient");
        var api = client.FuturesApi;

        var symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);

        FuturesKlineInterval? exchangeInterval = Interval.GetExchangeInterval(interval.IntervalPeriod);
        if (exchangeInterval == null)
            throw new Exception($"Not supported interval");

        LimitRate.WaitForFairWeight(1);
        string prefix = $"{ExchangeBase.ExchangeOptions.ExchangeName} {symbol.Name} {interval!.Name}";

        int limit = Api.ExchangeOptions.CandleLimit;
        CandleTime maxTime = fetchFrom + (limit - 1) * interval.Duration;

        // The "count" parameter returns the FIRST limit candles from startTime (ascending), so it
        // combines with the paging on fetchFrom instead of cutting the newest candles off.
        int attempt = 0;
    Again:
        var result = await api.ExchangeData.GetKlinesAsync(TickType.Trade, symbol.ExchangeName,
            (FuturesKlineInterval)exchangeInterval, fetchFrom.ToDateTime(), limit: limit);
        if (!result.Success)
        {
            if (await RetryAfterRateLimitAsync(result.Error, prefix, ++attempt))
                goto Again;
            GlobalData.AddErrorToLogTab($"{prefix} error getting klines {result.Error}");
            return (false, 0, fetchFrom);
        }


        // Might have problems with no internet etc.
        if (result.Data == null)
        {
            GlobalData.AddTextToLogTab($"{prefix} fetch from {fetchFrom.ToDateTime()} no candles received");
            return (false, 0, fetchFrom);
        }


        CandleTime fetchedUpTo = CandleTime.MinValue;
        await symbol.Data.CandleLock.WaitAsync();
        try
        {
            foreach (var kline in result.Data.Klines)
            {
                if (CheckFutureCandleReceived(kline.Timestamp, symbol, interval, kline.ClosePrice))
                    continue;

                // Kraken's trade-based klines endpoint can answer a window with no trades in it by
                // skipping ahead to whatever candles it does have, far outside the window that was
                // asked for - measured on CATIUSD.PERP 02-01-2026: three requests with an increasing
                // fetchFrom all came back with the same 1000 candles ending 05-01-2026 00:29, none of
                // them inside the window asked for. A candle outside our own [fetchFrom, maxTime] is
                // not an answer to this request; it gets fetched again once the loop reaches it.
                CandleTime klineTime = CandleTime.AlignFromDateTime(kline.Timestamp, interval.Duration);
                if (klineTime < fetchFrom || klineTime > maxTime)
                    continue;

                // Kraken reports the volume of a candle in BASE units, while the scanner stores the
                // QUOTE volume everywhere else (Binance QuoteVolume, Okx VolumeCurrencyQuote, and
                // the kline ticker of this exchange which sums price x quantity per trade). Convert
                // it with the average of high and low, the same approximation HyperLiquid Perpetual
                // uses - without this the history is in a different unit than the live candles.
                CryptoCandle candle = CandleTools.CreateCandle(symbol, interval, kline.Timestamp,
                    kline.OpenPrice, kline.HighPrice, kline.LowPrice, kline.ClosePrice,
                    kline.Volume * 0.5m * (kline.HighPrice + kline.LowPrice));

                // remember the newest candle
                if (candle.OpenTime > fetchedUpTo)
                    fetchedUpTo = candle.OpenTime;
                //GlobalData.AddTextToLogTab("Debug: Fetched candle " + symbol.Name + " " + interval.Name + " " + candle.DateLocal);
            }

            // For the next session
            if (fetchedUpTo > CandleTime.MinValue)
            {
                fetchedUpTo += interval.Duration;
            }
            else
            {
                // New coins dont have History, we appearently asking for a period with no activity, skip that period
                CandleTime currentTime = CandleTime.AlignFromDateTime(DateTimeOffset.UtcNow.UtcDateTime, 1);
                if (maxTime > currentTime)
                    fetchedUpTo = currentTime;
                else
                    fetchedUpTo = maxTime;
            }
        }
        finally
        {
            symbol.Data.CandleLock.Release();
        }


        int count = result.Data.Klines.Count();
        CryptoSymbolInterval symbolPeriod = symbol.GetSymbolInterval(interval.IntervalPeriod);
        CryptoCandleList candles = symbolPeriod.CandleList;
        string s = $"{symbol.Exchange.Name} {symbol.Name} {interval.Name} fetch from {fetchFrom.ToLocalTime()} .. {fetchedUpTo.ToLocalTime()}";
        GlobalData.AddTextToLogTab($"{s} received: {count} total: {candles.Count}");
        return (true, count, fetchedUpTo);
    }

}
