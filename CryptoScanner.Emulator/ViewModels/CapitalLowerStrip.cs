using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Dapper;

using System.Text.Json;

namespace CryptoScanner.Emulator.ViewModels;

/// <summary>One choice of the figure drawn under the capital line, as the drop-down shows it.</summary>
public sealed record CapitalLowerFigure(BarometerGraphValue Value, string Name)
{
    public override string ToString() => Name;

    /// <summary>Whether the barometer interval drop-down means anything for this figure.</summary>
    public bool UsesInterval => BarometerCandleFields.UsesInterval(Value);
}


/// <summary>
/// The figure in the strip under the capital line of a run (07-12-2026): the market state or one of
/// its three parts, from the series the run stored itself (MarketStateJson), or a barometer figure of
/// one interval, from the barometer candles ($BMP/$BMX) the emulator keeps per coin list in the candle
/// store. One point per whole hour, the value a trader saw at that hour. Where the run had a
/// condition on the figure (the market state band, a barometer minimum or maximum of that interval),
/// the band of each side that traded is drawn with it.
/// </summary>
internal sealed class CapitalLowerStrip
{
    public string Title = "";
    public string AxisTitle = "";
    public List<(DateTime Time, double Value)> Points = [];
    public double? Minimum;
    public double? Maximum;
    public bool ZeroLine;
    public double? ReferenceLine;

    /// <summary>The band each side was allowed to trade in; null edges are open.</summary>
    public List<(CryptoTradeSide Side, double? Low, double? High)> Bands = [];

    /// <summary>Why nothing (or a doubtful line) is drawn; shown in the caption.</summary>
    public string? Note;


    /// <summary>The choices of the drop-down: the market state and its parts, then the barometer figures.</summary>
    public static readonly IReadOnlyList<CapitalLowerFigure> Figures =
    [
        Figure(BarometerGraphValue.MarketState),
        Figure(BarometerGraphValue.MarketStateBtc),
        Figure(BarometerGraphValue.MarketStateBreadth),
        Figure(BarometerGraphValue.MarketState72h),
        Figure(BarometerGraphValue.Average),
        Figure(BarometerGraphValue.Median),
        Figure(BarometerGraphValue.Rising),
        Figure(BarometerGraphValue.Spread),
        Figure(BarometerGraphValue.Movement),
        Figure(BarometerGraphValue.BitcoinVersusMarket),
    ];

    /// <summary>The intervals the emulator measures the barometer on (BarometerReplay.StoredOnSignal).</summary>
    public static readonly IReadOnlyList<string> Intervals = ["15m", "30m", "1h", "4h", "1d"];


    private static CapitalLowerFigure Figure(BarometerGraphValue value)
    {
        string name = BarometerCandleFields.GetName(value);
        return new CapitalLowerFigure(value, BarometerCandleFields.UsesInterval(value) ? "Barometer: " + name : name);
    }


    /// <summary>The strip for <paramref name="figure"/> of a run, or a strip with only a Note when it cannot be drawn.</summary>
    public static CapitalLowerStrip Load(int runId, CapitalLowerFigure figure, string intervalName)
    {
        try
        {
            return figure.UsesInterval ? LoadBarometer(runId, figure, intervalName) : LoadMarketState(runId, figure);
        }
        catch (Exception error)
        {
            return new CapitalLowerStrip { Note = $"{figure.Name}: failed to load ({error.Message})" };
        }
    }


