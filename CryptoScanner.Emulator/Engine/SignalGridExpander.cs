using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;

using System.Reflection;
using System.Text.Json;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Applies and reverts signal/trading overrides from <see cref="EmulatorQueueEntry"/> onto
/// GlobalData.Settings via reflection.
/// </summary>
public static class SignalGridExpander
{
    /// <summary>
    /// One setting that was changed, with its value before. <see cref="Member"/> is a property or,
    /// since 09-11-2026, a public field - the side filters (SettingsTextual.MarketRsiCross, Barometer,
    /// ...) and the zone sections are fields, and a dotted path into them used to stop silently.
    /// </summary>
    public readonly record struct Override(object Target, MemberInfo Member, object? SavedValue)
    {
        public void Restore() => SetMember(Target, Member, SavedValue);
    }

    /// <summary>
    /// Applies signal and trading overrides from a queue entry onto GlobalData.Settings.
    /// Returns a list of overrides that can be passed to <see cref="Revert"/> to restore
    /// the original values.
    /// </summary>
    public static List<Override> Apply(EmulatorQueueEntry entry)
    {
        var saved = new List<Override>();
        try
        {
            ApplyCore(entry, saved);
            return saved;
        }
        catch
        {
            // Half-applied overrides would leak into every later run of the batch, silently
            // measuring something nobody asked for. Put back what was already set before handing
            // the problem to the caller.
            Revert(saved);
            throw;
        }
    }


    private static void ApplyCore(EmulatorQueueEntry entry, List<Override> saved)
    {
        // Before anything is set: an entry condition that cannot reach its strategy is a measurement
        // that silently is not one. Validate() asks the same question before the batch starts; this
        // is here for the callers that do not.
        string? unreachable = DescribeUnreachableEntryCondition(entry);
        if (unreachable != null)
            throw new NotSupportedException(unreachable);

        string? unknownSection = DescribeUnknownSections(entry);
        if (unknownSection != null)
            throw new NotSupportedException(unknownSection);

        foreach (var (sectionName, props) in entry.SignalOverrides)
        {
            // "Signal" addresses SettingsSignal itself, for properties that do not live in one of
            // its sections - AnalysisEffectivePercentage or SymbolMustExistsDays for instance.
            // Without this those can only be changed in the settings file, not per queue entry.
            if (sectionName.Equals("Signal", StringComparison.OrdinalIgnoreCase))
            {
                ApplyProps(GlobalData.Settings.Signal, props, saved, RemovedSignalProperties);
                continue;
            }

            // First try named fields on SettingsSignal (ZonesDlz, ZonesFvg, ZonesSmc)
            FieldInfo? field = typeof(SettingsSignal).GetField(sectionName);
            if (field != null)
            {
                object sectionObj = field.GetValue(GlobalData.Settings.Signal)!;
                ApplyProps(sectionObj, props, saved, RemovedSignalProperties);
                continue;
            }

            // Fall back to plugin settings in AnalyzerSettings (keyed by plugin name)
            IStrategyPlugin? plugin = PluginManager.FindByName(sectionName);
            if (plugin != null)
            {
                ApplyProps(plugin.SettingsBase, props, saved, RemovedSignalProperties);
                continue;
            }
        }

        object tradingObj = GlobalData.Settings.Trading;
        foreach (var (propPath, jsonVal) in entry.TradingOverrides)
            ApplyDottedProperty(tradingObj, propPath, jsonVal, saved, RemovedTradingProperties);

        ApplyEntryAmount(entry, saved);
        ApplyEntryPercentage(entry, saved);
        ApplyRiskPercentage(entry, saved);
    }

