using System.Globalization;
using System.Text.Json;

using Coinbase.Net.Enums;

namespace CryptoScanner.Core.Exchange.Coinbase.Spot;

/// <summary>One candle of Coinbase, read without the package</summary>
public record CoinbaseKline(DateTime OpenTime, decimal OpenPrice, decimal HighPrice, decimal LowPrice, decimal ClosePrice, decimal Volume);


/// <summary>
/// The candles of Coinbase read straight from the public endpoint, only used when the package cannot
/// read the answer.
/// <para>
/// Since 04-12-2026. For a minute without a trade Coinbase answers some candles with empty strings:
/// <c>{"start":"1769806320","low":"","high":"","open":"129.53","close":"","volume":"0"}</c>
/// (GNO-USD, 30-01-2026 20:52 UTC). Coinbase.Net 4.8.0 cannot turn "" into a decimal, the whole page
/// fails with DeserializationFailed, and every retry asks the same page again: GNOUSD, MSOLUSD and
/// YFIUSD stopped at 30-01-2026 and kept a hole of ten months (night run of 03-12-2026).
/// </para>
/// <para>
/// An empty low, high or close takes the open (no trade, the price stands still), an empty volume is
/// zero. A candle without an open is left out: there is no price to fill it with, and the minute is
/// filled flat later from the candle before it like every other minute without a trade.
/// </para>
/// </summary>
public static class CoinbaseCandleClient
{
    // One HttpClient for the whole application, the same reasoning as in BitvavoRestClient
    private static readonly HttpClient _http = new(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private const string BaseUrl = "https://api.coinbase.com/api/v3/brokerage/market/products/";


    /// <summary>The granularity Coinbase expects for a kline interval of the package, null when it has none</summary>
    public static string? Granularity(KlineInterval interval)
    {
        return interval switch
        {
            KlineInterval.OneMinute => "ONE_MINUTE",
            KlineInterval.FiveMinutes => "FIVE_MINUTE",
            KlineInterval.FifteenMinutes => "FIFTEEN_MINUTE",
            KlineInterval.ThirtyMinutes => "THIRTY_MINUTE",
            KlineInterval.OneHour => "ONE_HOUR",
            KlineInterval.TwoHours => "TWO_HOUR",
            KlineInterval.SixHours => "SIX_HOUR",
            KlineInterval.OneDay => "ONE_DAY",
            _ => null,
        };
    }


    /// <summary>The candles of one answer of the candles endpoint; null when the answer has another shape</summary>
    public static List<CoinbaseKline>? Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("candles", out JsonElement candles) || candles.ValueKind != JsonValueKind.Array)
            return null;

        List<CoinbaseKline> result = [];
        foreach (JsonElement item in candles.EnumerateArray())
        {
            if (!long.TryParse(Text(item, "start"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long start))
                continue;
            decimal? open = Number(item, "open");
            if (open == null)
                continue;
            result.Add(new CoinbaseKline(
                DateTimeOffset.FromUnixTimeSeconds(start).UtcDateTime,
                open.Value,
                Number(item, "high") ?? open.Value,
                Number(item, "low") ?? open.Value,
                Number(item, "close") ?? open.Value,
                Number(item, "volume") ?? 0m));
        }
        return result;
    }


    /// <summary>The candles of <paramref name="productId"/> from <paramref name="start"/> up to <paramref name="end"/> (both UTC)</summary>
    public static async Task<(bool Success, List<CoinbaseKline> Klines, string? Error)> GetCandlesAsync(string productId,
        KlineInterval interval, DateTime start, DateTime end, int limit)
    {
        string? granularity = Granularity(interval);
        if (granularity == null)
            return (false, [], $"no granularity for {interval}");

        long from = new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc)).ToUnixTimeSeconds();
        long until = new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)).ToUnixTimeSeconds();
        string url = $"{BaseUrl}{Uri.EscapeDataString(productId)}/candles?start={from}&end={until}&granularity={granularity}&limit={limit}";
        try
        {
            using var response = await _http.GetAsync(url, ExchangeBase.CancellationToken);
            string json = await response.Content.ReadAsStringAsync(ExchangeBase.CancellationToken);
            if (!response.IsSuccessStatusCode)
                return (false, [], $"HTTP {(int)response.StatusCode} {json}");
            List<CoinbaseKline>? klines = Parse(json);
            if (klines == null)
                return (false, [], $"unexpected answer {json[..Math.Min(json.Length, 200)]}");
            return (true, klines, null);
        }
        catch (Exception ex)
        {
            return (false, [], ex.Message);
        }
    }


    private static string? Text(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out JsonElement value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static decimal? Number(JsonElement item, string property)
    {
        string? text = Text(item, property);
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number))
            return number;
        return null;
    }
}