    // The market state and its parts from the series the run stored (MarketStateRecorder)
    private static CapitalLowerStrip LoadMarketState(int runId, CapitalLowerFigure figure)
    {
        using var database = new CryptoDatabase();
        database.Open();
        string? json = PositionDigest.Unpack(CryptoScanner.Emulator.Engine.EmulatorDb.QueryRun<string?>(database, "select MarketStateJson", runId));
        if (string.IsNullOrEmpty(json))
            return new CapitalLowerStrip { Note = $"{figure.Name}: not stored for this run (a run from before 05-12-2026)" };

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string interval = root.TryGetProperty("interval", out JsonElement found) ? found.GetString() ?? "" : "";
        string column = figure.Value switch
        {
            BarometerGraphValue.MarketStateBtc => "btc",
            BarometerGraphValue.MarketStateBreadth => "breadth",
            BarometerGraphValue.MarketState72h => "m72",
            _ => "score",
        };

        CapitalLowerStrip strip = new()
        {
            Title = figure.Value == BarometerGraphValue.MarketState ? $"Market state ({interval} BTC)" : figure.Name,
            AxisTitle = "Market",
        };
        switch (figure.Value)
        {
            case BarometerGraphValue.MarketStateBreadth:
                strip.Minimum = 0;
                strip.Maximum = 100;
                strip.ReferenceLine = 50;
                break;
            case BarometerGraphValue.MarketState72h:
                strip.ZeroLine = true;
                break;
            default:
                strip.Minimum = -100;
                strip.Maximum = 100;
                strip.ZeroLine = true;
                break;
        }

        List<string> columns = root.GetProperty("cols").EnumerateArray().Select(c => c.GetString() ?? "").ToList();
        int time = columns.IndexOf("time"), value = columns.IndexOf(column);
        if (time < 0 || value < 0)
            return new CapitalLowerStrip { Note = $"{figure.Name}: not in the stored series of this run" };
        foreach (JsonElement row in root.GetProperty("rows").EnumerateArray())
            strip.Points.Add((CandleTime.Epoch.AddMinutes(row[time].GetInt64()), row[value].GetDouble()));

        // The band only belongs to the score itself
        if (figure.Value == BarometerGraphValue.MarketState)
        {
            foreach ((string name, CryptoTradeSide side) in new[] { ("long", CryptoTradeSide.Long), ("short", CryptoTradeSide.Short) })
            {
                if (root.TryGetProperty(name, out JsonElement band) && band.ValueKind == JsonValueKind.Array && band.GetArrayLength() == 2)
                    strip.Bands.Add((side, band[0].GetDouble(), band[1].GetDouble()));
            }
        }
        return strip;
    }


