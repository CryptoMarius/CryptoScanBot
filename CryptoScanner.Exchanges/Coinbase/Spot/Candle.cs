using Coinbase.Net.Clients;
using Coinbase.Net.Enums;

using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Exchange.Coinbase.Spot;

/// <summary>
/// Fetch klines/candles from the exchange
/// </summary>
public class Candle(ExchangeBase api) : CandleBase(api), ICandle
{
    public async Task<(bool, int, CandleTime)> GetCandlesForInterval(IDisposable clientBase,
        CryptoSymbol symbol, CryptoInterval interval, CandleTime fetchFrom)
    {
        // Remarks:
        // The maximum is 1000 candles per GetKlinesAsync call.
        // The results can be from new to old (wrong order).
        // The results can contain in progress candles.

        // Weird piece of code, unable todo: (!clientBase is BinanceRestClient client1)
        CoinbaseRestClient client;
        if (clientBase is CoinbaseRestClient client1)
            client = client1;
        else
            throw new Exception("Expected CoinbaseRestClient");
        var api = client.AdvancedTradeApi;

        var symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);

        KlineInterval? exchangeInterval = Interval.GetExchangeInterval(interval.IntervalPeriod);
        if (exchangeInterval == null)
            throw new Exception($"Not supported interval");

        LimitRate.WaitForFairWeight(1);
        string prefix = $"{ExchangeBase.ExchangeOptions.ExchangeName} {symbol.Name} {interval!.Name}";

        CandleTime maxTime = fetchFrom + (Api.ExchangeOptions.CandleLimit - 1) * interval.Duration;

        // Should the exchange refuse a request anyway ("Server rate limit exceeded"), then waiting out
        // the window and asking again is the only sensible answer. Both LimitRate and the rate limiter
        // of the package stay under the stated 10 per second, but a cold start fires the fetch threads
        // of a hundred symbols at once and their windows do not line up with the ones Coinbase counts.
        // Giving up returns the same fetchFrom to the caller, which stops the loop over this symbol and
        // interval and leaves a hole in the history until the next refresh cycle. Bounded on purpose:
        // an address that stays blocked must not keep a fetch thread here forever.
        int attempt = 0;
        List<CoinbaseKline> klines;
    Again:
        var result = await api.ExchangeData.GetKlinesAsync(symbol.ExchangeName, (KlineInterval)exchangeInterval,
            startTime: fetchFrom.ToDateTime(), endTime: maxTime.ToDateTime(), limit: Api.ExchangeOptions.CandleLimit);
        //if (!result.Success)
        //{
        //    if (await RetryAfterRateLimitAsync(result.Error, prefix, ++attempt))
        //        goto Again;
        //    GlobalData.AddErrorToLogTab($"{prefix} error getting klines {result.Error}");
        //    return (false, 0, fetchFrom);
        //}
        if (!result.Success)
        {
            if (await RetryAfterRateLimitAsync(result.Error, prefix, ++attempt))
                goto Again;

            // Since 04-12-2026: an answer the package cannot read (empty prices on a candle without a
            // trade, see CoinbaseCandleClient) is read again without the package
            if (result.Error?.ToString().Contains("Deserializ", StringComparison.OrdinalIgnoreCase) != true)
            {
                GlobalData.AddErrorToLogTab($"{prefix} error getting klines {result.Error}");
                return (false, 0, fetchFrom);
            }
            LimitRate.WaitForFairWeight(1);
            var raw = await CoinbaseCandleClient.GetCandlesAsync(symbol.ExchangeName, (KlineInterval)exchangeInterval,
                fetchFrom.ToDateTime(), maxTime.ToDateTime(), Api.ExchangeOptions.CandleLimit);
            if (!raw.Success)
            {
                GlobalData.AddErrorToLogTab($"{prefix} error getting klines {result.Error}, read without the package: {raw.Error}");
                return (false, 0, fetchFrom);
            }
            klines = raw.Klines;
        }
        else
        {
            // Might have problems with no internet etc.
            if (result.Data == null)
            {
                GlobalData.AddTextToLogTab($"{prefix} fetch from {fetchFrom.ToDateTime()} no candles received");
                return (false, 0, fetchFrom);
            }
            klines = [.. result.Data.Select(k => new CoinbaseKline(k.OpenTime, k.OpenPrice, k.HighPrice, k.LowPrice, k.ClosePrice, k.Volume))];
        }


        //// Might have problems with no internet etc.
        //if (result.Data == null)
        //{
        //    GlobalData.AddTextToLogTab($"{prefix} fetch from {fetchFrom.ToDateTime()} no candles received");
        //    return (false, 0, fetchFrom);
        //}


        CandleTime fetchedUpTo = CandleTime.MinValue;
        await symbol.Data.CandleLock.WaitAsync();
        try
        {
            //foreach (var kline in result.Data)
            foreach (var kline in klines)
            {
                if (CheckFutureCandleReceived(kline.OpenTime, symbol, interval, kline.ClosePrice))
                    continue;

                // The quote volume, the unit of every other exchange and of the live stream (price x size,
                // SubscriptionKLineTicker). Coinbase's candle only carries the base volume; until 02-12-2026
                // that went in as it was, so the candles fetched here and the candles of the stream had a
                // different unit in the same series, and the volume filters compared base with a quote amount.
                // Estimated with the middle of the candle, as Bitvavo and HyperLiquid do.
                CryptoCandle candle = CandleTools.CreateCandle(symbol, interval, kline.OpenTime,
                    kline.OpenPrice, kline.HighPrice, kline.LowPrice, kline.ClosePrice,
                    kline.Volume * 0.5m * (kline.HighPrice + kline.LowPrice));
                //CryptoCandle candle = CandleTools.CreateCandle(symbol, interval, kline.OpenTime,
                //    kline.OpenPrice, kline.HighPrice, kline.LowPrice, kline.ClosePrice, kline.Volume);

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


        //int count = result.Data.Count();
        int count = klines.Count;
        CryptoSymbolInterval symbolPeriod = symbol.GetSymbolInterval(interval.IntervalPeriod);
        CryptoCandleList candles = symbolPeriod.CandleList;
        string s = $"{symbol.Exchange.Name} {symbol.Name} {interval.Name} fetch from {fetchFrom.ToLocalTime()} .. {fetchedUpTo.ToLocalTime()}";
        GlobalData.AddTextToLogTab($"{s} received: {count} total: {candles.Count}");
        return (true, count, fetchedUpTo);
    }

}
