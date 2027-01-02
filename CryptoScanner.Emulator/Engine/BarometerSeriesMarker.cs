using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

using System.Globalization;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// What the stored barometer series ($BMP/$BMX candles) of a quote coin was measured over. It is kept
/// in the Meta table of the candle store and decides whether the stored minutes may be read back.
/// <para>
/// Until 29-12-2026 this was the exact coin list of the run, and any other list meant measuring the
/// whole series again. A run now always replays the whole exchange, so that list would change with
/// every listing and delisting while the measured minutes stay right: a coin that was listed later has
/// no candle in them, and a coin that has gone since was part of the market at the time. The one thing
/// that does make a stored minute wrong is a coin that took no part because its candles were not in
/// the store yet. So the marker holds the coins that could take part, with their first candle, and the
/// period that was measured (<see cref="FindUnmeasuredCoin"/>).
/// </para>
/// <para>
/// It says that the stored minutes are RIGHT, not that they are all there. A minute without a candle is
/// measured and added by the run that needs it (BarometerReplay.Execute), so a stopped run or a run
/// over another period leaves nothing behind that has to be done again.
/// </para>
/// </summary>
internal sealed class BarometerSeriesMarker
{
    private const string IdPart = ";id=";

    /// <summary>The settings the series depends on, see <see cref="SettingsFor"/>.</summary>
    public required string Settings { get; init; }

    /// <summary>
    /// Made when a series is started from scratch and kept while it grows. A run compares it before it
    /// reads or writes minutes, so it notices that another emulator started the series again meanwhile.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>First minute of the measured period.</summary>
    public required CandleTime From { get; init; }

    /// <summary>Last minute of the measured period.</summary>
    public required CandleTime Until { get; init; }

    /// <summary>The coins that could take part, with the first candle they had when they were measured.</summary>
    public required Dictionary<string, CandleTime> Coins { get; init; }


    /// <summary>
    /// The settings that change the outcome over the same candles: the volume threshold that decides
    /// which coins take part at each moment (a run with 0 instead of 15 million measures another market,
    /// 02-09-2026), how that volume is taken (rolling 24 hours since 06-12-2026), the candle depth behind
    /// the ZigZag of the market trend (13-12-2026) and the trend settings when they are not the defaults.
    /// </summary>
    public static string SettingsFor(CryptoQuoteData quoteData)
    {
        return string.Create(CultureInfo.InvariantCulture,
            $"volume={quoteData.MinimalVolume};volume24=rolling;depth={CandleTools.CandleCountFetch};{BarometerReplay.TrendMarkerPart()}").TrimEnd(';');
    }


    /// <summary>
    /// The first coin that makes the stored minutes wrong, or null when they are right.
    /// <paramref name="takingPart"/> holds the coins that can take part between <see cref="From"/> and
    /// <see cref="Until"/> with the candles that are in the store now (RunSymbols.TakingPart). A coin
    /// counts when it was not measured at all, or when its candles now start earlier inside the period.
    /// </summary>
    public string? FindUnmeasuredCoin(IReadOnlyDictionary<string, CandleTime> takingPart)
    {
        foreach ((string name, CandleTime firstCandle) in takingPart.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (!Coins.TryGetValue(name, out CandleTime measuredFrom))
                return name;
            if (Latest(firstCandle, From) < Latest(measuredFrom, From))
                return name;
        }
        return null;
    }


    /// <summary>
    /// The marker for the same series after a run over another period adds its minutes: the widest
    /// period, and the coins that can take part in it.
    /// </summary>
    public BarometerSeriesMarker Extend(CandleTime from, CandleTime until, IReadOnlyDictionary<string, CandleTime> takingPart)
    {
        Dictionary<string, CandleTime> coins = new(Coins, StringComparer.Ordinal);
        foreach ((string name, CandleTime firstCandle) in takingPart)
        {
            if (!coins.TryGetValue(name, out CandleTime known) || firstCandle < known)
                coins[name] = firstCandle;
        }
        return new BarometerSeriesMarker
        {
            Settings = Settings,
            Id = Id,
            From = from < From ? from : From,
            Until = Latest(until, Until),
            Coins = coins,
        };
    }


    private static CandleTime Latest(CandleTime a, CandleTime b)
    {
        return a > b ? a : b;
    }


    public override string ToString()
    {
        IEnumerable<string> coins = Coins.OrderBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Key}@{c.Value.Minutes}"));
        return string.Create(CultureInfo.InvariantCulture,
            $"{Settings}{IdPart}{Id};from={From.Minutes};until={Until.Minutes};coins={string.Join(",", coins)}");
    }


    /// <summary>
    /// Reads a marker back; null when there is none or when it cannot be read, which includes every
    /// marker from before 29-12-2026. Null means measuring again, and that is always right.
    /// </summary>
    public static BarometerSeriesMarker? Parse(string? text)
    {
        if (text == null)
            return null;
        int split = text.IndexOf(IdPart, StringComparison.Ordinal);
        if (split < 0)
            return null;

        Dictionary<string, string> parts = new(StringComparer.Ordinal);
        foreach (string part in text[(split + 1)..].Split(';'))
        {
            int equals = part.IndexOf('=');
            if (equals > 0)
                parts[part[..equals]] = part[(equals + 1)..];
        }

        if (!parts.TryGetValue("id", out string? id) || !parts.TryGetValue("coins", out string? coinText)
            || !TryReadMinutes(parts.GetValueOrDefault("from"), out CandleTime from)
            || !TryReadMinutes(parts.GetValueOrDefault("until"), out CandleTime until))
            return null;

        Dictionary<string, CandleTime> coins = new(StringComparer.Ordinal);
        foreach (string coin in coinText.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int at = coin.LastIndexOf('@');
            if (at <= 0 || !TryReadMinutes(coin[(at + 1)..], out CandleTime first))
                return null;
            coins[coin[..at]] = first;
        }

        return new BarometerSeriesMarker { Settings = text[..split], Id = id, From = from, Until = until, Coins = coins };
    }


    private static bool TryReadMinutes(string? text, out CandleTime time)
    {
        bool read = uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint minutes);
        time = new CandleTime(minutes);
        return read;
    }
}
