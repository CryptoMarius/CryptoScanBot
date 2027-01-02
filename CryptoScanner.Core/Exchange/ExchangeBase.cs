using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using System.Text;

namespace CryptoScanner.Core.Exchange;

// todo: Introduce units for the interfaces

public interface IOrder
{
    public Task<int> GetOrders(CryptoDatabase database, CryptoPosition position);
}

public interface ITrade
{
    public Task<int> GetTradesAsync(CryptoDatabase database, CryptoPosition position);
}

public interface IAsset
{
    public Task GetAssets(Model.CryptoExchange activeExchange);
}

public interface ISymbol
{
    public Task GetSymbolsAsync();
}

public interface ICandle
{
    /// <summary>
    /// retrieve candles for 1 interval for 1 symbol from the exchange
    /// </summary>
    public Task GetCandlesForIntervalAsync(IDisposable clientBase, CryptoSymbol symbol, CryptoInterval interval);

    /// <summary>
    /// retrieve candles for all intervals for 1 symbol from the exchange 
    /// uses GetCandlesForIntervalAsync
    /// </summary>
    public Task GetCandlesForAllIntervalsAsync(CryptoSymbol symbol);

    /// <summary>
    /// retrieve candles for all symbols and all intervals from the exchange
    /// Queue the suitable symbols and run in x parallel tasks
    /// </summary>
    public Task GetCandlesForAllSymbolsAndIntervalsAsync();


    /// <summary>
    /// retrieve candles of this interval in daterange (fetch and map from exchange to local)
    /// This method is for the virualisation of the zones and emulator
    /// </summary>
    public Task<(bool succes, int count, CandleTime fetchedUpTo)> GetCandlesForInterval(IDisposable clientBase, CryptoSymbol symbol, CryptoInterval interval, CandleTime fetchFrom);

    /// <summary>
    /// retrieve candles of this interval in daterange
    /// (uses GetCandlesForInterval)
    /// This method is for the virualisation of the zones and emulator
    /// <para>
    /// Also reports HOW FAR the walk got. The caller records that period as "asked the exchange"
    /// (CryptoSymbolInterval.RememberHistoryAsked), and may only do so for the part that was really
    /// requested - the loop can stop early when a symbol runs out of history.
    /// </para>
    /// <para>
    /// askedFrom is where the requests really started: later than <paramref name="unixLoop"/> when the
    /// exchange no longer keeps that part (<see cref="OldestAvailable"/>). That part was not asked, so it
    /// must not be recorded as asked either.
    /// </para>
    /// </summary>
    public Task<(bool anythingAdded, CandleTime askedFrom, CandleTime askedUpTo)> FetchFrom(CryptoSymbol symbol, CryptoInterval interval, CandleTime unixLoop, CandleTime unixMax);

    /// <summary>
    /// The oldest candle of this interval the exchange still serves, for an exchange that keeps only a
    /// limited window of history (Kraken Spot: 720 candles, Mexc Perpetual: about 30 days of 1m). Null
    /// when its history reaches back far enough. A request before this moment does not come back empty
    /// because nothing traded: the exchange simply has nothing any more.
    /// </summary>
    public CandleTime? OldestAvailable(CryptoInterval interval);

    /// <summary>
    /// True when a page always starts at the first candle at or after the start of the window and the
    /// exchange keeps the whole 1m history, so a page with only candles after the window proves it empty
    /// </summary>
    public bool PageStartsAtWindow { get; }
}

/// <summary>
/// The funding history of a perpetual. Only exchanges that settle funding and expose its history
/// implement it; <see cref="ExchangeBase.Funding"/> is null for the others.
/// </summary>
public interface IFunding
{
    /// <summary>
    /// The settlements of <paramref name="symbol"/> after <paramref name="fromTime"/> (exclusive) up to
    /// <paramref name="toTime"/> (inclusive), oldest first. An empty list when there are none or the
    /// exchange refused; the refusal is logged.
    /// </summary>
    public Task<List<CryptoFundingRate>> GetFundingRatesAsync(CryptoSymbol symbol, DateTime fromTime, DateTime toTime, CancellationToken cancellationToken);
}

public interface IApi
{
    //public IAsset Asset { get; set; }
    public ICandle Candle { get; set; }
    public ISymbol Symbol { get; set; }
    //public IOrder Order { get; set; }
    //public ITrade Trade { get; set; }
    //Limit rates?
}


