using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

using Dapper;

using Dapper.Contrib.Extensions;

using System.Reflection;
using System.Text.Json;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// The state of an emulator run at its end, stored in the column EmulatorRun.RunStateJson (database
/// version 120), so the run can later be EXTENDED with a new period instead of being replayed from
/// its start. The list of what a run carries is the list ReplayRunner.ResetRunState clears:
/// <list type="bullet">
/// <item>the open positions with their parts, steps, orders and trades;</item>
/// <item>the paper balances;</item>
/// <item>the pause rules per side and the pause-barometer timers per quote;</item>
/// <item>the cooldown dates per symbol (LastTradeDate, LastLossDate);</item>
/// <item>the signals still waiting in the signal list of every interval.</item>
/// </list>
/// What a fresh warmup rebuilds from candles (indicators, trend, zones, barometer, market state,
/// funding) is not stored. The state a strategy plugin keeps of its own (IStrategyPlugin.ResetRunState)
/// is not stored yet either: the plugins have no way to hand it over.
/// <para>
/// Write-only for now: nothing reads it, so it cannot change what a run does. It only reads objects the
/// replay is done with, after the last minute was traded.
/// </para>
/// <para>
/// Since 12-12-2026 (format 2) it is read back: <see cref="Restore"/> puts the state in place again to
/// EXTEND a run, or to resume a run after a crash past an interim state. Format 2 also holds what the
/// run store keeps besides the positions (the tally of the closed positions without its digest rows,
/// the capital line, the bookings, the number of signals; RunStore.State) and the end date the run
/// was going to (an interim state is taken before it).
/// </para>
/// <para>
/// Since 12-12-2026 (format 3) also the state that runs over a longer period than the candles of a
/// warmup reach: the zones with the state of their calculation and the CHoCH events already fired on
/// (SymbolRunState), the entry hours the market exit remembers (MarketMove), the entries of the last hour
/// (EntryFilters) and what every strategy plugin carries (IStrategyPlugin.CaptureRunState).
/// </para>
/// <para>
/// Every object is written as two dictionaries: "row" = the columns the database would hold (every
/// public property with a setter that is not [Computed]), and "mem" = the [Computed] properties of a
/// plain value type (TakeProfitMoves, ExitRequested, DelayUntil, ...), the state that lives in memory
/// only. Navigation properties (Exchange, Symbol, Position) and collections are left out; the children
/// that matter are written as lists of their own.
/// </para>
/// </summary>
internal static class RunStateSnapshot
{
    /// <summary>Format version of the JSON; raised when the layout changes.</summary>
    //internal const int FormatVersion = 1;
    //internal const int FormatVersion = 2;
    // Format 3 (12-12-2026) adds what a symbol, the market exit, the entry limit and the strategy
    // plugins carry in memory; a format 2 state is still read, those parts then start empty.
    internal const int FormatVersion = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        // Indicator values on a signal can be NaN or infinite; without this one such value would make
        // the whole state fail to serialize.
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };


    /// <summary>
    /// The state as compressed JSON (PositionDigest.Pack), or null when there is nothing to write.
    /// <paramref name="stopped"/> marks a run that ended on a Stop instead of at its end date.
    /// </summary>
    internal static string? Build(CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols, DateTime clock, bool stopped)
        => Build(exchange, symbols, clock, stopped, store: null, target: null);


    /// <summary>
    /// The state with what the run store holds (<paramref name="store"/>, taken at the same moment) and
    /// the end date the run is going to (<paramref name="target"/>), as compressed JSON.
    /// <paramref name="activeCoins"/> are the coins that had their candles in memory (CoinParticipation),
    /// <paramref name="parkedCoins"/> the ones that left but were still parked, with the moment they left.
    /// </summary>
    internal static string? Build(CryptoScanner.Core.Model.CryptoExchange exchange, List<CryptoSymbol> symbols, DateTime clock, bool stopped,
        RunStore.State? store, DateTime? target, List<string>? activeCoins = null, List<KeyValuePair<string, uint>>? parkedCoins = null)
    {
        var positions = new List<object>();
        foreach (CryptoPosition position in exchange.Data.PositionList.Values.OrderBy(p => p.Id))
        {
            var parts = new List<object>();
            foreach (CryptoPositionPart part in position.PartList.Values)
            {
                parts.Add(new
                {
                    row = Row(part),
                    mem = Memory(part),
                    steps = part.StepList.Values.Select(step => new { row = Row(step), mem = Memory(step) }).ToList(),
                });
            }

            positions.Add(new
            {
                symbol = position.Symbol?.Name,
                interval = position.Interval?.Name,
                row = Row(position),
                mem = Memory(position),
                pendingDca = position.PendingDcaSignal == null ? null : new
                {
                    interval = position.PendingDcaSignal.Interval?.Name,
                    position.PendingDcaSignal.Strategy,
                    position.PendingDcaSignal.DcaPrice,
                    position.PendingDcaSignal.CandleCloseTime,
                },
                parts,
                orders = position.OrderList.Values.Select(order => new { row = Row(order), mem = Memory(order) }).ToList(),
                trades = position.TradeList.Values.Select(trade => new { row = Row(trade), mem = Memory(trade) }).ToList(),
            });
        }

        var assets = exchange.Data.AssetList.Values.OrderBy(a => a.Name, StringComparer.Ordinal)
            .Select(asset => new { row = Row(asset), mem = Memory(asset) }).ToList();

        var pauseBarometers = new List<object>();
        foreach (var quoteData in exchange.Data.QuoteDataList.Values.OrderBy(q => q.Name, StringComparer.Ordinal))
        {
            foreach (var (side, pause) in quoteData.PauseBarometerList.OrderBy(kv => kv.Key))
            {
                if (pause.Calculated == null && pause.Until == null && string.IsNullOrEmpty(pause.Text))
                    continue;
                pauseBarometers.Add(new { quote = quoteData.Name, side = side.ToString(), pause.Calculated, pause.Until, pause.Text });
            }
        }

        var cooldowns = new List<object>();
        var signals = new List<object>();
        foreach (CryptoSymbol symbol in symbols)
        {
            if (symbol.LastTradeDate != null || symbol.LastLossDate != null)
                cooldowns.Add(new { symbol = symbol.Name, symbol.LastTradeDate, symbol.LastLossDate });

            foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
            {
                foreach (CryptoSignal signal in symbolInterval.SignalList.ToList())
                {
                    signals.Add(new
                    {
                        symbol = symbol.Name,
                        interval = symbolInterval.Interval?.Name,
                        row = Row(signal),
                        mem = Memory(signal),
                    });
                }
            }
        }

        var symbolStates = new List<CryptoScanner.Core.Zones.SymbolRunState>();
        foreach (CryptoSymbol symbol in symbols)
        {
            if (CryptoScanner.Core.Zones.SymbolRunState.Capture(symbol) is { } symbolState)
                symbolStates.Add(symbolState);
        }

        var plugins = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var plugin in CryptoScanner.Core.Contracts.PluginManager.LoadedPlugins.Values.Distinct())
        {
            if (plugin.CaptureRunState() is string pluginState)
                plugins[plugin.StrategyName] = pluginState;
        }

        var state = new
        {
            v = FormatVersion,
            time = clock,
            stopped,
            build = GlobalData.AppVersion,
            zigZagRules = CryptoScanner.Core.Trend.ZigZagIndicator.RuleVersion,
            positions,
            assets,
            pauseLong = Pause(exchange.Data.PauseTradingLong),
            pauseShort = Pause(exchange.Data.PauseTradingShort),
            pauseBarometers,
            cooldowns,
            signals,
            createdSignalCount = GlobalData.CreatedSignalCount,
            symbolStates,
            marketMove = CryptoScanner.Core.Barometer.MarketMove.CaptureState(),
            recentEntries = CryptoScanner.Core.Signal.EntryFilters.CaptureRecentEntries(),
            plugins,
            activeCoins,
            parkedCoins,
            target,
            store,
        };
        return PositionDigest.Pack(JsonSerializer.Serialize(state, JsonOptions));
    }


    /// <summary>
    /// Store the state on the run row. Only this column, through SQL: CryptoEmulatorRun has no property
    /// for it on purpose, so the Update calls that write a whole run row back (FinishRun, the stats)
    /// can never overwrite it with an empty value.
    /// </summary>
    internal static void Save(int runId, string? json)
    {
        if (json == null)
            return;

        using var database = new CryptoDatabase();
        database.Open();
        //database.Connection.Execute("update EmulatorRun set RunStateJson = @json where Id = @runId", new { json, runId });
        // A table of its own since 30-12-2026
        EmulatorRunStateTable.Save(database.Connection, runId, json);
    }


    private static object? Pause(PauseTradingRule rule)
    {
        if (rule.Calculated == null && rule.Until == null && string.IsNullOrEmpty(rule.Text))
            return null;
        return new { rule.Calculated, rule.Until, rule.Text };
    }


    /// <summary>The columns the database would hold for this object.</summary>
    internal static Dictionary<string, object?> Row(object entity) => Values(entity, computed: false);


    /// <summary>The in-memory state of plain value types ([Computed] properties with a setter).</summary>
    internal static Dictionary<string, object?> Memory(object entity) => Values(entity, computed: true);


    private static readonly Dictionary<(Type, bool), PropertyInfo[]> PropertyCache = [];
    private static readonly object PropertyCacheLock = new();

    private static PropertyInfo[] PropertiesOf(Type type, bool computed)
    {
        lock (PropertyCacheLock)
        {
            if (PropertyCache.TryGetValue((type, computed), out PropertyInfo[]? cached))
                return cached;

            PropertyInfo[] list = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.SetMethod is { IsPublic: true })
                .Where(p => (p.GetCustomAttribute<ComputedAttribute>() != null) == computed)
                .Where(p => IsPlainValue(p.PropertyType))
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToArray();
            PropertyCache[(type, computed)] = list;
            return list;
        }
    }


    /// <summary>
    /// A value that can be written as a JSON value: numbers, text, dates, booleans and enums (nullable
    /// or not). Navigation properties, lists, semaphores and other objects are left out.
    /// </summary>
    internal static bool IsPlainValue(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t.IsEnum || t.IsPrimitive)
            return true;
        if (t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateTimeOffset)
            || t == typeof(TimeSpan) || t == typeof(Guid))
            return true;
        return false;
    }


    private static Dictionary<string, object?> Values(object entity, bool computed)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (PropertyInfo property in PropertiesOf(entity.GetType(), computed))
        {
            object? value;
            try
            {
                value = property.GetValue(entity);
            }
            catch
            {
                // A getter that needs something the replay no longer has: skip it rather than lose the state
                continue;
            }
            if (value == null)
                continue;
            if (value is Enum e)
                value = Convert.ToInt32(e);
            result[property.Name] = value;
        }
        return result;
    }
}
