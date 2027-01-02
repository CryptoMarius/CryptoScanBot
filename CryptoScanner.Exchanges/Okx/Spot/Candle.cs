using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

using OKX.Net.Clients;
using OKX.Net.Enums;

namespace CryptoScanner.Core.Exchange.Okx.Spot;

/// <summary>
/// Fetch klines/candles from the exchange
/// </summary>
public class Candle(ExchangeBase api) : CandleBase(api), ICandle
{
    protected override async Task<CandleTime?> FirstWeekWithCandlesAsync(CryptoSymbol symbol, CandleTime from)
    {
        using OKXRestClient client = (OKXRestClient)symbol.Exchange.GetApiInstance().GetClient();
        LimitRate.WaitForFairWeight(1);
        return await OkxHistory.FirstWeekAsync(client, symbol.ExchangeName, from, Api.ExchangeOptions.CandleLimit,
            $"{ExchangeBase.ExchangeOptions.ExchangeName} {symbol.Name} 1w");
    }


    public async Task<(bool, int, CandleTime)> GetCandlesForInterval(IDisposable clientBase,
        CryptoSymbol symbol, CryptoInterval interval, CandleTime fetchFrom)
    {
        // Remarks:
        // The maximum is 1000 candles per GetKlinesAsync call.
        // The results can be from new to old (wrong order).
        // The results can contain in progress candles.

        // Weird piece of code, unable todo: (!clientBase is BinanceRestClient client1)
        OKXRestClient client;
        if (clientBase is OKXRestClient client1)
            client = client1;
        else
            throw new Exception("Expected OKXRestClient");
        var api = client.UnifiedApi;

        KlineInterval? exchangeInterval = Interval.GetExchangeInterval(interval.IntervalPeriod)
            ?? throw new Exception($"Not supported interval");
        LimitRate.WaitForFairWeight(1);
        string prefix = $"{ExchangeBase.ExchangeOptions.ExchangeName} {symbol.Name} {interval!.Name}";

        CandleTime maxTime = fetchFrom + (Api.ExchangeOptions.CandleLimit - 1) * interval.Duration;

        // Okx serves only its newest 1440 candles through /market/candles (GetKlinesAsync); anything older
        // comes back as an empty list without an error. The older part is in /market/history-candles
        // (GetKlineHistoryAsync). Until 02-12-2026 only the first was asked, so every fetch that reached
        // back more than a day got nothing: BTC-USDT stood flat on 77675.5 from 02-09 up to 31-10-2026 in
        // the emulator database, after the scanners had been down and the history could not be caught up.
        bool history = OkxHistory.IsOlderThanRecent(fetchFrom, interval);
        // Okx takes both ends of the window as exclusive (before/after): asked from 19:35 up to 00:34 it
        // returns 19:36 up to 00:33, 298 of 300 (measured 02-12-2026 on BTC-USDT, both endpoints). Every page
        // lost its first and its last minute that way, a hole of two minutes every 300 in a longer fetch.
        // One millisecond outside both ends brings the whole window.
        DateTime windowStart = fetchFrom.ToDateTime().AddMilliseconds(-1);
        DateTime windowEnd = maxTime.ToDateTime().AddMilliseconds(1);
        int attempt = 0;
    Again:
        var result = history
            ? await api.ExchangeData.GetKlineHistoryAsync(symbol.ExchangeName, (KlineInterval)exchangeInterval,
                startTime: windowStart, endTime: windowEnd, limit: Api.ExchangeOptions.CandleLimit)
            : await api.ExchangeData.GetKlinesAsync(symbol.ExchangeName, (KlineInterval)exchangeInterval,
                startTime: windowStart, endTime: windowEnd, limit: Api.ExchangeOptions.CandleLimit);
        if (!result.Success)
        {
            if (await RetryAfterRateLimitAsync(result.Error, prefix, ++attempt))
                goto Again;
            GlobalData.AddErrorToLogTab($"{prefix} error getting klines {result.Error}");
#if DEBUG
            SaveCandleInfo(result, $"candles {symbol.Base}-{symbol.Quote} {interval.Name} no succes.json");
#endif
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
                if (CheckFutureCandleReceived(kline.Time, symbol, interval, kline.ClosePrice))
                    continue;

                CryptoCandle candle = CandleTools.CreateCandle(symbol, interval, kline.Time,
                    kline.OpenPrice, kline.HighPrice, kline.LowPrice, kline.ClosePrice,
                    kline.VolumeCurrencyQuote);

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
