using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Settings;

namespace CryptoScanner.Core.Trader;

/// <summary>
/// The DCA levels, stop-loss and take profit of the trading settings when they are entered in
/// Bollinger band terms instead of percentages (SettingsTrading.DcaUnit, StopLossUnit and
/// TakeProfitUnit). Every value comes from the band of the signal candle, which the signal and the
/// position both carry (CryptoData: Sma20, BollingerBandsDeviation, BollingerBandsPercentage), and
/// ends up as an ordinary percentage, so the trader, the emulator and the Altrady webhook place them
/// exactly as they place percentages.
/// <para>
/// The band width is 100 x (upper / lower - 1), the same figure the band width filters use.
/// </para>
/// </summary>
public static class BandLevels
{
    /// <summary>
    /// The DCA ladder of the trading settings for one signal or position: as it is in Percentage
    /// mode, and in BandWidths mode every distance multiplied by the band width of the signal candle
    /// (1 band width on a band of 2% is 2%). The levels stay measured from the break-even price after
    /// the entry (TradeTools.DcaGridAnchor), as the percentages are. Without a band width there is no
    /// distance to place a level at, so the ladder is empty.
    /// </summary>
    public static List<CryptoDcaEntry> TradingDcaList(SettingsTrading trading, double? bandWidthPercentage)
    {
        if (trading.DcaUnit != CryptoLevelUnit.BandWidths)
            return trading.DcaList;
        if (bandWidthPercentage == null || bandWidthPercentage <= 0)
            return [];

        decimal width = (decimal)bandWidthPercentage.Value;
        return trading.DcaList
            .Select(dca => new CryptoDcaEntry { Factor = dca.Factor, Percentage = Math.Round(dca.Percentage * width, 4) })
            .ToList();
    }


    /// <summary>
    /// Trading.StopLossPercentage as the global percentage stop (the deepest DCA plus this, from the
    /// entry), zero in BandWidths mode: there the value is a number of band widths, and the stop goes
    /// to the trader with the signal instead (SignalCreateBase.CopyLevelsTo).
    /// </summary>
    public static decimal GlobalStopLossPercentage(SettingsTrading trading)
        => trading.StopLossUnit == CryptoLevelUnit.Percentage ? trading.StopLossPercentage : 0m;


    /// <summary>
    /// The stop-loss <paramref name="stopBandWidths"/> band widths beyond the break-even price after
    /// the last DCA, as a positive percentage from the entry (how the trader and Altrady take a stop
    /// that comes with the signal). The DCAs are limit orders on known distances, so the break-even
    /// price after them is known before the position opens; that is what makes this a plain distance.
    /// <list type="bullet">
    /// <item>A ladder from the trading settings (<paramref name="dcaFromBreakEven"/> true) is measured
    /// from the break-even price after the entry, a ladder of the strategy's own from the entry.</item>
    /// <item>The break-even price counts the fee twice (the entry and the exit still to come), the
    /// same estimate TradeTools.DcaGridAnchor makes: price x (1 +/- 2 x fee).</item>
    /// </list>
    /// The entry is taken as 1, which is allowed because every price is a fraction of it. Null when
    /// there is no band width or no distance.
    /// </summary>
    public static decimal? StopLossPercentage(CryptoTradeSide side, decimal bandWidthPercentage, decimal stopBandWidths,
        IReadOnlyList<CryptoDcaEntry> dcaList, bool dcaFromBreakEven, decimal feeRatePercentage)
    {
        if (bandWidthPercentage <= 0 || stopBandWidths <= 0)
            return null;

        decimal fees = 2m * feeRatePercentage / 100m;
        decimal entry = 1m;
        decimal entryBreakEven = side == CryptoTradeSide.Long ? entry * (1m + fees) : entry * (1m - fees);
        decimal dcaAnchor = dcaFromBreakEven ? entryBreakEven : entry;

        decimal cost = 1m;
        decimal quantity = cost / entry;
        foreach (CryptoDcaEntry dca in dcaList)
        {
            if (dca.Factor <= 0)
                continue;
            decimal price = PricePlacement.Adverse(side, dcaAnchor, Math.Abs(dca.Percentage));
            if (price <= 0)
                continue;
            decimal amount = dca.Factor / 100m;
            cost += amount;
            quantity += amount / price;
        }

        decimal average = cost / quantity;
        decimal breakEven = side == CryptoTradeSide.Long ? average * (1m + fees) : average * (1m - fees);
        decimal stop = PricePlacement.Adverse(side, breakEven, stopBandWidths * bandWidthPercentage);
        if (stop <= 0)
            return null;

        decimal distance = side == CryptoTradeSide.Long ? (1m - stop / entry) * 100m : (stop / entry - 1m) * 100m;
        return distance > 0 ? Math.Round(distance, 4) : null;
    }


