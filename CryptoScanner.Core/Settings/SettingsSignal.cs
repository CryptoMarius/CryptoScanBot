using CryptoScanner.Core.Settings.Strategy;

using System.Text.Json;

namespace CryptoScanner.Core.Settings;

[Serializable]
public class SettingsSignal
{
    // Naar general wellicht? (want het geld voor alles)
    public bool SoundsActive { get; set; } = true;

    // Is het signal algoritme actief
    public bool Active { get; set; } = true;

    // NOTE: UseNewIndicatorHub was removed. The incremental Skender v3 QuoteHub per symbol+interval
    // (IntervalIndicatorHub) is now the only path; the per-candle batch recompute is gone. The batch
    // never ran the plugin indicator extensions (IIndicatorExtension), so strategies like Vbs and Nwe
    // could not signal on it at all, and keeping two implementations of the same maths in sync was a
    // standing source of drift. Old settings.json files simply carry an unused property.

    // Aantal dagen dat de munt moet bestaan
    public int SymbolMustExistsDays { get; set; } = 60;
    public bool LogSymbolMustExistsDays { get; set; } = false;
    public bool CheckVolumeOverPeriod { get; set; } = false;
    public int CheckVolumeOverDays { get; set; } = 10;

    // Vermijden van "barcode" charts
    public decimal MinimumTickPercentage { get; set; } = 0.25m;
    public bool LogMinimumTickPercentage { get; set; } = false;

    // de 24 change moet binnen dit interval zitten (start/end price)
    public float AnalysisMinChangePercentage { get; set; } = -25;
    public float AnalysisMaxChangePercentage { get; set; } = 25;
    public bool LogAnalysisMinMaxChangePercentage { get; set; } = false;

    // de x dagen effectief moet binnen dit interval zitten (full effective move)
    public int AnalysisEffectiveDays { get; set; } = 5;
    public float AnalysisEffectivePercentage { get; set; } = 35;
    public bool AnalysisMaxEffectiveLog { get; set; } = false;

    // Dominant zones
    public SettingsSignalStrategyDlz ZonesDlz = new();

    // Fair Value gap zones
    public SettingsSignalStrategyFvg ZonesFvg = new();

    // SMC (Smart Money Concepts) supply/demand order blocks
    public SettingsSignalStrategySmc ZonesSmc = new();

    // Analyzer plugin settings (keyed by plugin name, e.g. "demo").
    // Stored as raw JSON per plugin: Core does not know the concrete settings types
    // (they live in the Analyzers project), so serializing them here as the base type
    // would silently drop all derived properties. Only the plugin itself knows its
    // concrete type; PluginManager converts to/from these JSON blocks on save/load.
    //
    // A SortedDictionary, so the blocks land in the settings file in alphabetical order whatever
    // order they were added in. A plain Dictionary wrote them in insertion order: first whatever the
    // file already held, then newly registered plugins in the order of AnalyzerRegistration - which
    // is grouped by topic, not by name - so the file grew a new block in an arbitrary place every
    // time a strategy was added. Sorting also makes a diff between two settings files readable.
    public SortedDictionary<string, JsonElement> AnalyzerSettings { get; set; } = [];

    // Logging
    public bool LogMinimalVolume { get; set; } = false;
    public bool LogMinimalPrice { get; set; } = false;

    // The bb.center and bb.upper checks were removed on 13-12-2026: never used. Settings files that still
    // hold them load fine (unknown names are skipped); the emulator lets queue entries with them off pass.
    // Fine tuning (later)
    //public int AboveBollingerBandsSma { get; set; } = 1;
    //public bool AboveBollingerBandsSmaCheck { get; set; } = false;

    // Fine tuning (later)
    //public int AboveBollingerBandsUpper { get; set; } = 1;
    //public bool AboveBollingerBandsUpperCheck { get; set; } = false;

    // Fine tuning (later)
    // Candles zonder volume
    public int CandlesWithZeroVolume { get; set; } = 20;
    public bool CandlesWithZeroVolumeCheck { get; set; } = false;

    // Fine tuning (later)
    // De zogenaamde platte candles
    public int CandlesWithFlatPrice { get; set; } = 20;
    public bool CandlesWithFlatPriceCheck { get; set; } = false;


    // Op welke intervallen, strategieën, trend, barometer willen we analyseren?
    public SettingsTextual Long { get; set; } = new();
    public SettingsTextual Short { get; set; } = new();


    public SettingsSignal()
    {
        Long.Barometer.List.Add("1h", (-1.5m, 999m));
        Short.Barometer.List.Add("1h", (-999m, 1.5m));

        // Migrations issues.. Nah..
        //Long.CryptoTrendData.List.Add("1h");
        //Short.CryptoTrendData.List.Add("1h");

        //Long.SymbolTrend.List.Add((0m, 100m));
        //Short.SymbolTrend.List.Add((-100m, 0));
    }
}
