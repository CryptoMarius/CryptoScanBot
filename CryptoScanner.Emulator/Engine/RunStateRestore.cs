using System.Globalization;
using System.Reflection;
using System.Text.Json;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

using Dapper;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Reads a state stored by <see cref="RunStateSnapshot"/> (format 2 or later) and puts it back in
/// place, so a run can go on from there: an extension to a later end date, or a run that crashed after
/// an interim state (12-12-2026).
/// <para>
/// The order matters and is the replay's: <see cref="RestoreAssets"/> takes the place of handing out
/// the start capital, the warmup follows, and only then <see cref="RestoreTrading"/> puts back the
/// positions, the pauses, the cooldowns and the waiting signals (a signal looks up its candle, which
/// the warmup loads). <see cref="DigestRowsOfClosedPositions"/> gives the run store the rows of the
/// positions that were already closed, from the digest on the run row.
/// </para>
/// <para>
/// What is not stored, and therefore starts fresh in an extension: the indicators, trend, zones,
/// barometer, market state and funding (a warmup rebuilds them from candles), and the state a strategy
/// plugin keeps of its own (IStrategyPlugin.ResetRunState). Whether that matters is what the test of
/// an extension against a run in one go shows.
/// </para>
/// </summary>
internal sealed class RunStateRestore : IDisposable
{
    private readonly JsonDocument document;
    private JsonElement Root => document.RootElement;

    /// <summary>The moment the state was taken: where the replay goes on.</summary>
    public DateTime Time { get; }

    /// <summary>True when the run ended on a Stop instead of at its end date.</summary>
    public bool Stopped { get; }

    /// <summary>The end date the run was going to (an interim state); null for a state taken at the end.</summary>
    public DateTime? Target { get; }

    /// <summary>
    /// The rules of the ZigZag the state was made with (ZigZagIndicator.RuleVersion); 1 for a state from
    /// before 31-12-2026, which does not say.
    /// </summary>
    public int ZigZagRules { get; }

    /// <summary>What the run store held besides the positions.</summary>
    public RunStore.State Store { get; }

    /// <summary>Per table the highest Id in the state; the counters of the run store go above it.</summary>
    public Dictionary<Type, long> HighestIds { get; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };


    private RunStateRestore(JsonDocument document)
    {
        this.document = document;
        int version = Root.TryGetProperty("v", out JsonElement v) ? v.GetInt32() : 0;
        if (version < 2)
            throw new InvalidOperationException(
                $"The stored state has format {version}; a run can only go on from format 2 (builds from 12-12-2026)");
        Time = Root.GetProperty("time").GetDateTime();
        Stopped = Root.TryGetProperty("stopped", out JsonElement stopped) && stopped.ValueKind == JsonValueKind.True;
        ZigZagRules = Root.TryGetProperty("zigZagRules", out JsonElement rules) && rules.ValueKind == JsonValueKind.Number
            ? rules.GetInt32() : 1;
        Target = Root.TryGetProperty("target", out JsonElement target) && target.ValueKind == JsonValueKind.String
            ? target.GetDateTime() : null;
        Store = Root.TryGetProperty("store", out JsonElement store) && store.ValueKind == JsonValueKind.Object
            ? store.Deserialize<RunStore.State>(JsonOptions) ?? throw new InvalidOperationException("The stored state has an empty run store")
            : throw new InvalidOperationException("The stored state has no run store (taken before 12-12-2026)");
    }


    /// <summary>The state as stored (packed or plain JSON).</summary>
    public static RunStateRestore Parse(string stored)
    {
        string json = PositionDigest.Unpack(stored) ?? throw new InvalidOperationException("The stored state is empty");
        return new RunStateRestore(JsonDocument.Parse(json));
    }


    /// <summary>The state stored on a run row, or null when the run has none.</summary>
    public static RunStateRestore? Load(CryptoDatabase database, int runId)
    {
        //string? stored = database.Connection.QueryFirstOrDefault<string?>(
        //    "select RunStateJson from EmulatorRun where Id = @runId", new { runId });
        string? stored = EmulatorRunStateTable.Load(database.Connection, runId);
        return string.IsNullOrEmpty(stored) ? null : Parse(stored);
    }