    /// <summary>
    /// The stake of one entry for this run, on every quote coin.
    /// <para>
    /// Both values are saved through the same <see cref="Override"/> list the rest uses, so
    /// <see cref="Revert"/> puts them back when the run ends and neither the next run nor the
    /// settings file carries anything over.
    /// </para>
    /// <para>
    /// The percentage goes to zero with it, because it WINS: GetEntryAmount reads the amount only
    /// when the percentage is zero. Setting the amount while a percentage stands would change
    /// nothing at all, and a run that measures nothing looks exactly like a run that measures
    /// something.
    /// </para>
    /// </summary>
    private static void ApplyEntryAmount(EmulatorQueueEntry entry, List<Override> saved)
    {
        if (entry.EntryAmount is not decimal bedrag || bedrag <= 0)
            return;

        PropertyInfo? amountProp = typeof(CryptoQuoteData).GetProperty(nameof(CryptoQuoteData.EntryAmount));
        PropertyInfo? percentProp = typeof(CryptoQuoteData).GetProperty(nameof(CryptoQuoteData.EntryPercentage));
        if (amountProp == null || percentProp == null)
            return;

        foreach (CryptoQuoteData quote in GlobalData.Settings.QuoteCoins.Values)
        {
            saved.Add(new Override(quote, amountProp, amountProp.GetValue(quote)));
            amountProp.SetValue(quote, bedrag);

            saved.Add(new Override(quote, percentProp, percentProp.GetValue(quote)));
            percentProp.SetValue(quote, Convert.ChangeType(0, percentProp.PropertyType));
        }
    }

    /// <summary>
    /// The stake as a percentage of the account for this run, on every quote coin. Runs after
    /// <see cref="ApplyEntryAmount"/>, so an entry that gives both keeps its amount as the floor and
    /// its percentage on top - the amount alone would have zeroed the percentage.
    /// </summary>
    private static void ApplyEntryPercentage(EmulatorQueueEntry entry, List<Override> saved)
    {
        if (entry.EntryPercentage is not decimal percentage || percentage <= 0)
            return;

        PropertyInfo? percentProp = typeof(CryptoQuoteData).GetProperty(nameof(CryptoQuoteData.EntryPercentage));
        if (percentProp == null)
            return;

        foreach (CryptoQuoteData quote in GlobalData.Settings.QuoteCoins.Values)
        {
            saved.Add(new Override(quote, percentProp, percentProp.GetValue(quote)));
            percentProp.SetValue(quote, Convert.ChangeType(percentage, percentProp.PropertyType));
        }
    }

    /// <summary>
    /// The risk per trade for this run, on every quote coin. It goes before the amount and the
    /// percentage (TradeTools.GetEntryAmount), so an entry that gives one of those without a risk
    /// switches off a risk that is still standing, for instance from SettingsFromRun.
    /// </summary>
    private static void ApplyRiskPercentage(EmulatorQueueEntry entry, List<Override> saved)
    {
        if (entry.RiskPercentage == null && entry.EntryAmount == null && entry.EntryPercentage == null)
            return;

        PropertyInfo? riskProp = typeof(CryptoQuoteData).GetProperty(nameof(CryptoQuoteData.RiskPercentage));
        if (riskProp == null)
            return;

        foreach (CryptoQuoteData quote in GlobalData.Settings.QuoteCoins.Values)
        {
            saved.Add(new Override(quote, riskProp, riskProp.GetValue(quote)));
            riskProp.SetValue(quote, Convert.ChangeType(entry.RiskPercentage ?? 0m, riskProp.PropertyType));
        }
    }

    private static void ApplyProps(object target, Dictionary<string, JsonElement> props, List<Override> saved,
        Dictionary<string, (decimal Fixed, string Reason)> removed)
    {
        foreach (var (propPath, jsonVal) in props)
            ApplyDottedProperty(target, propPath, jsonVal, saved, removed);
    }

