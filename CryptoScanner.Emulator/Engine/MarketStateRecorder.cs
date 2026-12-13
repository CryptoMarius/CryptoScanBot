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
    // Spelled out: CryptoExchange is also a namespace
    private readonly Core.Model.CryptoExchange exchange;
    private readonly CryptoIntervalPeriod btcInterval;
    private readonly List<object?[]> rows = [];

    // The barometer figures per whole hour (07-12-2026): every figure the strip under the capital
    // line can show, on every interval the emulator measures, as the trader saw them. Before, that
    // strip read the barometer candles of the candle store, which a later run over other coins or
    // another volume threshold measures again and overwrites.
    private static readonly (CryptoIntervalPeriod Period, string Name)[] BarometerIntervals =
    [
        (CryptoIntervalPeriod.interval15m, "15m"),
        (CryptoIntervalPeriod.interval30m, "30m"),
        (CryptoIntervalPeriod.interval1h, "1h"),
        (CryptoIntervalPeriod.interval4h, "4h"),
        (CryptoIntervalPeriod.interval1d, "1d"),
    ];
    private static readonly BarometerGraphValue[] BarometerFigures =
    [
        BarometerGraphValue.Average,
        BarometerGraphValue.Median,
        BarometerGraphValue.Rising,
        BarometerGraphValue.Spread,
        BarometerGraphValue.Movement,
        BarometerGraphValue.BitcoinVersusMarket,
    ];
    private readonly List<object?[]> barometerRows = [];
    private bool barometerSeen;


    private MarketStateRecorder(Core.Model.CryptoExchange exchange, CryptoQuoteData quoteData, CryptoIntervalPeriod btcInterval)
    {
        this.exchange = exchange;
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
        Core.Model.CryptoExchange? exchange = symbols.Select(symbol => symbol.Exchange).FirstOrDefault(found => found != null) ?? GlobalData.ActiveExchange;
        if (exchange == null)
            return null;

        CryptoIntervalPeriod interval = CryptoIntervalPeriod.interval4h;
        SettingsCompiled? chosen = ActiveSettings().FirstOrDefault();
        if (chosen != null)
            interval = chosen.MarketStateInterval;
        else if (TradingConfig.Trading.TryGetValue(CryptoTradeSide.Long, out SettingsCompiled? longTrading))
            interval = longTrading.MarketStateInterval;
        return new MarketStateRecorder(exchange, quoteData, interval);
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

        RecordBarometer(closeTime);

        MarketStateValue? value = MarketState.Calculate(quoteData, closeTime, btcInterval);
        if (value == null)
            return;
        rows.Add([closeTime.Minutes, Math.Round(value.Score, 1), Math.Round(value.BtcPart, 1),
            Math.Round(value.Breadth, 1), Math.Round(value.Market72h, 2)]);
    }


    /// <summary>
    /// The barometer figures of this hour from the measurement in memory, which BarometerReplay filled
    /// for the minute that just closed (measured, or read back from a stored series). A figure that was
    /// not measured stays null.
    /// </summary>
    private void RecordBarometer(CandleTime closeTime)
    {
        object?[] row = new object?[1 + BarometerIntervals.Length * BarometerFigures.Length];
        row[0] = closeTime.Minutes;
        int index = 1;
        bool any = false;
        foreach ((CryptoIntervalPeriod period, _) in BarometerIntervals)
        {
            CryptoBarometerData data = exchange.Data.GetBarometer(quoteData.Name, period);
            // Only a measurement of the minute before this hour, not one left over from earlier
            bool current = data.PriceDateTime.HasValue && data.PriceDateTime.Value.Minutes + 1 >= closeTime.Minutes;
            foreach (BarometerGraphValue figure in BarometerFigures)
            {
                decimal? value = !current ? null : figure switch
                {
                    BarometerGraphValue.Average => data.PriceBarometer,
                    BarometerGraphValue.Median => data.PriceMedian,
                    BarometerGraphValue.Rising => data.PricePercentageRising,
                    BarometerGraphValue.Spread => data.PriceSpread,
                    BarometerGraphValue.Movement => data.PriceMovement,
                    BarometerGraphValue.BitcoinVersusMarket => data.PriceBitcoinVersusMarket,
                    _ => null,
                };
                if (value.HasValue)
                {
                    row[index] = Math.Round(value.Value, 3);
                    any = true;
                }
                index++;
            }
        }
        if (!any)
            return;
        barometerSeen = true;
        barometerRows.Add(row);
    }


    /// <summary>
    /// The hours a run recorded before <paramref name="before"/>, from the series on its run row, so a
    /// run that goes on from a stored state keeps them (12-12-2026). The hour that closes exactly at
    /// <paramref name="before"/> belongs to the period before as well: it is recorded with its last minute.
    /// </summary>
    public void Seed(string? stored, CandleTime before)
    {
        string? json = PositionDigest.Unpack(stored);
        if (string.IsNullOrEmpty(json))
            return;
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("rows", out JsonElement stateRows) && stateRows.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement row in stateRows.EnumerateArray())
            {
                //if (row[0].GetInt64() < before.Minutes)
                // Up to and including the hour that closed at the boundary: the period before recorded it
                // with its last minute, and this period starts one minute later, so with "<" that hour
                // went missing at every extension (38 hours on a run extended weekly, 12-12-2026)
                if (row[0].GetInt64() <= before.Minutes)
                    rows.Add(row.EnumerateArray().Select(value => (object?)value.Clone()).ToArray());
            }
        }
        if (root.TryGetProperty("barometer", out JsonElement barometer) && barometer.ValueKind == JsonValueKind.Object
            && barometer.TryGetProperty("rows", out JsonElement figureRows))
        {
            foreach (JsonElement row in figureRows.EnumerateArray())
            {
                //if (row[0].GetInt64() < before.Minutes)
                if (row[0].GetInt64() <= before.Minutes)
                {
                    barometerRows.Add(row.EnumerateArray().Select(value => (object?)value.Clone()).ToArray());
                    barometerSeen = true;
                }
            }
        }
    }


    /// <summary>The column name of a stored barometer figure: interval and figure, "4h.Average".</summary>
    public static string BarometerColumn(string intervalName, BarometerGraphValue figure) => $"{intervalName}.{figure}";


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
        //if (rows.Count == 0)
        //    return null;
        if (rows.Count == 0 && !barometerSeen)
            return null;

        string interval = GlobalData.IntervalListPeriod.TryGetValue(btcInterval, out CryptoInterval? found) ? found.Name : btcInterval.ToString();
        string json = JsonSerializer.Serialize(new
        {
            // v 2: the barometer figures per hour as well (07-12-2026)
            v = 2,
            interval,
            @long = Band(CryptoTradeSide.Long),
            @short = Band(CryptoTradeSide.Short),
            cols = new[] { "time", "score", "btc", "breadth", "m72" },
            rows,
            barometer = barometerSeen ? new
            {
                cols = new[] { "time" }.Concat(BarometerIntervals.SelectMany(i => BarometerFigures.Select(f => BarometerColumn(i.Name, f)))),
                rows = barometerRows,
            } : null,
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