    public void Dispose() => document.Dispose();


    /// <summary>The paper balances, in place of the start capital.</summary>
    public void RestoreAssets(Core.Model.CryptoExchange exchange)
    {
        foreach (JsonElement item in Root.GetProperty("assets").EnumerateArray())
        {
            CryptoAsset asset = new();
            Assign(asset, item);
            exchange.Data.AssetList.TryAdd(asset.Name, asset);
            Highest(typeof(CryptoAsset), asset.Id);
        }
    }


    /// <summary>The coins that had their candles in memory; null for a state from before 30-12-2026 (then every coin had).</summary>
    public HashSet<string>? ActiveCoins()
    {
        if (!Root.TryGetProperty("activeCoins", out JsonElement coins) || coins.ValueKind != JsonValueKind.Array)
            return null;
        return [.. coins.EnumerateArray().Select(item => item.GetString() ?? "")];
    }


    /// <summary>The parked coins with the moment they left (minutes), the one that left first in front; empty for a state from before 31-12-2026.</summary>
    public List<KeyValuePair<string, uint>> ParkedCoins()
    {
        if (!Root.TryGetProperty("parkedCoins", out JsonElement coins) || coins.ValueKind != JsonValueKind.Array)
            return [];
        return coins.Deserialize<List<KeyValuePair<string, uint>>>(JsonOptions) ?? [];
    }