    // A barometer figure of one interval from the stored barometer candles
    private static CapitalLowerStrip LoadBarometer(int runId, CapitalLowerFigure figure, string intervalName)
    {
        string title = $"{figure.Name} {intervalName}";
        // Spelled out: CryptoExchange is also a namespace
        Core.Model.CryptoExchange? exchange = GlobalData.ActiveExchange;
        CryptoInterval? interval = GlobalData.IntervalList.FirstOrDefault(i => i.Name == intervalName);
        if (exchange == null || interval == null)
            return new CapitalLowerStrip { Note = $"{title}: no exchange or interval loaded" };

        using var database = new CryptoDatabase();
        database.Open();
        var run = CryptoScanner.Emulator.Engine.EmulatorDb.QueryRun<(DateTime FromDate, DateTime ToDate, string? Settings, string? Digest)>(database, "select FromDate, ToDate, SettingsJson, PositionDigestJson", runId);
        List<(int Symbol, int Side, uint Open, double? Baro1h)> positions = ReadPositions(run.Digest);
        if (positions.Count == 0)
            return new CapitalLowerStrip { Note = $"{title}: the run has no positions to find its quote coin from" };

        // The series the run stored itself since 07-12-2026 (MarketStateRecorder): what the trader saw,
        // whatever later runs did to the barometer candles of the candle store
        CapitalLowerStrip? stored = LoadStoredBarometer(runId, figure, intervalName, title);
        if (stored != null)
        {
            FinishBarometer(stored, figure, run.Settings, intervalName, positions);
            return stored;
        }

        // The quote coin of the run, from the coins it traded
        string? quote = positions.Select(p => exchange.SymbolListId.TryGetValue(p.Symbol, out CryptoSymbol? s) ? s.QuoteData?.Name : null)
            .FirstOrDefault(name => name != null);
        if (quote == null)
            return new CapitalLowerStrip { Note = $"{title}: the quote coin of the run is unknown" };

        string prefix = BarometerCandleFields.GetSymbolName(figure.Value);
        if (!exchange.TryGetSymbolByPair(prefix + quote, out CryptoSymbol? barometer)
            || !exchange.TryGetSymbolByPair(Core.Const.Constants.SymbolNameBarometerPrice + quote, out CryptoSymbol? price)
            || !GlobalData.IntervalListPeriod.TryGetValue(CryptoIntervalPeriod.interval1h, out CryptoInterval? hour))
            return new CapitalLowerStrip { Note = $"{title}: no barometer symbol for {quote}" };

        uint from = CandleTime.FromDateTime(DateTime.SpecifyKind(run.FromDate, DateTimeKind.Utc)).Minutes;
        uint to = CandleTime.FromDateTime(DateTime.SpecifyKind(run.ToDate, DateTimeKind.Utc)).Minutes;

        CapitalLowerStrip strip = new() { Title = title, AxisTitle = "Barometer" };
        using (CandleDatabase candles = new(exchange))
        {
            candles.Open();
            foreach (CryptoCandle candle in CandleDatabase.LoadStoredCandlesInRange(candles.Connection, barometer, interval, from, to, 60))
            {
                // The last minute of the hour: the value at the whole hour that closes it
                DateTime time = CandleTime.Epoch.AddMinutes(candle.OpenTime.Minutes + 1);
                strip.Points.Add((time, (double)BarometerCandleFields.Read(candle, figure.Value)));
            }

            // The stored series is measured once per coin list and volume threshold, and a later run
            // over other coins or another threshold measures it again. Whether it is still the series
            // this run traded on: the 1h barometer each position stored at its entry has to match it.
            // Since 29-12-2026 every run replays the whole exchange, so this mostly concerns older runs
            // on a coin list (see BarometerSeriesMarker).
            (int checkedCount, int equal) = CheckAgainstPositions(candles, price, hour, positions);
            if (checkedCount > 0 && equal < 0.9 * checkedCount)
                strip.Note = $"{title}: the stored barometer series does not belong to this run (1h value equal for {equal} of "
                    + $"{checkedCount} positions); a later run over other coins or another volume threshold measured it again";
        }
        if (strip.Points.Count == 0)
            return new CapitalLowerStrip { Note = $"{title}: no barometer candles stored for this period" };

        FinishBarometer(strip, figure, run.Settings, intervalName, positions);
        return strip;
    }


    /// <summary>The scale, reference line and bands of a barometer strip, wherever its points came from.</summary>
    private static void FinishBarometer(CapitalLowerStrip strip, CapitalLowerFigure figure, string? settingsJson, string intervalName,
        List<(int Symbol, int Side, uint Open, double? Baro1h)> positions)
    {
        switch (figure.Value)
        {
            case BarometerGraphValue.Rising:
                strip.Minimum = 0;
                strip.Maximum = 100;
                strip.ReferenceLine = 50;
                break;
            case BarometerGraphValue.Spread:
            case BarometerGraphValue.Movement:
                strip.Minimum = 0;
                break;
            default:
                strip.ZeroLine = true;
                break;
        }

        // The barometer conditions of the run test the average of an interval
        if (figure.Value == BarometerGraphValue.Average)
            AddBarometerBands(strip, settingsJson, intervalName, positions);
    }


