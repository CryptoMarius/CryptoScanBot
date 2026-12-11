using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;

using Dapper;

using System.Text.Json;

namespace CryptoScanner.Core.Trader;

/// <summary>
/// The account-level figures of the dashboard: start capital, return on that capital and the
/// largest drawdown. Shared by the Avalonia and the Photino dashboard so both show the same numbers.
/// <para>
/// The dashboard used to show "Return" as profit divided by the sum of everything invested. That sum
/// counts the same money again for every position it goes through, so the figure is the average
/// margin per trade, not what the account earned: 5,81 on 1.176,34 invested read as 0,49% while the
/// account of 2.000 had made 0,29%. The usual way, also in TradingView and the bot platforms, is net
/// PnL on the start capital; the old figure stays as "average per trade".
/// </para>
/// </summary>
public static class AccountReturn
{
    /// <summary>
    /// What the account started with in <paramref name="quote"/>: the start capital handed out at the
    /// last start or reset, plus the manual corrections made since (those are deposits and
    /// withdrawals, not results). Null when the ledger has no start for this coin, which is the case
    /// for real trading - there is then no capital to measure a return against.
    /// <para>
    /// A deleted position is left out on purpose: its booking is undone and its profit is no longer
    /// among the positions either.
    /// </para>
    /// </summary>
    public static decimal? LoadStartCapital(Model.CryptoExchange? exchange, string quote)
    {
        if (exchange == null)
            return null;

        try
        {
            using CryptoDatabase database = new();
            database.Open();

            // Quantity and NewTotal are TEXT like every decimal in this database
            var rows = database.Connection.Query<(int Reason, double NewTotal, double Quantity)>(
                "select Reason, cast(NewTotal as REAL), cast(Quantity as REAL) from AssetAdjustment " +
                "where EmulatorRunId is null and ExchangeId = @exchangeId and Name = @quote " +
                "order by EventTime, Id", new { exchangeId = exchange.Id, quote }).ToList();

            int lastStart = rows.FindLastIndex(r => r.Reason == (int)CryptoAssetAdjustmentReason.StartCapital);
            if (lastStart < 0)
                return null;

            decimal capital = (decimal)rows[lastStart].NewTotal;
            for (int i = lastStart + 1; i < rows.Count; i++)
            {
                if (rows[i].Reason == (int)CryptoAssetAdjustmentReason.ManualCorrection)
                    capital += (decimal)rows[i].Quantity;
            }
            return capital;
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "AccountReturn.LoadStartCapital");
            return null;
        }
    }


    /// <summary>
    /// The largest drop of the account below its previous top, as an amount and as a percentage of
    /// that top, and the Ulcer Index of the same account line. The account line is the start capital
    /// plus the profit of every closed position of <paramref name="quote"/> in the order they closed,
    /// ending on the account as it stands now (<paramref name="unrealizedPnl"/> of the open positions
    /// included), so a loss that is still open counts as well.
    /// <para>
    /// The drawdown follows every closed position; the Ulcer Index takes the account value at the end
    /// of each day on which a position closed, plus the value now, like the emulator does with its
    /// daily account values.
    /// </para>
    /// </summary>
    public static (decimal Amount, decimal Percentage, decimal UlcerIndex) LoadMaxDrawdown(decimal startCapital, string quote, decimal unrealizedPnl)
    {
        decimal value = startCapital;
        decimal top = startCapital;
        decimal worst = 0;
        decimal worstPercentage = 0;
        List<decimal> dayValues = [startCapital];
        DateTime? currentDay = null;

        void Visit()
        {
            if (value > top)
                top = value;
            decimal drop = top - value;
            if (drop > worst)
            {
                worst = drop;
                worstPercentage = top > 0 ? 100 * drop / top : 0;
            }
        }

        try
        {
            using CryptoDatabase database = new();
            database.Open();

            // Same selection as the closed positions of the dashboard
            foreach ((DateTime closeTime, double profit) in database.Connection.Query<(DateTime, double)>(
                "select position.CloseTime, cast(position.Profit as REAL) from Position " +
                "inner join symbol on Position.symbolid = symbol.id " +
                "where CAST(position.Invested as REAL) > 0 and position.Status in (0,1,2,3,7) " +
                "and position.CloseTime is not null and position.EmulatorRunId is null and symbol.quote = @quote " +
                "order by position.CloseTime", new { quote }))
            {
                // A new day: the value at the end of the previous one is a point of the daily line
                if (currentDay != null && closeTime.Date != currentDay.Value)
                    dayValues.Add(value);
                currentDay = closeTime.Date;

                value += (decimal)profit;
                Visit();
            }
            if (currentDay != null)
                dayValues.Add(value);
        }
        catch (Exception error)
        {
            ScannerLog.Logger.Error(error, "AccountReturn.LoadMaxDrawdown");
        }

        // Where the account stands right now, open positions at their current value
        value += unrealizedPnl;
        Visit();
        dayValues.Add(value);

        return (worst, worstPercentage, UlcerIndex(dayValues));
    }


    /// <summary>
    /// The Ulcer Index (Peter Martin) of an account line in time order: the square root of the average
    /// squared drop below the running top, each drop in percent of that top (0..100 scale). Unlike the
    /// max drawdown, which only sees the deepest moment, it grows with both the depth and the duration
    /// of the periods under water. 0 for a line that never falls; lower is better.
    /// </summary>
    public static decimal UlcerIndex(IReadOnlyList<decimal> values)
    {
        if (values.Count == 0)
            return 0;

        decimal top = 0;
        double sumOfSquares = 0;
        foreach (decimal value in values)
        {
            if (value > top)
                top = value;
            double drop = top > 0 ? (double)(100 * (top - value) / top) : 0;
            sumOfSquares += drop * drop;
        }
        return (decimal)Math.Sqrt(sumOfSquares / values.Count);
    }


    /// <summary>
    /// The Ulcer Index of a stored emulator equity curve (CryptoEmulatorRun.EquityCurveJson, one account
    /// value per day). Null without a curve or when it holds no values.
    /// </summary>
    public static decimal? UlcerIndex(string? equityCurveJson)
    {
        if (string.IsNullOrEmpty(equityCurveJson))
            return null;

        using JsonDocument document = JsonDocument.Parse(equityCurveJson);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("cols", out JsonElement cols) || !root.TryGetProperty("rows", out JsonElement rows))
            return null;

        int valueAt = cols.EnumerateArray().Select(c => c.GetString()).ToList().IndexOf("value");
        if (valueAt < 0)
            return null;

        List<decimal> values = [];
        foreach (JsonElement row in rows.EnumerateArray())
        {
            if (valueAt < row.GetArrayLength() && row[valueAt].ValueKind == JsonValueKind.Number)
                values.Add(row[valueAt].GetDecimal());
        }
        return values.Count == 0 ? null : UlcerIndex(values);
    }


    /// <summary>
    /// The recovery factor: the net result divided by the largest drop in money - how many times the
    /// account earned back its worst dip. Null when the account never fell, as there is nothing to
    /// divide by. The emulator ranks its runs on the same figure.
    /// </summary>
    public static decimal? RecoveryFactor(decimal netPnl, decimal maxDrawdown)
    {
        if (maxDrawdown <= 0)
            return null;
        return netPnl / maxDrawdown;
    }
}
