namespace CryptoScanner.CandleSync;

/// <summary>
/// The day of the week on which the candle file of an exchange gets its weekly VACUUM (since 10-12-2026).
/// <para>
/// Until then every file was due seven days after its last VACUUM, and as they had all been done in the same
/// night they stayed together: on 10-12-2026 the nightly sync spent 4 hours 11 minutes on nine VACUUMs one
/// after the other (Binance Spot, 40 GB, alone 76 minutes) and ran until the next afternoon. Now each file has
/// its own night, spread by size so that every night rewrites roughly the same number of gigabytes.
/// </para>
/// <para>
/// A night belongs to the evening it started: the sync starts at 23:00 and the VACUUM of a file comes after
/// that exchange is synced, often after midnight, so the day is taken 12 hours back. A file whose night was
/// missed (the VACUUM steps aside while an emulator or a scanner has the file open) is done on any night
/// once its last VACUUM is more than eight days ago, and is back on its own night the week after.
/// </para>
/// </summary>
internal static class VacuumSchedule
{
    /// <summary>The night of every exchange; one that is not listed gets a night from its name</summary>
    private static readonly Dictionary<string, DayOfWeek> Nights = new(StringComparer.OrdinalIgnoreCase)
    {
        // About 40 GB per night (sizes of 10-12-2026)
        ["Binance Spot"] = DayOfWeek.Monday,
        ["Binance Perpetual"] = DayOfWeek.Tuesday,
        ["Kucoin Spot"] = DayOfWeek.Wednesday,
        ["Kucoin Perpetual"] = DayOfWeek.Wednesday,
        ["Bybit Spot"] = DayOfWeek.Thursday,
        ["Bybit Perpetual"] = DayOfWeek.Thursday,
        ["BloFin Perpetual"] = DayOfWeek.Friday,
        ["Bitvavo Spot"] = DayOfWeek.Friday,
        ["Okx Spot"] = DayOfWeek.Friday,
        ["Okx Perpetual"] = DayOfWeek.Friday,
        ["Coinbase Spot"] = DayOfWeek.Saturday,
        ["Mexc Spot"] = DayOfWeek.Saturday,
        ["Mexc Perpetual"] = DayOfWeek.Saturday,
        ["HyperLiquid Spot"] = DayOfWeek.Sunday,
        ["HyperLiquid Perpetual"] = DayOfWeek.Sunday,
        ["Kraken Spot"] = DayOfWeek.Sunday,
        ["Kraken Perpetual"] = DayOfWeek.Sunday,
    };

    /// <summary>On its own night: a VACUUM that ran earlier the same night or the evening before does not count</summary>
    public static readonly TimeSpan OwnNightAge = TimeSpan.FromHours(20);

    /// <summary>On another night: only a file whose own night was missed</summary>
    public static readonly TimeSpan MissedAge = TimeSpan.FromDays(8);


    public static DayOfWeek NightOf(string exchangeName)
    {
        if (Nights.TryGetValue(exchangeName, out DayOfWeek night))
            return night;
        int sum = 0;
        foreach (char c in exchangeName.ToUpperInvariant())
            sum += c;
        return (DayOfWeek)(sum % 7);
    }


    /// <summary>The minimal age of the last VACUUM for <see cref="CryptoScanner.Core.Context.CandleDatabase.VacuumIfDue"/> at <paramref name="nowLocal"/></summary>
    public static TimeSpan MinimalAge(string exchangeName, DateTime nowLocal)
    {
        DayOfWeek tonight = nowLocal.AddHours(-12).DayOfWeek;
        if (tonight == NightOf(exchangeName))
            return OwnNightAge;
        else
            return MissedAge;
    }
}
