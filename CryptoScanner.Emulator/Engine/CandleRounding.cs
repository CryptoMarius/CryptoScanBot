namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Whether a stored price is the price of the exchange with decimals lost (since 02-01-2027). Until then a candle that
/// was built or fetched again got the decimals the coin has today, and an exchange can make the tick size coarser:
/// 652.34 became 652.3 (BNB, Binance, 17-12-2026). Such a difference stays far below the tolerance of every check.
/// <para>
/// It looks at the prices and not at the number of decimals a candle notes: RED-USDT (BloFin) held prices rounded to
/// four decimals in candles that noted five.
/// </para>
/// </summary>
public static class CandleRounding
{
    /// <summary>The number of decimals a price really has: 652.3000 has one</summary>
    public static int Decimals(decimal price)
    {
        int decimals = price.Scale;
        while (decimals > 0 && decimal.Round(price, decimals - 1) == price)
            decimals--;
        return decimals;
    }


    /// <summary>Whether <paramref name="stored"/> is <paramref name="exchange"/> rounded to fewer decimals; not when they are the same</summary>
    public static bool IsRounded(decimal stored, decimal exchange)
        => stored != exchange && IsSameOrRounded(stored, exchange, Decimals(stored));


    /// <summary>
    /// Whether a day lost decimals: its highest or lowest price is the one of the exchange rounded, and the other one is the same
    /// or rounded as well. Not the close: the daily close of Coinbase is not the last one of its own minutes.
    /// </summary>
    public static bool IsRoundedDay(decimal storedHigh, decimal storedLow, decimal exchangeHigh, decimal exchangeLow)
    {
        bool high = IsRounded(storedHigh, exchangeHigh);
        bool low = IsRounded(storedLow, exchangeLow);
        return (high || low) && (high || storedHigh == exchangeHigh) && (low || storedLow == exchangeLow);
    }


    /// <summary>
    /// Whether the four prices of a candle are the ones of the exchange rounded to the decimals of the finest of them;
    /// not when they are all the same.
    /// </summary>
    public static bool IsRoundedCandle((decimal Open, decimal High, decimal Low, decimal Close) stored,
        (decimal Open, decimal High, decimal Low, decimal Close) exchange)
    {
        if (stored == exchange)
            return false;
        int decimals = Math.Max(Math.Max(Decimals(stored.Open), Decimals(stored.High)), Math.Max(Decimals(stored.Low), Decimals(stored.Close)));
        return IsSameOrRounded(stored.Open, exchange.Open, decimals) && IsSameOrRounded(stored.High, exchange.High, decimals)
            && IsSameOrRounded(stored.Low, exchange.Low, decimals) && IsSameOrRounded(stored.Close, exchange.Close, decimals);
    }


    /// <summary>Within half a unit of the last decimal, so it does not matter which way a half was rounded</summary>
    private static bool IsSameOrRounded(decimal stored, decimal exchange, int decimals)
        => stored == exchange || (Decimals(exchange) > decimals && Math.Abs(stored - exchange) * 2 <= new decimal(1, 0, 0, false, (byte)decimals));
}
