using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// The coins a run replays: always the whole exchange. There is no coin list in the run
/// configuration any more (29-12-2026); the minimum volume per quote coin decides during the run
/// which coins trade, minute by minute (CandleHelpers.CheckValidMinimalVolume), as in the scanner.
/// </summary>
internal static class RunSymbols
{
    /// <summary>
    /// Every active coin of <paramref name="exchange"/> on a quote coin that is switched on, without the
    /// barometer symbols ($BMP/$BMX). In ordinal order of the name, so the processing order of a run is
    /// the same on every machine.
    /// </summary>
    public static List<CryptoSymbol> WholeExchange(Core.Model.CryptoExchange? exchange)
    {
        if (exchange == null)
            return [];

        List<CryptoSymbol> symbols = [.. exchange.SymbolListName.Values.Where(s =>
            s.QuoteData != null && s.QuoteData.FetchCandles && s.Status == 1 && !s.IsBarometerSymbol())];
        symbols.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return symbols;
    }


    /// <summary>
    /// The coins of <paramref name="symbols"/> that have 1m candles in the store between
    /// <paramref name="from"/> and <paramref name="until"/> (inclusive), in the same order. A coin
    /// without any would only cost warmup and loading time, and it would count as a coin of the
    /// barometer while it cannot take part in it.
    /// </summary>
    public static List<CryptoSymbol> WithCandles(Core.Model.CryptoExchange exchange, IEnumerable<CryptoSymbol> symbols,
        CandleTime from, CandleTime until)
    {
        using CandleDatabase database = new(exchange);
        database.Open();
        return [.. symbols.Where(s => CandleDatabase.ReadCoverage(database.Connection, s, from, until) != null)];
    }


    /// <summary>
    /// The coins that can take part in the barometer somewhere between <paramref name="from"/> and
    /// <paramref name="until"/>, by name, with the moment of their first candle in the store. A coin
    /// takes part once its rolling 24 hour volume passes the entry threshold of
    /// <paramref name="minimalVolume"/> (CryptoSymbol.EnoughVolume); a coin that cannot have reached that
    /// anywhere in the period is left out (0 = every coin with candles).
    /// </summary>
    public static Dictionary<string, CandleTime> TakingPart(Core.Model.CryptoExchange exchange, IEnumerable<CryptoSymbol> symbols,
        CandleTime from, CandleTime until, double minimalVolume)
    {
        Dictionary<string, CandleTime> result = new(StringComparer.Ordinal);
        using CandleDatabase database = new(exchange);
        database.Open();
        foreach (CryptoSymbol symbol in symbols)
        {
            CandleCoverage? coverage = CandleDatabase.ReadCoverage(database.Connection, symbol, from, until);
            if (coverage is CandleCoverage c && c.VolumeLimit >= CryptoSymbol.VolumeThresholdEnterFactor * minimalVolume)
                result[symbol.Name] = c.FirstCandle;
        }
        return result;
    }
}