// Name: ExchangeBroker?
public abstract class ExchangeBase
{
    //public required IAsset Asset { get; set; }
    public required ICandle Candle { get; set; }
    public required ISymbol Symbol { get; set; }
    //public required IOrder Order { get; set; }
    //public required ITrade Trade { get; set; }

    // The funding history, null for an exchange (or market) that has none or does not expose it
    public IFunding? Funding { get; set; }

    public abstract IDisposable GetClient();
    public abstract void ExchangeDefaults();

    //public static SubscriptionManager? PriceTicker { get; set; }
    public static SubscriptionManager? KLineTicker { get; set; }
    //public static SubscriptionManager? UserTicker { get; set; }

    public static ExchangeOptions ExchangeOptions { get; } = new() { ExchangeName = "?", };
    public ExchangeOptions GetExchangeOptions() => ExchangeOptions;
    public static CancellationTokenSource CancellationTokenSource { get; set; } = new();
    public static CancellationToken CancellationToken { get; set; } = CancellationTokenSource.Token;


    public abstract Task<(bool succes, TradeParams? tradeParams)> Cancel(CryptoPosition position, CryptoPositionPart part, CryptoPositionStep step);
    public abstract Task<(bool result, TradeParams? tradeParams)> PlaceOrder(CryptoDatabase database,
        CryptoPosition position, CryptoPositionPart part, DateTime currentDate,
        CryptoOrderType orderType, CryptoOrderSide orderSide,
        decimal quantity, decimal price, decimal? stop, decimal? limit, bool generateJsonDebug = false);

    public static void Dump(CryptoPosition position, bool success, TradeParams? tradeParams, string extraText)
    {
        StringBuilder builder = new();
        if (!success)
            builder.Append("ERROR ");
        builder.Append(position.Symbol.Name);
        if (extraText != "")
            builder.Append($" {extraText}");
        if (tradeParams != null)
        {
            builder.Append($" {tradeParams.Purpose.ToString().ToLower()}");
            builder.Append($" {tradeParams.OrderSide.ToString().ToLower()}");
            builder.Append($" {tradeParams.OrderType.ToString().ToLower()}");
            builder.Append($" order={tradeParams.OrderId}");
            builder.Append($" price={tradeParams.Price.ToString0()}");
            if (tradeParams.StopPrice.HasValue)
                builder.Append($" stop={tradeParams.StopPrice?.ToString0()}");
            builder.Append($" quantity={tradeParams.Quantity.ToString0()}");
            _ = builder.Append($" value={tradeParams.QuoteQuantity.ToString(position.Symbol.QuoteData!.DisplayFormat)}");

            if (!success)
                builder.Append($" {tradeParams.ResponseStatusCode}");
            if (!success)
                builder.Append($" {tradeParams.Error}");
            if (tradeParams.StopPrice.HasValue && tradeParams.Price == tradeParams.StopPrice.Value)
                builder.Append($" Lost!");

            if (tradeParams.DebugJson != null)
            {
                builder.AppendLine();
                builder.AppendLine($" json={tradeParams.DebugJson}");
            }
        }

        string text = builder.ToString();

        GlobalData.AddTextToLogTab(text);
        GlobalData.AddTextToTelegram(text, position, CryptoTelegramCategory.OrderPlaced);
    }


    // Throttle timestamps per API limit, so a burst of requests hitting the same
    // limit only logs once per interval instead of flooding the log tab.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> RateLimitLogThrottle = new();

    /// <summary>
    /// Shared handler for the RateLimitTriggered event of the CryptoExchange.Net rate limiter.
    /// The rate limiter already waits internally when the behaviour is Wait, so we must NOT
    /// sleep here as well (that would double the wait and block a thread). This event is purely
    /// informational; the logging is throttled per API limit so a burst of (kline) requests
    /// does not flood the log tab.
    /// </summary>
    public static void OnRateLimitTriggered(CryptoExchange.Net.RateLimiting.RateLimitEvent x)
    {
        string key = x.ApiLimit ?? "";
        DateTime now = DateTime.UtcNow;
        DateTime last = RateLimitLogThrottle.GetValueOrDefault(key);
        if (now - last >= TimeSpan.FromMinutes(1))
        {
            RateLimitLogThrottle[key] = now;
            GlobalData.AddTextToLogTab($"RateLimitTriggered {ExchangeOptions.ExchangeName} {x.Limit} {x.ApiLimit} {x.LimitDescription} {x.Current} {x.Behaviour} (throttled log)");
        }
    }
}
