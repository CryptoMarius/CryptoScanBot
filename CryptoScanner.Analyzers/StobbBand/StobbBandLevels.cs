using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Settings;

namespace CryptoScanner.Analyzers.StobbBand;

/// <summary>
/// The price levels of a stobb.band position, worked out on the signal candle and expressed as
/// percentages from the entry, which is how the trader takes a strategy's own levels.
/// <para>
/// The DCAs are limit orders, so the price each one fills at - and with it the average after it - is
/// known before the position opens. That is what makes it possible to hand the trader a stop-loss
/// "a few band widths under the average after the last DCA" as a plain distance from the entry: the
/// trader measures a strategy stop-loss from the entry price.
/// </para>
/// </summary>
public static class StobbBandLevels
{
    /// <summary>The DCA ladder and the stop-loss distance, both in percent from the entry (0..100).</summary>
    public sealed record Result(List<CryptoDcaEntry> DcaList, decimal? StopLossPercentage);

    /// <summary>
    /// Works out the two DCAs and the stop-loss.
    /// <list type="bullet">
    /// <item>DCA 1 lies <paramref name="dcaBandWidths"/> band widths from the entry.</item>
    /// <item>DCA 2 lies the same number of band widths from the average after DCA 1.</item>
    /// <item>The stop-loss lies <paramref name="stopBandWidths"/> band widths beyond the average after
    /// the last DCA that is placed (no DCAs: beyond the entry).</item>
    /// </list>
    /// Amounts are in quote currency: the entry is 1 unit, a DCA with factor 100 is 1 unit more.
    /// Fees are left out, exactly as the trader leaves them out when it places the levels.
    /// </summary>
    /// <param name="side">The side of the position.</param>
    /// <param name="entry">The entry price (the limit price).</param>
    /// <param name="bandWidthPercentage">The Bollinger band width of the signal candle, 100 x (upper / lower - 1).</param>
    /// <param name="dcaBandWidths">The DCA distance in band widths, 0 for no DCAs.</param>
    /// <param name="dca1Factor">The size of DCA 1, 100 = the entry amount.</param>
    /// <param name="dca2Factor">The size of DCA 2, 100 = the entry amount.</param>
    /// <param name="stopBandWidths">The stop-loss distance in band widths, 0 for no stop-loss of its own.</param>
    public static Result Calculate(CryptoTradeSide side, decimal entry, decimal bandWidthPercentage,
        decimal dcaBandWidths, decimal dca1Factor, decimal dca2Factor, decimal stopBandWidths)
    {
        List<CryptoDcaEntry> dcaList = [];
        if (entry <= 0 || bandWidthPercentage <= 0)
            return new Result(dcaList, null);

        // +1 for a long (prices further down are "behind"), -1 for a short
        decimal direction = side == CryptoTradeSide.Long ? 1m : -1m;
        decimal step = dcaBandWidths * bandWidthPercentage / 100m;

        decimal cost = 1m;
        decimal quantity = 1m / entry;
        decimal average = entry;

        if (step > 0)
        {
            foreach (decimal factor in new[] { dca1Factor, dca2Factor })
            {
                if (factor <= 0)
                    break;

                decimal price = average * (1m - direction * step);
                if (price <= 0)
                    break;

                decimal amount = factor / 100m;
                cost += amount;
                quantity += amount / price;
                average = cost / quantity;

                decimal distance = direction * (1m - price / entry) * 100m;
                dcaList.Add(new CryptoDcaEntry { Percentage = Math.Round(distance, 4), Factor = factor });
            }
        }

        decimal? stopLoss = null;
        if (stopBandWidths > 0)
        {
            decimal stopPrice = average * (1m - direction * stopBandWidths * bandWidthPercentage / 100m);
            if (stopPrice > 0)
                stopLoss = Math.Round(direction * (1m - stopPrice / entry) * 100m, 4);
        }

        return new Result(dcaList, stopLoss);
    }


    /// <summary>
    /// The take profit as a percentage from the entry: the level at <paramref name="bandPercentage"/>
    /// of the band, measured from the band on the side of the trade (75 for a long is
    /// lower + 0.75 x (upper - lower)), never closer than <paramref name="minimumPercentage"/>.
    /// Null when the band percentage is 0 (the trader's own take profit applies).
    /// </summary>
    public static decimal? TakeProfitPercentage(CryptoTradeSide side, decimal entry, decimal lower, decimal upper,
        decimal bandPercentage, decimal minimumPercentage)
    {
        if (bandPercentage <= 0 || entry <= 0 || upper <= lower)
            return null;

        decimal fraction = bandPercentage / 100m;
        decimal level = side == CryptoTradeSide.Long
            ? lower + fraction * (upper - lower)
            : upper - fraction * (upper - lower);
        decimal distance = side == CryptoTradeSide.Long
            ? (level / entry - 1m) * 100m
            : (1m - level / entry) * 100m;
        return Math.Round(Math.Max(minimumPercentage, distance), 4);
    }
}
