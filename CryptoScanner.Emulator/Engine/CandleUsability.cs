namespace CryptoScanner.Emulator.Engine;

/// <summary>What is wrong with the stored candles of one day, next to the daily candle of the exchange</summary>
public enum DayProblem
{
    None,
    /// <summary>The exchange has trades on this day, the database has no candle at all</summary>
    Missing,
    /// <summary>The exchange has trades on this day, the database has only flat candles</summary>
    Flat,
    /// <summary>The highest or lowest price is not the one of the exchange</summary>
    Price,
    /// <summary>A large part of the volume is not there, mostly because a part of the day is flat or missing</summary>
    Volume,
    /// <summary>Far more volume than the exchange has, mostly in the base instead of the quote</summary>
    TooMuchVolume,
}


/// <summary>One day added up from stored candles, or the daily candle of the exchange</summary>
public readonly record struct DayTotal(double High, double Low, double Close, double Volume, int Candles);


/// <summary>On which base interval and from which day on a run is possible, and without which coins</summary>
public sealed class UsableResult
{
    public bool Usable { get; set; }
    /// <summary>The first day from which enough coins are right; null when there is none</summary>
    public DateTime? From { get; set; }
    /// <summary>The coins that still have a wrong day after <see cref="From"/>: leave these out of a run</summary>
    public List<string> Without { get; set; } = [];
}


/// <summary>
/// The rules behind "can a run be done on this exchange" (since 01-01-2027). The check of the night counted
/// candles between the first and the last one in the database, so a coin that started months late, a week that
/// was filled flat and prices of another coin all passed for complete. Here every day is laid next to the
/// daily candle of the exchange itself.
/// </summary>
public static class CandleUsability
{
    /// <summary>A price further off than this percentage is wrong</summary>
    public const double PriceTolerancePercentage = 1;
    /// <summary>Less volume than this percentage of the exchange's is wrong</summary>
    public const double LowestVolumePercentage = 70;
    /// <summary>More volume than this percentage of the exchange's is wrong</summary>
    public const double HighestVolumePercentage = 150;
    /// <summary>A day with less volume than this (in the quote) is not judged on its volume</summary>
    public const double SmallVolume = 1000;
    /// <summary>At most this percentage of the coins may be left out; with more wrong coins the exchange is not usable</summary>
    public const double LeftOutPercentage = 2;
    /// <summary>A run may start at most this many days after the first day of the period</summary>
    public const int LatestStartDays = 14;


    public static DayProblem Judge(DayTotal? stored, DayTotal exchange)
    {
        if (exchange.Volume <= 0)
            return DayProblem.None;
        if (stored == null || stored.Value.Candles == 0)
            return DayProblem.Missing;
        DayTotal ours = stored.Value;
        if (ours.Volume <= 0)
            return DayProblem.Flat;
        // An exchange that gives the volume in the base has it turned into the quote with one price for the whole day, ours
        // is added up per minute. On a day from 3.80 down to 0.17 (HyperLiquid Spot TREAD/USDC 16-09-2026) those are
        // far apart without anything being wrong, so the range of the day widens the limits.
        double range = exchange.Low > 0 ? exchange.High / exchange.Low : 1;
        if (exchange.Volume >= SmallVolume && ours.Volume * range < exchange.Volume * LowestVolumePercentage / 100)
            return DayProblem.Volume;
        // Not the close: the daily close of Coinbase differs from the last of its own minutes (ARPA-USD 05-02-2026:
        // 0.0092 against 0.0094, all minutes the same as ours)
        if (Differs(ours.High, exchange.High) || Differs(ours.Low, exchange.Low))
            return DayProblem.Price;
        if (exchange.Volume >= SmallVolume && ours.Volume > exchange.Volume * range * HighestVolumePercentage / 100)
            return DayProblem.TooMuchVolume;
        return DayProblem.None;
    }


    private static bool Differs(double ours, double exchange)
        => Math.Abs(ours - exchange) > Math.Abs(exchange) * PriceTolerancePercentage / 100;


    /// <summary>
    /// The first day from which at most <see cref="LeftOutPercentage"/> of the coins still have a wrong day.
    /// </summary>
    /// <param name="wrongDays">Every coin that was checked, with its wrong days (empty when there are none)</param>
    /// <param name="mustBeRight">The coins that may never be left out (BTC and ETH)</param>
    /// <param name="from">The first day of the period</param>
    /// <param name="until">The day after the last one of the period</param>
    public static UsableResult Determine(IReadOnlyDictionary<string, List<DateTime>> wrongDays, IReadOnlySet<string> mustBeRight,
        DateTime from, DateTime until)
    {
        if (wrongDays.Count == 0)
            return new UsableResult();

        // The last wrong day of every coin: from the day after it on, the coin is right
        Dictionary<string, DateTime> last = [];
        foreach ((string name, List<DateTime> days) in wrongDays)
        {
            List<DateTime> inside = days.Where(d => d >= from && d < until).ToList();
            if (inside.Count > 0)
                last[name] = inside.Max();
        }

        int allowed = (int)(wrongDays.Count * LeftOutPercentage / 100);
        DateTime start = from;
        List<DateTime> newestFirst = last.Where(p => !mustBeRight.Contains(p.Key)).Select(p => p.Value).OrderDescending().ToList();
        if (newestFirst.Count > allowed)
            start = newestFirst[allowed].AddDays(1);
        foreach (string name in mustBeRight)
        {
            if (last.TryGetValue(name, out DateTime day) && day.AddDays(1) > start)
                start = day.AddDays(1);
        }

        return new UsableResult
        {
            From = start < until ? start : null,
            Usable = start <= from.AddDays(LatestStartDays) && start < until,
            Without = last.Where(p => p.Value >= start).Select(p => p.Key).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }
}
