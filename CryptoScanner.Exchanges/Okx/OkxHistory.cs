using CryptoScanner.Core.Model;

using OKX.Net.Clients;
using OKX.Net.Enums;

namespace CryptoScanner.Core.Exchange.Okx;

/// <summary>
/// Which of the two candle endpoints of Okx a request goes to. /market/candles serves only the newest
/// 1440 candles of an interval and answers an older window with an empty list, without an error;
/// /market/history-candles serves the older history (measured 02-12-2026 on BTC-USDT 1m of 09-09-2026:
/// candles 0, history-candles 100 of 100). Both cap a page at 300 candles.
/// </summary>
internal static class OkxHistory
{
    /// <summary>The number of candles /market/candles still serves, with a margin for the clock</summary>
    private const int RecentCandles = 1440 - 60;


    /// <summary>True when a page starting at <paramref name="fetchFrom"/> lies (partly) before the newest window of /market/candles</summary>
    public static bool IsOlderThanRecent(CandleTime fetchFrom, CryptoInterval interval)
    {
        CandleTime now = CandleTime.AlignFromDateTime(DateTime.UtcNow, 1);
        return fetchFrom.Minutes + (long)RecentCandles * interval.Duration < now.Minutes;
    }


    /// <summary>
    /// The open time (UTC) of the first week since <paramref name="from"/> with candles of this instrument,
    /// see CandleBase.FirstWeekWithCandlesAsync. One request: /market/candles holds 1440 weeks and the
    /// current week as well, so a coin listed yesterday is answered too (measured 31-12-2026).
    /// </summary>
    public static async Task<CandleTime?> FirstWeekAsync(OKXRestClient client, string instrument, CandleTime from, int limit, string prefix)
    {
        int attempt = 0;
    Again:
        var result = await client.UnifiedApi.ExchangeData.GetKlinesAsync(instrument, KlineInterval.OneWeekUtc,
            startTime: from.ToDateTime().AddMilliseconds(-1), endTime: DateTime.UtcNow, limit: limit);
        if (!result.Success)
        {
            if (await CandleBase.RetryAfterRateLimitAsync(result.Error, prefix, ++attempt))
                goto Again;
            return null;
        }

        // A full page holds the newest weeks only, there may be older ones
        if (result.Data == null || result.Data.Length == 0 || result.Data.Length >= limit)
            return null;
        return CandleTime.AlignFromDateTime(result.Data.Min(kline => kline.Time), 1);
    }
}