    /// <summary>
    /// The barometer figure from the series the run stored with its market state (v 2 and later), or
    /// null for an older run, which then falls back to the barometer candles of the candle store.
    /// </summary>
    private static CapitalLowerStrip? LoadStoredBarometer(int runId, CapitalLowerFigure figure, string intervalName, string title)
    {
        using var database = new CryptoDatabase();
        database.Open();
        string? json = PositionDigest.Unpack(CryptoScanner.Emulator.Engine.EmulatorDb.QueryRun<string?>(database, "select MarketStateJson", runId));
        if (string.IsNullOrEmpty(json))
            return null;

        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("barometer", out JsonElement barometer) || barometer.ValueKind != JsonValueKind.Object)
            return null;
        List<string> columns = barometer.GetProperty("cols").EnumerateArray().Select(c => c.GetString() ?? "").ToList();
        int time = columns.IndexOf("time");
        int value = columns.IndexOf(Engine.MarketStateRecorder.BarometerColumn(intervalName, figure.Value));
        if (time < 0 || value < 0)
            return null;

        CapitalLowerStrip strip = new() { Title = title, AxisTitle = "Barometer" };
        foreach (JsonElement row in barometer.GetProperty("rows").EnumerateArray())
        {
            if (row.GetArrayLength() > value && row[value].ValueKind == JsonValueKind.Number)
                strip.Points.Add((CandleTime.Epoch.AddMinutes(row[time].GetInt64()), row[value].GetDouble()));
        }
        return strip.Points.Count > 0 ? strip : null;
    }


    // sym, side, open and the 1h barometer at the entry of every position in the digest
    private static List<(int Symbol, int Side, uint Open, double? Baro1h)> ReadPositions(string? digest)
    {
        List<(int, int, uint, double?)> result = [];
        string? json = PositionDigest.Unpack(digest);
        if (string.IsNullOrEmpty(json))
            return result;

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        List<string> columns = root.GetProperty("cols").EnumerateArray().Select(c => c.GetString() ?? "").ToList();
        int sym = columns.IndexOf("sym"), side = columns.IndexOf("side"), open = columns.IndexOf("open"), baro = columns.IndexOf("baro1h");
        if (sym < 0 || side < 0 || open < 0)
            return result;
        foreach (JsonElement row in root.GetProperty("rows").EnumerateArray())
        {
            double? baro1h = baro >= 0 && row.GetArrayLength() > baro && row[baro].ValueKind == JsonValueKind.Number ? row[baro].GetDouble() : null;
            result.Add((row[sym].GetInt32(), row[side].GetInt32(), (uint)row[open].GetInt64(), baro1h));
        }
        return result;
    }


    /// <summary>
    /// How many of a spread sample of positions find their stored 1h barometer back in the series, at
    /// the minute of the entry or the one before it (the trader reads the minute before).
    /// </summary>
    private static (int Checked, int Equal) CheckAgainstPositions(CandleDatabase candles, CryptoSymbol price, CryptoInterval hour,
        List<(int Symbol, int Side, uint Open, double? Baro1h)> positions)
    {
        var withValue = positions.Where(p => p.Baro1h.HasValue).ToList();
        if (withValue.Count == 0)
            return (0, 0);
        int step = Math.Max(1, withValue.Count / 40);
        int checkedCount = 0, equal = 0;
        for (int i = 0; i < withValue.Count; i += step)
        {
            var position = withValue[i];
            List<CryptoCandle> found = CandleDatabase.LoadStoredCandlesInRange(candles.Connection, price, hour,
                position.Open - 2, position.Open);
            if (found.Count == 0)
                continue;
            checkedCount++;
            if (found.Exists(c => Math.Abs((double)BarometerCandleFields.Read(c, BarometerGraphValue.Average) - position.Baro1h!.Value) < 0.006))
                equal++;
        }
        return (checkedCount, equal);
    }


    /// <summary>
    /// The barometer minimum and maximum of <paramref name="intervalName"/> per side that traded, the
    /// trader settings before the signal settings (the same order MarketStateRecorder takes).
    /// ±999 is the open end of a condition.
    /// </summary>
    private static void AddBarometerBands(CapitalLowerStrip strip, string? settingsJson, string intervalName,
        List<(int Symbol, int Side, uint Open, double? Baro1h)> positions)
    {
        if (string.IsNullOrEmpty(settingsJson))
            return;
        using JsonDocument document = JsonDocument.Parse(settingsJson);
        JsonElement root = document.RootElement;
        foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
        {
            if (!positions.Exists(p => p.Side == (int)side))
                continue;
            foreach (string part in new[] { "Trading", "Signal" })
            {
                if (!root.TryGetProperty(part, out JsonElement settings)
                    || !settings.TryGetProperty(side.ToString(), out JsonElement sideSettings)
                    || !sideSettings.TryGetProperty("Barometer", out JsonElement barometer)
                    || !barometer.TryGetProperty("List", out JsonElement list)
                    || list.ValueKind != JsonValueKind.Object || !list.EnumerateObject().Any())
                    continue;
                if (list.TryGetProperty(intervalName, out JsonElement range)
                    && range.TryGetProperty("Item1", out JsonElement low) && range.TryGetProperty("Item2", out JsonElement high))
                {
                    double lo = low.GetDouble(), hi = high.GetDouble();
                    strip.Bands.Add((side, lo <= -999 ? null : lo, hi >= 999 ? null : hi));
                }
                // The first part that has conditions decides, as for the market state
                break;
            }
        }
    }


    /// <summary>
    /// The close of BTC against the quote coin of the run at every whole hour of the run period, from
    /// the 1h candles of the candle store (07-12-2026), to lay over the capital line. Name is the
    /// symbol for the legend; Note says why the list is empty.
    /// </summary>
    public static (List<(DateTime Time, double Close)> Points, string Name, string? Note) LoadBtcPrice(int runId)
    {
        List<(DateTime Time, double Close)> points = [];
        // Spelled out: CryptoExchange is also a namespace
        Core.Model.CryptoExchange? exchange = GlobalData.ActiveExchange;
        if (exchange == null || !GlobalData.IntervalListPeriod.TryGetValue(CryptoIntervalPeriod.interval1h, out CryptoInterval? hour))
            return (points, "BTC", "BTC price: no exchange loaded");

        using var database = new CryptoDatabase();
        database.Open();
        var run = CryptoScanner.Emulator.Engine.EmulatorDb.QueryRun<(DateTime FromDate, DateTime ToDate, string? Digest)>(database, "select FromDate, ToDate, PositionDigestJson", runId);

        // The quote coin of the run, from the coins it traded; USDT when it has no positions
        string quote = ReadPositions(run.Digest)
            .Select(p => exchange.SymbolListId.TryGetValue(p.Symbol, out CryptoSymbol? s) ? s.QuoteData?.Name : null)
            .FirstOrDefault(name => name != null) ?? "USDT";
        if (!exchange.TryGetSymbolByPair("BTC" + quote, out CryptoSymbol? btc))
            return (points, "BTC" + quote, $"BTC price: no BTC{quote} symbol on this exchange");

        uint from = CandleTime.FromDateTime(DateTime.SpecifyKind(run.FromDate, DateTimeKind.Utc)).Minutes;
        uint to = CandleTime.FromDateTime(DateTime.SpecifyKind(run.ToDate, DateTimeKind.Utc)).Minutes;
        using (CandleDatabase candles = new(exchange))
        {
            candles.Open();
            foreach (CryptoCandle candle in CandleDatabase.LoadStoredCandlesInRange(candles.Connection, btc, hour, from, to))
            {
                // The close of the hour belongs to the whole hour that ends it
                DateTime time = CandleTime.Epoch.AddMinutes(candle.OpenTime.Minutes + hour.Duration);
                points.Add((time, (double)candle.Close));
            }
        }
        return (points, btc.Name, points.Count == 0 ? $"BTC price: no 1h candles of {btc.Name} stored for this period" : null);
    }
}