    /// <summary>
    /// Resolves a dotted property path (e.g. "EntryConditions.Ma200MinDistancePercentage")
    /// and sets the leaf value. Intermediate segments are navigated via reflection.
    /// </summary>
    private static void ApplyDottedProperty(object root, string propPath, JsonElement jsonVal, List<Override> saved,
        Dictionary<string, (decimal Fixed, string Reason)> removed)
    {
        RejectRetiredProperty(propPath, jsonVal);

        string[] parts = propPath.Split('.');
        object current = root;

        for (int i = 0; i < parts.Length - 1; i++)
        {
            //PropertyInfo? nav = current.GetType().GetProperty(parts[i]);
            MemberInfo? nav = FindMember(current.GetType(), parts[i]);
            if (nav == null)
                return;
            object? next = GetMember(current, nav);
            if (next == null)
            {
                next = Activator.CreateInstance(MemberType(nav));
                if (next == null)
                    return;
                saved.Add(new Override(current, nav, null));
                SetMember(current, nav, next);
            }
            current = next;
        }

        //PropertyInfo? leaf = current.GetType().GetProperty(parts[^1]);
        MemberInfo? leaf = FindMember(current.GetType(), parts[^1]);
        if (leaf == null)
        {
            if (IgnoredProperties.Contains(propPath))
                return;

            // A removed setting whose behaviour is now fixed: the value it is fixed at passes silently,
            // anything else is refused - asked BEFORE "switched off", because 0 can mean something
            // there (fvgladder's MaxPositionsPerCoin 0 was "no limit").
            if (removed.ContainsKey(propPath))
            {
                string? removedReason = DescribeRemovedProperty(removed, propPath, jsonVal);
                if (removedReason != null)
                    throw new NotSupportedException(removedReason);
                return;
            }

            // A name that does not exist is not a harmless typo: the run goes ahead with the
            // DEFAULT in its place and its label claims a setting that was never applied. That is
            // how a queue written for a newer build gets measured on an older one and the numbers
            // come back looking like an answer. Switching something OFF stays silent, because the
            // default is off anyway and old entries spell out settings that have since been removed.
            if (IsSwitchedOff(jsonVal))
                return;
            throw new NotSupportedException(
                $"Queue entry sets \"{propPath}\", which {root.GetType().Name} does not have. "
                + "Either the name is misspelled or this queue was written for a newer build than "
                + "the one running - rebuild first, because the run would otherwise be measured "
                + "with the default in its place.");
        }

        saved.Add(new Override(current, leaf, GetMember(current, leaf)));
        SetMember(current, leaf, ConvertJsonElement(jsonVal, MemberType(leaf)));
    }


    /// <summary>A public instance property, or else a public instance field, of this name.</summary>
    private static MemberInfo? FindMember(Type type, string name)
    {
        return (MemberInfo?)type.GetProperty(name) ?? type.GetField(name);
    }

    private static Type MemberType(MemberInfo member)
    {
        return member is PropertyInfo property ? property.PropertyType : ((FieldInfo)member).FieldType;
    }

    private static object? GetMember(object target, MemberInfo member)
    {
        return member is PropertyInfo property ? property.GetValue(target) : ((FieldInfo)member).GetValue(target);
    }

    private static void SetMember(object target, MemberInfo member, object? value)
    {
        if (member is PropertyInfo property)
            property.SetValue(target, value);
        else
            ((FieldInfo)member).SetValue(target, value);
    }

