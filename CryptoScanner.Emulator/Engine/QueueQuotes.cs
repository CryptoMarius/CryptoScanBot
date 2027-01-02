using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;

using System.Text.Json;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// The quote coins a queue entry runs on (<see cref="EmulatorQueueEntry.Quotes"/>), usually given by the
/// base configuration. Until 31-12-2026 the switch of the session decided (CryptoQuoteData.FetchCandles),
/// and since a run replays the whole exchange that put coins in a run nobody asked for: USDC was on in the
/// Binance session, without a minimum volume, and runs 3586-3594 got 15.767 positions on it.
/// </summary>
public static class QueueQuotes
{
    /// <summary>The quotes of the entry, else those of its base, else null (the session decides).</summary>
    public static List<string>? For(EmulatorQueueEntry entry) => entry.Quotes ?? entry.BaseEntry?.Quotes;


    /// <summary>
    /// Why the quotes of this entry cannot be used, or null when they can. Call it after
    /// <see cref="EmulatorQueueBase.Resolve"/>, the base may be the one that names them.
    /// </summary>
    public static string? Validate(EmulatorQueueEntry entry)
    {
        List<string>? quotes = For(entry);
        if (quotes == null)
            return null;
        if (quotes.Count == 0 || quotes.Any(string.IsNullOrWhiteSpace))
            return "\"Quotes\" has no quote coin or an empty name, for example: \"Quotes\": [\"USDT\"]";

        foreach (string quote in quotes)
        {
            if (!HasCoins(quote))
                return $"\"Quotes\": {GlobalData.ActiveExchange?.Name} has no active coins on {quote}";
        }

        // A quote without start capital opens nothing, and money on another quote is a typing error
        List<string>? funded;
        try
        {
            funded = FundedQuotes(entry) ?? FundedQuotes(entry.BaseEntry);
        }
        catch (JsonException ex)
        {
            return $"PaperAssetDefaults cannot be read: {ex.Message}";
        }
        if (funded == null)
            return null;
        List<string> missing = [.. quotes.Except(funded, StringComparer.OrdinalIgnoreCase)];
        if (missing.Count > 0)
            return $"\"Quotes\" names {string.Join(", ", missing)}, but PaperAssetDefaults has no start capital for it";
        List<string> extra = [.. funded.Except(quotes, StringComparer.OrdinalIgnoreCase)];
        if (extra.Count > 0)
            return $"PaperAssetDefaults has start capital in {string.Join(", ", extra)}, which is not in \"Quotes\"";
        return null;
    }


    /// <summary>
    /// Switches on the quotes of <paramref name="quotes"/> and every other one off.
    /// <see cref="QueueBaseline.Restore"/> puts the switches of the session back.
    /// </summary>
    public static void Apply(List<string>? quotes)
    {
        if (quotes == null)
            return;
        foreach (CryptoQuoteData quote in GlobalData.Settings.QuoteCoins.Values)
            quote.FetchCandles = quotes.Contains(quote.Name, StringComparer.OrdinalIgnoreCase);
    }


    private static bool HasCoins(string quote)
        => GlobalData.ActiveExchange is { } exchange && exchange.SymbolListName.Values.Any(s =>
            s.QuoteData != null && s.Status == 1 && !s.IsBarometerSymbol()
            && s.QuoteData.Name.Equals(quote, StringComparison.OrdinalIgnoreCase));


    /// <summary>The coins the entry itself gives start capital, or null when it does not say.</summary>
    private static List<string>? FundedQuotes(EmulatorQueueEntry? entry)
    {
        if (entry == null)
            return null;
        foreach (var (path, value) in entry.TradingOverrides)
        {
            if (!path.Equals(nameof(SettingsTrading.PaperAssetDefaults), StringComparison.OrdinalIgnoreCase))
                continue;
            List<CryptoPaperAssetDefault>? defaults = value.Deserialize<List<CryptoPaperAssetDefault>>(
                Core.Json.JsonTools.DeSerializerOptions);
            return [.. EmulatorStartCapital.Normalise(defaults ?? []).Select(d => d.Name)];
        }
        return null;
    }
}
