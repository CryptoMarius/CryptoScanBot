using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;

using Dapper;

using System.Text.Json;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Records the market state (<see cref="MarketState"/>) at every whole hour of a run, so the capital
/// tab can draw it under the capital line (CryptoEmulatorRun.MarketStateJson). Also for a run that
/// does not use the market state: the question "did this run trade in a weak market" is asked of
/// every run.
/// <para>
/// It cannot change what the trader sees. It is called after the trade half of the minute, with the
/// same moment the trader uses, so within an hour the trader always asked first; a value the trader
/// never asked for is computed from the same candles and volumes the trader would have read.
/// </para>
/// </summary>
internal sealed class MarketStateRecorder
{
    private readonly CryptoQuoteData quoteData;
    private readonly CryptoIntervalPeriod btcInterval;
    private readonly List<object?[]> rows = [];


    private MarketStateRecorder(CryptoQuoteData quoteData, CryptoIntervalPeriod btcInterval)
    {
        this.quoteData = quoteData;
        this.btcInterval = btcInterval;
    }


    /// <summary>
    /// A recorder for the quote of the run; null when no symbol of the run has a quote. The BTC
    /// interval is the one of a side that trades on the market state (the trader before the
    /// analysis, long before short), else the default of the long side.
    /// </summary>
    public static MarketStateRecorder? Create(List<CryptoSymbol> symbols)
    {
        CryptoQuoteData? quoteData = symbols.Select(symbol => symbol.QuoteData).FirstOrDefault(quote => quote != null);
        if (quoteData == null)
            return null;

        CryptoIntervalPeriod interval = CryptoIntervalPeriod.interval4h;
        SettingsCompiled? chosen = ActiveSettings().FirstOrDefault();
        if (chosen != null)
            interval = chosen.MarketStateInterval;
        else if (TradingConfig.Trading.TryGetValue(CryptoTradeSide.Long, out SettingsCompiled? longTrading))
            interval = longTrading.MarketStateInterval;
        return new MarketStateRecorder(quoteData, interval);
    }


    /// <summary>The compiled settings that switch the market state on, in order of preference.</summary>
    private static IEnumerable<SettingsCompiled> ActiveSettings()
    {
        foreach (var config in new[] { TradingConfig.Trading, TradingConfig.Signals })
        {
            foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
            {
                if (config.TryGetValue(side, out SettingsCompiled? settings) && settings.MarketStateActive)
                    yield return settings;
            }
        }
    }


    /// <summary>One value per whole hour; every other minute returns at once.</summary>
    public void RecordIfDue(CandleTime closeTime)
    {
        if (closeTime.Minutes % 60 != 0)
            return;

        MarketStateValue? value = MarketState.Calculate(quoteData, closeTime, btcInterval);
        if (value == null)
            return;
        rows.Add([closeTime.Minutes, Math.Round(value.Score, 1), Math.Round(value.BtcPart, 1),
            Math.Round(value.Breadth, 1), Math.Round(value.Market72h, 2)]);
    }


    /// <summary>The band a side may trade in, or null when the market state does not limit that side.</summary>
    private static decimal[]? Band(CryptoTradeSide side)
    {
        foreach (var config in new[] { TradingConfig.Trading, TradingConfig.Signals })
        {
            if (config.TryGetValue(side, out SettingsCompiled? settings) && settings.MarketStateActive)
                return [settings.MarketStateMinimum, settings.MarketStateMaximum];
        }
        return null;
    }


    /// <summary>The recorded series as stored on the run row (compressed), or null when nothing was recorded.</summary>
    public string? ToJson()
    {
        if (rows.Count == 0)
            return null;

        string interval = GlobalData.IntervalListPeriod.TryGetValue(btcInterval, out CryptoInterval? found) ? found.Name : btcInterval.ToString();
        string json = JsonSerializer.Serialize(new
        {
            v = 1,
            interval,
            @long = Band(CryptoTradeSide.Long),
            @short = Band(CryptoTradeSide.Short),
            cols = new[] { "time", "score", "btc", "breadth", "m72" },
            rows,
        });
        return PositionDigest.Pack(json);
    }


    /// <summary>
    /// Store the series on the run row. Only this column: the rest of the row is FinishRun's, which
    /// comes after this and reads the row fresh.
    /// </summary>
    public void Save(int runId)
    {
        string? json = ToJson();
        if (json == null)
            return;

        using var database = new CryptoDatabase();
        database.Open();
        database.Connection.Execute("update EmulatorRun set MarketStateJson = @json where Id = @runId", new { json, runId });
    }
}