    /// <summary>
    /// Settings that have been removed from the code but are still spelled out in older queue
    /// entries. A path that is simply gone is skipped without a word by the loop below - and a rule
    /// that asks for a filter which then never runs reads exactly like a strategy that produced
    /// nothing. Switching one OFF is harmless and stays silent, so the many entries that carry
    /// "EntryConditions.EntryWaitForPatterns": [] keep working; asking for it is a hard stop.
    /// </summary>
    private static readonly Dictionary<string, string> RetiredProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EntryConditions.EntryWaitForPatterns"] =
            "waiting for a reversal shape was removed on 02-09-2026 (measured on runs 532-568, "
            + "616-618 and 690-705: it lost money on every strategy). Use the CandlePattern strategy "
            + "instead, which trades the shape itself",
        ["EntryConditions.EntryPatternShape"] = "the shape thresholds went with EntryWaitForPatterns",
        // The levels of stobb.band itself, removed on 08-12-2026. Its take profit settings are not
        // listed: the trading settings carry the same names now (TakeProfitBandPercentage,
        // TakeProfitMinimumPercentage, TakeProfitMoving), and these paths are not tied to a section.
        ["EntryAtrFactor"] = "the ATR limit entry of stobb.band was removed on 08-12-2026; the entry is the trader's",
        ["EntryFromLastCandle"] = "stobb.band no longer works its levels out itself since 08-12-2026",
        ["DcaBandWidths"] = "the DCAs of stobb.band were removed on 08-12-2026; use Trading.DcaUnit BandWidths with the DCA list",
        ["Dca1Factor"] = "the DCAs of stobb.band were removed on 08-12-2026; use Trading.DcaUnit BandWidths with the DCA list",
        ["Dca2Factor"] = "the DCAs of stobb.band were removed on 08-12-2026; use Trading.DcaUnit BandWidths with the DCA list",
        ["StopLossBandWidths"] = "the stop-loss of stobb.band was removed on 08-12-2026; use Trading.StopLossUnit BandWidths with StopLossPercentage",
        // The volume rule of stobb.band, removed on 08-12-2026: Analyzer common has the same kind of filter.
        ["VolumeCandlesMinimum"] = "the volume rule of stobb.band was removed on 08-12-2026; use Signal.CandlesWithZeroVolumeCheck with CandlesWithZeroVolume",
        ["VolumeCandlesLookback"] = "the volume rule of stobb.band was removed on 08-12-2026; use Signal.CandlesWithZeroVolumeCheck with CandlesWithZeroVolume",
    };

    /// <summary>
    /// Settings that have been removed from the code and never changed the outcome of a run. Older
    /// queue entries still spell them out with any value; they are skipped without a word.
    /// </summary>
    private static readonly HashSet<string> IgnoredProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        // The limit price of the stop-limit order (Stop loss worst fill %), removed on 09-12-2026:
        // paper trading and the emulator fill a stop at its stop price, so no run ever read it.
        "StopLossLimitPercentage",
        // The counts of the bb.center and bb.upper checks, removed on 13-12-2026: without their switch
        // (below, in RemovedSignalProperties) a count never did anything. The Session0 repeats spell them out.
        "AboveBollingerBandsSma",
        "AboveBollingerBandsUpper",
    };

    /// <summary>
    /// Settings removed from the code because their behaviour is fixed now, with the one value that
    /// still describes it. Older queue entries spell them out (every entry the emulator writes dumps
    /// the whole trading block): that value passes without a word, so those files keep working,
    /// while any other value would be measured as something it is not and is refused.
    /// </summary>
    private static readonly Dictionary<string, (decimal Fixed, string Reason)> RemovedTradingProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DcaOrderType"] = (1m, "the DCA order type was removed on 24-10-2026: a DCA is always a limit order "
            + "(1), so only \"DcaOrderType\": 1 can be left in an entry"),
    };

    /// <summary>The same for the signal overrides (plugin sections and the Signal fields).</summary>
    private static readonly Dictionary<string, (decimal Fixed, string Reason)> RemovedSignalProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MaxPositionsPerCoin"] = (1m, "fvgladder's MaxPositionsPerCoin became the trader setting on 24-10-2026. "
            + "Use \"TradingOverrides\": {\"MaxPositionsPerCoin\": n} with n of 1 or more; there is no "
            + "0 = no limit any more"),
        ["UseKalmanFilter"] = (0m, "fvgladder's Kalman trend was removed on 05-11-2026: the trend is always the "
            + "day close above the EMA200, so only \"UseKalmanFilter\": false can be left in an entry"),
        ["CloseZonesPastMidpoint"] = (0m, "the zone setting CloseZonesPastMidpoint was removed on 10-11-2026. "
            + "Use \"CloseRule\": 1 (BodyPastMidpoint, a body close past the middle) with \"MaxTouches\" as the "
            + "number of such visits, or \"CloseRule\": 2 with \"TouchLevel\": 1 and \"MaxTouches\": 1 for the old "
            + "\"any wick at the middle closes it\", so only \"CloseZonesPastMidpoint\": false can be left in an entry"),
        ["AboveBollingerBandsSmaCheck"] = (0m, "the check on candles above the bb.center was removed on 13-12-2026 (never used), "
            + "so only \"AboveBollingerBandsSmaCheck\": false can be left in an entry"),
        ["AboveBollingerBandsUpperCheck"] = (0m, "the check on candles above the bb.upper was removed on 13-12-2026 (never used), "
            + "so only \"AboveBollingerBandsUpperCheck\": false can be left in an entry"),
    };

    /// <summary>
    /// Why a removed setting cannot be left in this entry, or null when it holds the value its
    /// behaviour is fixed at (or is not a removed setting at all).
    /// </summary>
    private static string? DescribeRemovedProperty(Dictionary<string, (decimal Fixed, string Reason)> removed,
        string propPath, JsonElement jsonVal)
    {
        if (!removed.TryGetValue(propPath, out var fixedValue))
            return null;
        if (jsonVal.ValueKind == JsonValueKind.Number && jsonVal.TryGetDecimal(out decimal d) && d == fixedValue.Fixed)
            return null;
        // A removed switch: false counts as 0, true as 1
        if (jsonVal.ValueKind is JsonValueKind.True or JsonValueKind.False && (jsonVal.ValueKind == JsonValueKind.True ? 1m : 0m) == fixedValue.Fixed)
            return null;
        return $"Queue entry sets \"{propPath}\" to {jsonVal.GetRawText()}, but {fixedValue.Reason}.";
    }


    /// <summary>
    /// Stops the run when a queue entry sets a retired setting to anything but "off". Off is an
    /// empty list, false, or zero - the value the entry would have had with the setting still in
    /// place, so nothing is lost by ignoring it.
    /// </summary>
    private static void RejectRetiredProperty(string propPath, JsonElement jsonVal)
    {
        string? reason = DescribeRetiredProperty(propPath, jsonVal);
        if (reason != null)
            throw new NotSupportedException(reason);
    }


    /// <summary>
    /// Why this one override cannot be applied, or null when it can. Split out of
    /// <see cref="RejectRetiredProperty"/> so <see cref="Validate"/> can ask the same question
    /// without throwing and without touching a setting.
    /// </summary>
    private static string? DescribeRetiredProperty(string propPath, JsonElement jsonVal)
    {
        if (IgnoredProperties.Contains(propPath))
            return null;

        string path = propPath;
        foreach (var (retired, reason) in RetiredProperties)
        {
            // Also catches a child of a retired object, e.g. EntryPatternShape.MinWickPercentage.
            if (!path.Equals(retired, StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith(retired + ".", StringComparison.OrdinalIgnoreCase))
                continue;

            if (IsSwitchedOff(jsonVal))
                return null;

            return $"Queue entry sets \"{propPath}\", but {reason}.";
        }

        return null;
    }


    /// <summary>
    /// Whether this value is the setting in its "off" position - an empty list, false, or zero.
    /// Asking for a setting that cannot be applied is a hard stop; switching one off is harmless and
    /// stays silent, because the entry would have measured the same thing either way.
    /// </summary>
    private static bool IsSwitchedOff(JsonElement jsonVal)
    {
        return jsonVal.ValueKind switch
        {
            JsonValueKind.Array => jsonVal.GetArrayLength() == 0,
            JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => true,
            JsonValueKind.Number => jsonVal.TryGetDecimal(out decimal d) && d == 0m,
            _ => false,
        };
    }


    /// <summary>
    /// Why an entry condition in this entry's TRADING overrides will never be seen by the strategy
    /// it is meant for, or null when there is nothing wrong.
    /// <para>
    /// A strategy may bring its own <c>EntryConditions</c> - mac, bbsqueeze and kumosqueeze do - and
    /// SignalBase.ResolveEntryConditions then prefers that set over
    /// <c>GlobalData.Settings.Trading.EntryConditions</c>. An entry that switches a condition on in
    /// the trading overrides therefore changes nothing for such a strategy, and nothing says so: the
    /// run completes, the stored settings show the condition as ON, and the result is bit-identical
    /// to the run without it. Four runs of 17-09-2026 were spent that way before the identical
    /// numbers gave it away.
    /// </para>
    /// <para>
    /// Only an entry that names its <see cref="EmulatorQueueEntry.Algorithm"/> can be judged, which
    /// is every entry the folder queue accepts. Switching a condition OFF is left alone: that is
    /// what the strategy's own set already says.
    /// </para>
    /// </summary>
    private static string? DescribeUnreachableEntryCondition(EmulatorQueueEntry entry)
    {
        if (string.IsNullOrEmpty(entry.Algorithm))
            return null;

        // With several strategies the trading set is still read as long as one of them has none of its own
        List<IStrategyPlugin?> plugins = [.. QueueStrategies.All(entry).Select(name => PluginManager.FindByName(name)
            ?? PluginManager.LoadedPlugins.Values.FirstOrDefault(p =>
                p.Strategies.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))))];
        if (plugins.Any(p => p?.SettingsBase.EntryConditions == null))
            return null;
        IStrategyPlugin? plugin = plugins.FirstOrDefault();
        if (plugin == null)
            return null;

        foreach (var (propPath, jsonVal) in entry.TradingOverrides)
        {
            if (!propPath.StartsWith("EntryConditions.", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsSwitchedOff(jsonVal))
                continue;

            return $"Queue entry switches \"{propPath}\" on through the trading overrides, but "
                + $"{plugin.StrategyName} has entry conditions of its own and never reads those. "
                + $"Move it to the signal overrides: \"SignalOverrides\": {{ \"{plugin.StrategyName}\": "
                + $"{{ \"{propPath}\": ... }} }}";
        }

        return null;
    }


    /// <summary>
    /// Why this entry cannot run, or null when it can. Runs the same checks <see cref="Apply"/>
    /// performs, but without setting anything, so a whole queue can be inspected BEFORE the first
    /// run instead of dying halfway through.
    /// <para>
    /// That is not a theoretical worry: on 03-09-2026 entry 26 of 54 asked for the retired
    /// EntryWaitForPatterns, the exception left <see cref="Apply"/> unhandled and took the process
    /// with it at 03:45, and the 28 entries behind it never ran. A batch meant to run unattended has
    /// to say what it cannot do at the start, when someone is still watching.
    /// </para>
    /// </summary>
    public static string? Validate(EmulatorQueueEntry entry)
    {
        string? retiredKey = DescribeRetiredAssetKeys(entry) ?? DescribeRetiredSymbolKeys(entry);
        if (retiredKey != null)
            return retiredKey;

        string? unknownSection = DescribeUnknownSections(entry);
        if (unknownSection != null)
            return unknownSection;

        foreach (var (_, props) in entry.SignalOverrides)
        {
            foreach (var (propPath, jsonVal) in props)
            {
                string? reason = DescribeRetiredProperty(propPath, jsonVal)
                    ?? DescribeRemovedProperty(RemovedSignalProperties, propPath, jsonVal);
                if (reason != null)
                    return reason;
            }
        }

        foreach (var (propPath, jsonVal) in entry.TradingOverrides)
        {
            string? reason = DescribeRetiredProperty(propPath, jsonVal)
                ?? DescribeRemovedProperty(RemovedTradingProperties, propPath, jsonVal);
            if (reason != null)
                return reason;
        }

        return DescribeUnreachableEntryCondition(entry);
    }


    /// <summary>
    /// The two keys a queue entry used for its money until 26-10-2026. They are refused, not read:
    /// the start capital and asset management are scanner settings and an entry gives them in
    /// TradingOverrides. Reading the old keys as well is two places for one setting again, which is
    /// what put the HyperLiquid runs of Session1 on 2.000 USDC while they said 100.000.
    /// <para>
    /// SerialTradeHalf went the same day: a run is always serial, there is nothing left to choose.
    /// </para>
    /// </summary>
    private static string? DescribeRetiredAssetKeys(EmulatorQueueEntry entry)
    {
        if (entry.StartCapital != null)
            return "\"StartCapital\" is no longer a queue key (26-10-2026) - give the start balances in TradingOverrides: "
                + "\"PaperAssetDefaults\": [{\"Name\": \"USDT\", \"Total\": 100000}]";
        if (entry.UseAssetManagement != null)
            return "\"UseAssetManagement\" is no longer a top-level queue key (26-10-2026) - give it in TradingOverrides: "
                + "\"UseAssetManagement\": true";
        if (entry.SerialTradeHalf != null)
            return "\"SerialTradeHalf\" is no longer a queue key (26-10-2026) - a run is always serial, leave it out";
        return null;
    }


    /// <summary>
    /// The coin lists of a queue entry, gone since 29-12-2026: a run always replays the whole exchange
    /// (RunSymbols). Refused and not ignored, because an entry that names its coins would otherwise
    /// measure something else than it says.
    /// </summary>
    private static string? DescribeRetiredSymbolKeys(EmulatorQueueEntry entry)
    {
        if (entry.Symbols is { Count: > 0 })
            return "\"Symbols\" is no longer a queue key (29-12-2026) - a run always replays the whole exchange, leave it out";
        if (entry.ExcludeSymbols is { Count: > 0 })
            return "\"ExcludeSymbols\" is no longer a queue key (29-12-2026) - a run always replays the whole exchange, leave it out";
        return null;
    }


    /// <summary>
    /// Why a section of this entry's signal overrides reaches no settings object at all, or null
    /// when every section does. Resolves the same way <see cref="ApplyCore"/> does: "Signal", a
    /// field on <see cref="SettingsSignal"/>, then a plugin by its name.
    /// <para>
    /// A section that resolves to nothing used to be skipped without a word. On 03-10-2026 queue
    /// files carried their overrides under "sbm1", "stobb.multi" and "choch.secondary" - the names
    /// of sub-strategies, not of the plugins that own the settings - and every one of those runs
    /// would have measured the defaults while its label claimed otherwise.
    /// </para>
    /// <para>
    /// A sub-strategy name is refused rather than mapped onto its plugin: the settings belong to
    /// the plugin and are shared by all of its strategies, so "sbm1" would quietly change sbm2 and
    /// sbm3 as well. The message names the section to use instead.
    /// </para>
    /// </summary>
    private static string? DescribeUnknownSections(EmulatorQueueEntry entry)
    {
        foreach (var sectionName in entry.SignalOverrides.Keys)
        {
            if (ResolvesSection(sectionName))
                continue;

            IStrategyPlugin? owner = PluginManager.LoadedPlugins
                .FirstOrDefault(p => p.Key.Equals(sectionName, StringComparison.OrdinalIgnoreCase)).Value;
            if (owner != null)
                return $"Queue entry has signal overrides under \"{sectionName}\", which is a strategy of "
                    + $"the plugin \"{owner.StrategyName}\", not a settings section. The settings belong to "
                    + $"the plugin and are shared by all its strategies "
                    + $"({string.Join(", ", owner.Strategies.Select(s => s.Name))}); "
                    + $"use \"SignalOverrides\": {{ \"{owner.StrategyName}\": {{ ... }} }}.";

            return $"Queue entry has signal overrides under \"{sectionName}\", which matches no settings "
                + "section: not \"Signal\", not a field of SettingsSignal (ZonesDlz, ZonesFvg, ZonesSmc) "
                + "and no loaded plugin. Either the name is misspelled or the plugin is not part of this "
                + "build - the run would otherwise be measured with the defaults in its place.";
        }

        return null;
    }


    /// <summary>Whether <see cref="ApplyCore"/> finds a settings object for this section name.</summary>
    private static bool ResolvesSection(string sectionName)
    {
        if (sectionName.Equals("Signal", StringComparison.OrdinalIgnoreCase))
            return true;
        if (typeof(SettingsSignal).GetField(sectionName) != null)
            return true;
        return PluginManager.FindByName(sectionName) != null;
    }


    /// <summary>Revert overrides to their saved values.</summary>
    public static void Revert(List<Override> overrides)
    {
        // Last saved first: when one property is overridden twice (EntryAmount zeroes the entry
        // percentage, EntryPercentage then sets it), the second save holds the value of the first
        // override, and only undoing them in reverse order ends on the original.
        for (int i = overrides.Count - 1; i >= 0; i--)
            overrides[i].Restore();
    }


    private static object? ConvertJsonElement(JsonElement element, Type targetType)
    {
        Type underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (underlying.IsEnum)
        {
            if (element.ValueKind == JsonValueKind.Number)
                return Enum.ToObject(underlying, element.GetInt32());
            if (element.ValueKind == JsonValueKind.String)
                return Enum.Parse(underlying, element.GetString()!, ignoreCase: true);
        }

        // Objects and lists with the options settings.json itself is read with (JsonTools: fields,
        // the colour and CandleTime converters, trailing commas), so an override reads the same as
        // that setting in the settings file. Until 31-10-2026 these used bare options.
        if (element.ValueKind == JsonValueKind.Object)
            //return JsonSerializer.Deserialize(element.GetRawText(), underlying,
            //    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return JsonSerializer.Deserialize(element.GetRawText(), underlying, Core.Json.JsonTools.DeSerializerOptions);

        // A list-valued setting, such as the interval list of a zone strategy
        // (ZonesDlz/ZonesFvg/ZonesSmc.IntervalList). Without this an array in the queue file
        // ends in the NotSupportedException below, so those settings could only be changed in
        // the settings file - which is exactly what left the zone strategies without intervals.
        if (element.ValueKind == JsonValueKind.Array)
            //return JsonSerializer.Deserialize(element.GetRawText(), underlying,
            //    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return JsonSerializer.Deserialize(element.GetRawText(), underlying, Core.Json.JsonTools.DeSerializerOptions);

        return underlying switch
        {
            _ when underlying == typeof(int) => element.GetInt32(),
            _ when underlying == typeof(double) => element.GetDouble(),
            _ when underlying == typeof(float) => (float)element.GetDouble(),
            _ when underlying == typeof(decimal) => element.GetDecimal(),
            _ when underlying == typeof(bool) => element.GetBoolean(),
            _ when underlying == typeof(string) => element.GetString(),
            _ when underlying == typeof(long) => element.GetInt64(),
            _ => throw new NotSupportedException($"Cannot convert JsonElement to {targetType.Name}")
        };
    }
}
