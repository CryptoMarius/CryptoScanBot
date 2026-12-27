using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;

namespace CryptoScanner.Core.Trader;

/// <summary>
/// The entry amount worked out from what a position may lose (CryptoQuoteData.RiskPercentage, 27-12-2026):
/// entry amount = risk amount / loss per invested unit, the rule Altrady's risk calculator uses as well
/// (position size = risk per trade / trade risk). The loss is that of the whole position at its stop-loss:
/// the entry, every DCA the price passes on the way there, and the fees.
/// </summary>
public static class RiskSizing
{
    /// <summary>
    /// The most a whole position (the entry plus all of its DCA's) may take of the account, in percent.
    /// Without it a close stop asks for a very large stake: 1% risk on a stop at 4% is 25% of the account.
    /// </summary>
    public const decimal PositionMaximumPercentage = 10m;


    /// <summary>What decides where the stop-loss and the DCA's of a position go.</summary>
    /// <param name="SlPercentage">The stop distance the strategy supplied, null for the global stop.</param>
    /// <param name="DcaList">The ladder of the strategy itself, null for the one of the trading settings.</param>
    /// <param name="BandWidthPercentage">The band width of the signal candle, for a ladder in band widths.</param>
    public readonly record struct Input(CryptoTradeSide Side, decimal? SlPercentage, List<CryptoDcaEntry>? DcaList,
        string? Strategy, double? BandWidthPercentage)
    {
        public static Input From(CryptoSignal signal)
            => new(signal.Side, signal.SlPercentage, DcaLadder.Parse(signal.DcaLevels), signal.Strategy, signal.BollingerBandsPercentage);

        public static Input From(CryptoPosition position)
            => new(position.Side, position.SlPercentage, position.DcaList, position.Strategy, position.BollingerBandsPercentage);
    }


    /// <summary>
    /// The loss of a position that fills its entry and its DCA's and then its stop-loss, as a percentage
    /// of the ENTRY amount (25.5 = every 100 entered loses 25.5), plus the sum of the DCA factors that
    /// are placed (100 = as much again as the entry). Null without a stop-loss.
    /// <para>
    /// The stop comes from <see cref="StopLossCalculator"/> and the DCA prices are placed the way
    /// <see cref="TradeTools.DcaGridAnchor"/> does it. The entry is taken as 1, every price is a fraction
    /// of it. Every fill is counted at the taker rate: a DCA that rests on the book pays less.
    /// </para>
    /// </summary>
    public static (decimal LossPercentage, decimal DcaFactorSum)? LossAtStop(CryptoTradeSide side, decimal? slPercentage,
        decimal globalStopLossPercentage, IReadOnlyList<CryptoDcaEntry> dcaList, bool dcaFromBreakEven, decimal feeRatePercentage)
    {
        const decimal entry = 1m;
        decimal? stopPrice = StopLossCalculator.Calculate(new StopLossCalculator.SlInput
        {
            Side = side,
            SlPercentage = slPercentage,
            EntryPrice = entry,
            DeepestDcaPercentage = StopLossCalculator.DeepestDcaPercentage(dcaList, slPercentage),
            GlobalStopLossPercentage = globalStopLossPercentage,
        }).Stop;
        if (stopPrice == null)
            return null;

        // A long stop of 100% or more is a price that does not exist: everything can be lost
        decimal stop = Math.Max(0m, stopPrice.Value);
        decimal feeRate = feeRatePercentage / 100m;
        decimal anchor = entry;
        if (dcaFromBreakEven)
            anchor = side == CryptoTradeSide.Long ? entry * (1m + 2m * feeRate) : entry * (1m - 2m * feeRate);

        decimal Loss(decimal amount, decimal price)
        {
            decimal quantity = amount / price;
            decimal move = side == CryptoTradeSide.Long ? price - stop : stop - price;
            return quantity * move + amount * feeRate + quantity * stop * feeRate;
        }

        decimal loss = Loss(1m, entry);
        decimal factorSum = 0m;
        foreach (CryptoDcaEntry dca in dcaList)
        {
            // A level at or beyond the signal stop is never placed (PositionMonitor)
            if (dca.Factor <= 0 || (slPercentage.HasValue && dca.Percentage >= slPercentage.Value))
                continue;
            decimal price = PricePlacement.Adverse(side, anchor, Math.Abs(dca.Percentage));
            if (price <= 0)
                continue;
            loss += Loss(dca.Factor / 100m, price);
            factorSum += dca.Factor;
        }
        return loss > 0 ? (loss * 100m, factorSum) : null;
    }


    /// <summary>
    /// The entry amount that loses <paramref name="riskPercentage"/> of the account at the stop-loss,
    /// limited so the whole position stays within <see cref="PositionMaximumPercentage"/> of the account.
    /// </summary>
    public static (decimal Amount, bool Limited) EntryAmount(decimal accountValue, decimal riskPercentage,
        decimal lossPercentage, decimal dcaFactorSum)
    {
        decimal amount = accountValue * riskPercentage / lossPercentage;
        decimal maximum = accountValue * PositionMaximumPercentage / 100m / (1m + dcaFactorSum / 100m);
        return amount > maximum ? (maximum, true) : (amount, false);
    }


    /// <summary>
    /// The entry amount for this symbol, never below CryptoQuoteData.EntryAmount. Without a stop-loss,
    /// or without an account value, there is nothing to work it out from and that amount is the entry.
    /// </summary>
    /// <param name="explanation">How the amount came about, for the log.</param>
    public static decimal EntryAmount(CryptoSymbol symbol, Model.CryptoExchange activeExchange, Input? input, out string explanation)
    {
        decimal minimum = symbol.QuoteData!.EntryAmount;
        decimal riskPercentage = (decimal)symbol.QuoteData.RiskPercentage;

        (decimal LossPercentage, decimal DcaFactorSum)? loss = null;
        // Trading on the exchange itself places no stop-loss order at all (PositionMonitor.CalculateSlPrices)
        if (input is Input data && GlobalData.Settings.Trading.TradeVia != CryptoTradeVia.RealTrading)
        {
            SettingsTrading trading = GlobalData.Settings.Trading;
            bool noStopLoss = data.Strategy != null && RegisterAlgorithms.HasNoStopLoss(data.Strategy);
            loss = LossAtStop(data.Side, data.SlPercentage,
                noStopLoss ? 0m : BandLevels.GlobalStopLossPercentage(trading),
                data.DcaList ?? BandLevels.TradingDcaList(trading, data.BandWidthPercentage),
                data.DcaList == null, activeExchange.TakerFeeRate);
        }
        if (loss == null)
        {
            explanation = $"no stop-loss to work the risk out from, entry amount {minimum} {symbol.Quote}";
            return minimum;
        }

        decimal? accountValue = AssetSnapshotTools.AccountValue(activeExchange, symbol.Quote);
        if (accountValue == null || accountValue <= 0)
        {
            explanation = $"no account value to take the risk of, entry amount {minimum} {symbol.Quote}";
            return minimum;
        }

        (decimal amount, bool limited) = EntryAmount(accountValue.Value, riskPercentage, loss.Value.LossPercentage, loss.Value.DcaFactorSum);
        string note = limited ? $", limited to {PositionMaximumPercentage}% of the account for the whole position" : "";
        if (amount < minimum)
        {
            amount = minimum;
            note = ", raised to the minimum entry amount";
        }
        explanation = $"risk {riskPercentage}% of {accountValue.Value:N2} {symbol.Quote}, loss at the stop-loss "
            + $"{loss.Value.LossPercentage:N2}% of the entry, entry amount {amount:N2} {symbol.Quote}{note}";
        return amount;
    }
}