    /// <summary>
    /// The take profit as a percentage from <paramref name="price"/>: the level at
    /// <paramref name="bandPercentage"/> of the band, measured from the band on the side of the trade
    /// (50 for a long is the SMA20, 100 the upper band), never closer than
    /// <paramref name="minimumPercentage"/>. Null without a band.
    /// </summary>
    public static decimal? TakeProfitPercentage(CryptoTradeSide side, decimal price, decimal lower, decimal upper,
        decimal bandPercentage, decimal minimumPercentage)
        => TakeProfitPercentage(side, price, lower, upper, bandPercentage, minimumPercentage, 0m);


    /// <summary>
    /// As above, and never further than <paramref name="maximumPercentage"/> (0 = no maximum). When the
    /// maximum lies under the minimum the maximum wins: it is the one that is set to keep a take profit
    /// reachable (12-12-2026).
    /// </summary>
    public static decimal? TakeProfitPercentage(CryptoTradeSide side, decimal price, decimal lower, decimal upper,
        decimal bandPercentage, decimal minimumPercentage, decimal maximumPercentage)
    {
        if (bandPercentage <= 0 || price <= 0 || upper <= lower)
            return null;

        decimal fraction = bandPercentage / 100m;
        decimal level = side == CryptoTradeSide.Long
            ? lower + fraction * (upper - lower)
            : upper - fraction * (upper - lower);
        decimal distance = side == CryptoTradeSide.Long
            ? (level / price - 1m) * 100m
            : (1m - level / price) * 100m;
        //return Math.Round(Math.Max(minimumPercentage, distance), 4);
        decimal result = Math.Max(minimumPercentage, distance);
        if (maximumPercentage > 0 && result > maximumPercentage)
            result = maximumPercentage;
        return Math.Round(result, 4);
    }


    /// <summary>
    /// The take profit of the trading settings on the band of <paramref name="data"/>, see <see cref="TakeProfitPercentage"/>.
    /// <paramref name="withMaximum"/> false leaves Trading.TakeProfitMaximumPercentage out: the safety net
    /// Altrady gets for a moving take profit is the opposite band itself.
    /// </summary>
    public static decimal? TakeProfitPercentage(SettingsTrading trading, CryptoTradeSide side, decimal price, Model.CryptoData? data,
        decimal bandPercentage, bool withMaximum = true)
    {
        if (data?.Sma20 == null || data.BollingerBandsDeviation == null)
            return null;
        decimal lower = (decimal)(data.Sma20.Value - data.BollingerBandsDeviation.Value);
        decimal upper = (decimal)(data.Sma20.Value + data.BollingerBandsDeviation.Value);
        //return TakeProfitPercentage(side, price, lower, upper, bandPercentage, trading.TakeProfitMinimumPercentage);
        return TakeProfitPercentage(side, price, lower, upper, bandPercentage, trading.TakeProfitMinimumPercentage,
            withMaximum ? trading.TakeProfitMaximumPercentage : 0m);
    }
}