    /// <summary>The names of the coins the stored state holds a position in.</summary>
    public List<string> PositionSymbols()
    {
        return [.. Root.GetProperty("positions").EnumerateArray()
            .Select(item => item.GetProperty("symbol").GetString() ?? "")
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)];
    }


    /// <summary>
    /// The positions with their parts, steps, orders and trades, the pause rules, the cooldowns and the
    /// waiting signals. Returns the positions, for the run store.
    /// </summary>
    public List<CryptoPosition> RestoreTrading(Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols)
    {
        Dictionary<string, CryptoSymbol> byName = symbols.ToDictionary(s => s.Name, StringComparer.Ordinal);
        List<CryptoPosition> positions = [];

        foreach (JsonElement item in Root.GetProperty("positions").EnumerateArray())
        {
            string name = item.GetProperty("symbol").GetString() ?? "";
            if (!byName.TryGetValue(name, out CryptoSymbol? symbol))
                throw new InvalidOperationException($"Position of {name}: the symbol is not in this run");
            CryptoInterval interval = IntervalOf(item.GetProperty("interval"))
                ?? throw new InvalidOperationException($"Position of {name}: unknown interval");

            CryptoPosition position = new() { Exchange = exchange, Symbol = symbol, Interval = interval };
            Assign(position, item);
            position.ExchangeId = exchange.Id;
            position.SymbolId = symbol.Id;
            position.IntervalId = interval.Id;
            Highest(typeof(CryptoPosition), position.Id);

            CryptoPosition listed = PositionTools.AddPosition(position);
            if (!ReferenceEquals(listed, position))
                throw new InvalidOperationException($"Position {position.Id} of {name}: the position list already holds it");

            foreach (JsonElement partItem in item.GetProperty("parts").EnumerateArray())
            {
                CryptoPositionPart part = new() { Position = position, Exchange = exchange, Symbol = symbol };
                Assign(part, partItem);
                part.PositionId = position.Id;
                if (part.IntervalId.HasValue && GlobalData.IntervalListId.TryGetValue(part.IntervalId.Value, out CryptoInterval? partInterval))
                    part.Interval = partInterval;
                PositionTools.AddPositionPart(position, part);
                Highest(typeof(CryptoPositionPart), part.Id);

                foreach (JsonElement stepItem in partItem.GetProperty("steps").EnumerateArray())
                {
                    CryptoPositionStep step = new();
                    Assign(step, stepItem);
                    PositionTools.AddPositionPartStep(part, step);
                    Highest(typeof(CryptoPositionStep), step.Id);
                }
            }

            foreach (JsonElement orderItem in item.GetProperty("orders").EnumerateArray())
            {
                CryptoOrder order = new() { Exchange = exchange, Symbol = symbol };
                Assign(order, orderItem);
                order.ExchangeId = exchange.Id;
                order.SymbolId = symbol.Id;
                position.OrderList.AddOrder(order, false);
                Highest(typeof(CryptoOrder), order.Id);
            }

            foreach (JsonElement tradeItem in item.GetProperty("trades").EnumerateArray())
            {
                CryptoTrade trade = new() { Exchange = exchange, Symbol = symbol };
                Assign(trade, tradeItem);
                trade.ExchangeId = exchange.Id;
                trade.SymbolId = symbol.Id;
                position.TradeList.AddTrade(trade, false);
                Highest(typeof(CryptoTrade), trade.Id);
            }

            if (item.TryGetProperty("pendingDca", out JsonElement pending) && pending.ValueKind == JsonValueKind.Object
                && IntervalOf(pending.GetProperty("interval")) is CryptoInterval pendingInterval)
            {
                position.PendingDcaSignal = new PendingDcaRequest(pendingInterval,
                    pending.GetProperty("Strategy").ValueKind == JsonValueKind.String ? pending.GetProperty("Strategy").GetString() : null,
                    pending.GetProperty("DcaPrice").GetDecimal(),
                    pending.GetProperty("CandleCloseTime").GetDateTime());
            }
            positions.Add(position);
        }

        RestorePause(exchange.Data.PauseTradingLong, Root.GetProperty("pauseLong"));
        RestorePause(exchange.Data.PauseTradingShort, Root.GetProperty("pauseShort"));
        foreach (JsonElement item in Root.GetProperty("pauseBarometers").EnumerateArray())
        {
            string quote = item.GetProperty("quote").GetString() ?? "";
            if (!exchange.Data.QuoteDataList.TryGetValue(quote, out CryptoQuoteData? quoteData))
                continue;
            if (!Enum.TryParse(item.GetProperty("side").GetString(), out CryptoTradeSide side)
                || !quoteData.PauseBarometerList.TryGetValue(side, out CryptoPauseBarometer? pause))
                continue;
            pause.Calculated = NullableDate(item, "Calculated");
            pause.Until = NullableDate(item, "Until");
            pause.Text = item.TryGetProperty("Text", out JsonElement text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
        }

        foreach (JsonElement item in Root.GetProperty("cooldowns").EnumerateArray())
        {
            if (!byName.TryGetValue(item.GetProperty("symbol").GetString() ?? "", out CryptoSymbol? symbol))
                continue;
            symbol.LastTradeDate = NullableDate(item, "LastTradeDate");
            symbol.LastLossDate = NullableDate(item, "LastLossDate");
        }

        foreach (JsonElement item in Root.GetProperty("signals").EnumerateArray())
        {
            if (!byName.TryGetValue(item.GetProperty("symbol").GetString() ?? "", out CryptoSymbol? symbol)
                || IntervalOf(item.GetProperty("interval")) is not CryptoInterval interval)
                continue;
            CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval);
            CryptoSignal signal = new() { Exchange = exchange, Symbol = symbol, Interval = interval, Candle = null };
            Assign(signal, item);
            // The candle the signal was made on, which the warmup has loaded again
            if (symbolInterval.CandleList.TryGetValue(CandleTime.FromDateTime(signal.OpenDate), out CryptoCandle candle))
                signal.Candle = candle;
            symbolInterval.SignalList.Add(signal);
            Highest(typeof(CryptoSignal), signal.Id);
        }

        if (Root.TryGetProperty("createdSignalCount", out JsonElement created) && created.ValueKind == JsonValueKind.Number)
            GlobalData.CreatedSignalCount = created.GetInt32();

        return positions;
    }


    /// <summary>
    /// What runs over a longer period than the warmup reaches (format 3, 12-12-2026): the zones with the
    /// state of their calculation and the CHoCH events already fired on, the entry hours of the market
    /// exit, the entries of the last hour and the state of the strategy plugins. After the warmup and
    /// after the reset of the run state, before the first minute. A format 2 state has none of it; then
    /// nothing happens and the text says so.
    /// </summary>
    public string RestoreMemory(List<CryptoSymbol> symbols, int? runId)
    {
        if (!Root.TryGetProperty("symbolStates", out JsonElement symbolStates) || symbolStates.ValueKind != JsonValueKind.Array)
            return "zones, the market exit, the entry limit and the strategy plugins start empty (state taken before 12-12-2026 evening)";

        Dictionary<string, CryptoSymbol> byName = symbols.ToDictionary(s => s.Name, StringComparer.Ordinal);
        int zoneCount = 0, symbolCount = 0, zigZagCount = 0, zigZagRefused = 0;
        List<string> refusedReasons = [];
        // Per coin on every core (31-12-2026): nearly all the time goes into the ZigZag indicators, which
        // read and work out millions of candles again, 25 to 38 seconds per run one coin after the other.
        // A coin only touches its own data; what is counted over the coins follows below, in their order.
        List<(CryptoScanner.Core.Zones.SymbolRunState State, CryptoSymbol Symbol)> work = [];
        foreach (CryptoScanner.Core.Zones.SymbolRunState state in
            symbolStates.Deserialize<List<CryptoScanner.Core.Zones.SymbolRunState>>(JsonOptions) ?? [])
        {
            if (!byName.TryGetValue(state.Symbol, out CryptoSymbol? symbol))
                continue;
            work.Add((state, symbol));
        }

        // A coin twice in the state would be put back by two threads at once
        if (work.Select(w => w.Symbol).Distinct().Count() != work.Count)
            throw new InvalidOperationException("The stored state holds a coin twice");

        int[] zoneCounts = new int[work.Count];
        try
        {
            Parallel.For(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
            {
                (CryptoScanner.Core.Zones.SymbolRunState state, CryptoSymbol symbol) = work[i];
                //zoneCount += state.Restore(symbol, runId);
                // The trend and the zones of an interval read the same stretch: the database once per interval
                Dictionary<CryptoInterval, (CandleTime From, CandleTime To, List<CryptoCandle> Candles)> loaded = [];
                zoneCounts[i] = state.Restore(symbol, runId, (interval, from, to) => ZigZagCandles(symbol, interval, from, to, loaded));
            });
        }
        catch (AggregateException ex) when (ex.InnerException != null)
        {
            // The caller sees the error itself, as before
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }

        for (int i = 0; i < work.Count; i++)
        {
            CryptoScanner.Core.Zones.SymbolRunState state = work[i].State;
            zoneCount += zoneCounts[i];
            zigZagCount += state.RestoredZigZagCount;
            zigZagRefused += state.RefusedZigZagCount;
            refusedReasons.AddRange(state.RefusedZigZagReasons);
            symbolCount++;
            foreach (var interval in state.Intervals)
            {
                foreach (var zone in interval.Zones)
                    Highest(typeof(CryptoZone), zone.Id);
            }
        }

        // Why indicators were not put back, one line each, so a next difference can be traced
        // Other rules explain them all at once (31-12-2026), that would be thousands of lines per run
        bool otherRules = ZigZagRules != CryptoScanner.Core.Trend.ZigZagIndicator.RuleVersion;
        if (otherRules && refusedReasons.Count > 0)
            GlobalData.AddTextToLogTab($"{refusedReasons.Count} ZigZag indicator(s) not put back, they start from the warmup: "
                + "the rules of the ZigZag changed since the state was stored, and this run does not trade on them");
        foreach (string reason in otherRules ? [] : refusedReasons)
            GlobalData.AddTextToLogTab($"ZigZag not put back, starts from the warmup: {reason}");

        int hourCount = 0;
        if (Root.TryGetProperty("marketMove", out JsonElement marketMove) && marketMove.ValueKind == JsonValueKind.Array)
        {
            var quotes = marketMove.Deserialize<List<CryptoScanner.Core.Barometer.MarketMove.QuoteState>>(JsonOptions) ?? [];
            CryptoScanner.Core.Barometer.MarketMove.RestoreState(quotes);
            hourCount = quotes.Sum(q => q.EntryHours.Count + q.BtcEntryHours.Count);
        }

        int entryCount = 0;
        if (Root.TryGetProperty("recentEntries", out JsonElement recent) && recent.ValueKind == JsonValueKind.Object)
        {
            var entries = recent.Deserialize<Dictionary<string, List<DateTime>>>(JsonOptions) ?? [];
            CryptoScanner.Core.Signal.EntryFilters.RestoreRecentEntries(entries);
            entryCount = entries.Values.Sum(e => e.Count);
        }

        List<string> pluginNames = [];
        if (Root.TryGetProperty("plugins", out JsonElement plugins) && plugins.ValueKind == JsonValueKind.Object)
        {
            Dictionary<string, CryptoScanner.Core.Contracts.IStrategyPlugin> loaded = [];
            foreach (var plugin in CryptoScanner.Core.Contracts.PluginManager.LoadedPlugins.Values.Distinct())
                loaded[plugin.StrategyName] = plugin;
            foreach (JsonProperty item in plugins.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.String || !loaded.TryGetValue(item.Name, out var plugin))
                    continue;
                plugin.RestoreRunState(item.Value.GetString() ?? "");
                pluginNames.Add(item.Name);
            }
        }

        //return $"{zoneCount} zone(s) of {symbolCount} symbol(s), {hourCount} remembered entry hour(s) of the market exit, " +
        //    $"{entryCount} entry(ies) of the last hour, plugin state of {(pluginNames.Count == 0 ? "none" : string.Join(", ", pluginNames))}";
        return $"{zoneCount} zone(s) of {symbolCount} symbol(s), " +
            (zigZagCount > 0 ? $"{zigZagCount} ZigZag indicator(s) of the trend and the zones" : "the trend from the warmup (state taken before its ZigZag was stored)") +
            (zigZagRefused > 0 ? $" ({zigZagRefused} not put back: their candles are missing or differ, these start from the warmup)" : "") +
            $", {hourCount} remembered entry hour(s) of the market exit, " +
            $"{entryCount} entry(ies) of the last hour, plugin state of {(pluginNames.Count == 0 ? "none" : string.Join(", ", pluginNames))}";
    }


    /// <summary>
    /// The candles a stored ZigZag indicator is worked out from (it only holds their times): the ones in
    /// memory where the warmup loaded them, the older ones from the candle database the run read them
    /// from. ZigZagIndicator.LoadState checks the prices against its checksums.
    /// </summary>
    private static List<CryptoCandle> ZigZagCandles(CryptoSymbol symbol, CryptoInterval interval, CandleTime from, CandleTime to,
        Dictionary<CryptoInterval, (CandleTime From, CandleTime To, List<CryptoCandle> Candles)> loaded)
    {
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
        SortedDictionary<CandleTime, CryptoCandle> candles = [];
        bool memoryCoversStart = symbolInterval.CandleList.TryGetFirstCandle(out CryptoCandle first) && first.OpenTime <= from;
        if (!memoryCoversStart)
        {
            // Read once a stretch that covers this one (and the ones read before it) for the next indicator
            if (!loaded.TryGetValue(interval, out var known) || known.From > from || known.To < to)
            {
                CandleTime loadFrom = known.Candles != null && known.From < from ? known.From : from;
                CandleTime loadTo = known.Candles != null && known.To > to ? known.To : to;
                known = (loadFrom, loadTo, CandleSource.Load(symbol, interval, loadFrom, loadTo));
                loaded[interval] = known;
            }
            foreach (CryptoCandle candle in known.Candles)
            {
                if (candle.OpenTime >= from && candle.OpenTime <= to)
                    candles[candle.OpenTime] = candle;
            }
        }
        foreach (CryptoCandle candle in CryptoScanner.Core.Zones.SymbolRunState.CandlesInMemory(symbolInterval, from, to))
            candles[candle.OpenTime] = candle;
        return [.. candles.Values];
    }


    /// <summary>
    /// The rows of the closed positions of the digest on the run row, as they are stored: every row but
    /// those of the positions that come back from the state (still open, or closed in the last minute
    /// and not counted yet). A row is matched to a position on symbol, opening minute and side.
    /// </summary>
    public static List<string> DigestRowsOfClosedPositions(string? packedDigest, IReadOnlyList<CryptoPosition> positions)
    {
        List<string> rows = [];
        string? json = PositionDigest.Unpack(packedDigest);
        if (string.IsNullOrEmpty(json))
            return rows;

        using JsonDocument digest = JsonDocument.Parse(json);
        List<string> columns = digest.RootElement.GetProperty("cols").EnumerateArray().Select(c => c.GetString() ?? "").ToList();
        int sym = columns.IndexOf("sym"), side = columns.IndexOf("side"), open = columns.IndexOf("open");
        if (sym < 0 || side < 0 || open < 0)
            throw new InvalidOperationException("The digest on the run row has no sym, side or open column");

        // The positions that come back, counted per key: two positions of one coin can open in the same minute
        Dictionary<(long Sym, long Side, long Open), int> back = [];
        foreach (CryptoPosition position in positions)
        {
            var key = ((long)position.SymbolId, (long)(int)position.Side, (long)(position.CreateTime - CandleTime.Epoch).TotalMinutes);
            back[key] = back.GetValueOrDefault(key) + 1;
        }

        foreach (JsonElement row in digest.RootElement.GetProperty("rows").EnumerateArray())
        {
            var key = (row[sym].GetInt64(), row[side].GetInt64(), row[open].GetInt64());
            if (back.TryGetValue(key, out int count) && count > 0)
            {
                back[key] = count - 1;
                continue;
            }
            rows.Add(row.GetRawText());
        }

        int unmatched = back.Values.Sum();
        if (unmatched > 0)
            throw new InvalidOperationException($"{unmatched} position(s) of the stored state have no row in the digest on the run row");
        return rows;
    }


    private void Highest(Type type, long id)
    {
        if (id > HighestIds.GetValueOrDefault(type))
            HighestIds[type] = id;
    }


    private static CryptoInterval? IntervalOf(JsonElement name)
    {
        if (name.ValueKind != JsonValueKind.String)
            return null;
        return GlobalData.IntervalListPeriodName.TryGetValue(name.GetString() ?? "", out CryptoInterval? interval) ? interval : null;
    }


    private static DateTime? NullableDate(JsonElement item, string name) =>
        item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetDateTime() : null;


    private static void RestorePause(PauseTradingRule rule, JsonElement item)
    {
        rule.Clear();
        if (item.ValueKind != JsonValueKind.Object)
            return;
        rule.Calculated = NullableDate(item, "Calculated");
        rule.Until = NullableDate(item, "Until");
        rule.Text = item.TryGetProperty("Text", out JsonElement text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
    }


    /// <summary>
    /// Put the "row" and "mem" values of a stored object on <paramref name="entity"/>. A value whose
    /// property no longer exists (a later build) is skipped.
    /// </summary>
    internal static void Assign(object entity, JsonElement item)
    {
        foreach (string part in new[] { "row", "mem" })
        {
            if (!item.TryGetProperty(part, out JsonElement values) || values.ValueKind != JsonValueKind.Object)
                continue;
            foreach (JsonProperty value in values.EnumerateObject())
            {
                PropertyInfo? property = entity.GetType().GetProperty(value.Name, BindingFlags.Public | BindingFlags.Instance);
                if (property == null || property.SetMethod is not { IsPublic: true } || !RunStateSnapshot.IsPlainValue(property.PropertyType))
                    continue;
                property.SetValue(entity, Convert(value.Value, property.PropertyType));
            }
        }
    }


    private static object? Convert(JsonElement value, Type type)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t.IsEnum)
            return Enum.ToObject(t, value.GetInt64());
        if (t == typeof(string))
            return value.GetString();
        if (t == typeof(bool))
            return value.GetBoolean();
        if (t == typeof(decimal))
            return value.GetDecimal();
        if (t == typeof(double))
            return value.ValueKind == JsonValueKind.String ? double.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetDouble();
        if (t == typeof(float))
            return value.ValueKind == JsonValueKind.String ? float.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetSingle();
        if (t == typeof(DateTime))
            return value.GetDateTime();
        if (t == typeof(DateTimeOffset))
            return value.GetDateTimeOffset();
        if (t == typeof(TimeSpan))
            return TimeSpan.Parse(value.GetString()!, CultureInfo.InvariantCulture);
        if (t == typeof(Guid))
            return value.GetGuid();
        return value.Deserialize(t, JsonOptions);
    }
}
