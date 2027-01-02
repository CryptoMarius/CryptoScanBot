using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using Mexc.Net.Clients;
using Mexc.Net.Enums;

namespace CryptoScanner.Core.Exchange.Mexc.Perpetual;

/// <summary>
/// Fetch klines/candles from the exchange
/// </summary>
public class Candle(ExchangeBase api) : CandleBase(api), ICandle
{
    /// <summary>
    /// The 1 minute history ends about 30 days back: on 29-11-2026 BTC_USDT Min1 returned candles for
    /// 30-10 00:00 and nothing for 29-10 12:00, with success and without an error. 29 days for margin.
    /// The other intervals reach much further (Min5 had 01-05-2026 on that day) and are left open.
    /// <para>
    /// Since 01-01-2027 also 5m and 15m: those end about 361 days back (measured 01-01-2027: the oldest
    /// candle was of 05-01-2026). 30m and higher reach back for years.
    /// </para>
    /// </summary>
    public override CandleTime? OldestAvailable(CryptoInterval interval)
    {
        //if (interval.IntervalPeriod != CryptoIntervalPeriod.interval1m)
        //    return null;
        CandleTime now = CandleTime.AlignFromDateTime(DateTimeOffset.UtcNow.UtcDateTime, 1);
        if (interval.Duration >= 5 && interval.Duration <= 15)
            return now - 360u * 24 * 60;
        if (interval.IntervalPeriod != CryptoIntervalPeriod.interval1m)
            return null;
        return now - 29u * 24 * 60;
    }


    public async Task<(bool, int, CandleTime)> GetCandlesForInterval(IDisposable clientBase,
        CryptoSymbol symbol, CryptoInterval interval, CandleTime fetchFrom)
    {
        // Remarks:
        // The maximum is 2000 candles per GetKlinesAsync call. The endpoint has no limit parameter of
        // its own, it simply cuts off a larger window - hence CandleLimit=2000.
        // The results can contain in progress candles.
        // The 1 minute history reaches about 30 to 90 days back, older windows return nothing at all.

        MexcRestClient client;
        if (clientBase is MexcRestClient client1)
            client = client1;
        else
            throw new Exception("Expected MexcRestClient");
        var api = client.FuturesApi;

        FuturesKlineInterval? exchangeInterval = Interval.GetExchangeInterval(interval.IntervalPeriod)
            ?? throw new Exception($"Not supported interval");
        LimitRate.WaitForFairWeight(1);
        string prefix = $"{ExchangeBase.ExchangeOptions.ExchangeName} {symbol.Name} {interval!.Name}";

        CandleTime maxTime = fetchFrom + (Api.ExchangeOptions.CandleLimit - 1) * interval.Duration;

        int attempt = 0;
    Again:
        var result = await api.ExchangeData.GetKlinesAsync(symbol.ExchangeName, (FuturesKlineInterval)exchangeInterval,
            startTime: fetchFrom.ToDateTime(), endTime: maxTime.ToDateTime());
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
#if DEBUG
            SaveCandleInfo(result, $"candles {symbol.Base}-{symbol.Quote} {interval.Name} no data.json");
#endif
            return (false, 0, fetchFrom);
        }


        CandleTime fetchedUpTo = CandleTime.MinValue;
        await symbol.Data.CandleLock.WaitAsync();
        try
        {
            foreach (var kline in result.Data)
            {
                if (CheckFutureCandleReceived(kline.OpenTime, symbol, interval, kline.ClosePrice))
                    continue;

                // QuoteVolume ("amount") is the turnover the exchange reports for the candle. Volume
                // ("vol") counts CONTRACTS, so multiplying that by a price would be a factor contract
                // size off - and it would not match the stream, which carries a quote volume as well.
                CryptoCandle candle = CandleTools.CreateCandle(symbol, interval, kline.OpenTime,
                    kline.OpenPrice, kline.HighPrice, kline.LowPrice, kline.ClosePrice,
                    kline.QuoteVolume);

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


        int count = result.Data.Count();
        CryptoSymbolInterval symbolPeriod = symbol.GetSymbolInterval(interval.IntervalPeriod);
        CryptoCandleList candles = symbolPeriod.CandleList;
        string s = $"{symbol.Exchange.Name} {symbol.Name} {interval.Name} fetch from {fetchFrom.ToLocalTime()} .. {fetchedUpTo.ToLocalTime()}";
        GlobalData.AddTextToLogTab($"{s} received: {count} total: {candles.Count}");
        return (true, count, fetchedUpTo);
    }

}
