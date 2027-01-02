using CommunityToolkit.Mvvm.ComponentModel;

using CryptoScanner.Core.Core;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;
using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.Emulator.ViewModels;

/// <summary>
/// Backs the run-parameters dialog (<c>RunConfigWindow</c>) that replaces the old "Open run.json"
/// button. Edits the same CryptoScanBot-Emulator.json the engine reads — label and replay period —
/// without the user hand-editing JSON. Strategies/intervals/indicators still come from the scanner
/// settings (Configure dialog); this only covers the per-run knobs.
/// <para>
/// Until 29-12-2026 this window also picked the symbols to replay (a checkbox per coin) and the base
/// interval. Both went: a run now always replays every quote-enabled symbol of the active exchange,
/// the same universe the live scanner watches, with the barometer symbols ($BMP/$BMX) left out and
/// the minimum volume per quote coin deciding - automatically, during the run - which of them actually
/// trade (CandleHelpers.CheckValidMinimalVolume), exactly as it already did for a hand-picked list. A
/// queue entry that still wants a narrower coin set sets its own <see cref="EmulatorQueueEntry.Symbols"/>.
/// The base interval is always "1m" now; <see cref="EmulatorRunConfig.BaseInterval"/> stays a property
/// of the config (a queue entry may still override it) but this window no longer offers a choice.
/// </para>
/// </summary>
public partial class RunConfigViewModel : ObservableObject
{
    [ObservableProperty]
    private string _description = "";

    [ObservableProperty]
    private DateTime? _fromDate;

    [ObservableProperty]
    private DateTime? _toDate;

    /// <summary>
    /// Whether the trade half of every minute runs one symbol at a time, so identical runs give
    /// identical results. Off: everything in parallel, faster, but no longer repeatable once the
    /// money or the slots run out (see EmulatorRunConfig.SerialTradeHalf).
    /// <para>
    /// Removed on 26-10-2026: a run is always serial (ReplayRunner.SerialTradeHalf).
    /// </para>
    /// </summary>
    //[ObservableProperty]
    //private bool _serialTradeHalf = true;

    /// <summary>
    /// Trading.UseAssetManagement of this session's settings, shown here again since 31-10-2026: Start
    /// and Run algorithms follow the settings as they are, and what a queue entry last put in them
    /// could otherwise only be seen and changed through the scanner settings. Written back on OK.
    /// </summary>
    [ObservableProperty]
    private bool _useAssetManagement;

    /// <summary>
    /// Working copy of Trading.PaperAssetDefaults (the Default column of Paper assets), the money a
    /// run starts with. Edited through the Assets dialog, written back on OK.
    /// </summary>
    public List<CryptoPaperAssetDefault> PaperAssetDefaults { get; private set; } = [];

    [ObservableProperty]
    private string _paperAssetSummary = "";

    /// <summary>
    /// What the "Symbols" row of the window says instead of a checklist: how many symbols the run
    /// will replay right now, so the user still sees the size of the run before starting it.
    /// </summary>
    [ObservableProperty]
    private string _symbolsSummary = "";

    [ObservableProperty]
    private string _validationMessage = "";


    public RunConfigViewModel()
    {
        EmulatorRunConfig config = RunConfigFile.Load();

        Description = config.Description;
        FromDate = config.FromDate == default ? DateTime.UtcNow.Date.AddDays(-7) : config.FromDate;
        ToDate = config.ToDate == default ? DateTime.UtcNow.Date : config.ToDate;
        // The start capital and asset management are scanner settings since 26-10-2026, given per
        // queue entry in TradingOverrides. This window no longer has fields for them.
        //SerialTradeHalf = config.SerialTradeHalf;
        UseAssetManagement = GlobalData.Settings.Trading.UseAssetManagement;
        SetPaperAssetDefaults(GlobalData.Settings.Trading.PaperAssetDefaults);

        UpdateSymbolsSummary();
    }


    private void UpdateSymbolsSummary()
    {
        int n = RunSymbols.WholeExchange(GlobalData.ActiveExchange).Count;
        string exchangeName = GlobalData.ActiveExchange?.Name ?? "the active exchange";
        SymbolsSummary = $"{n} symbol(s) on {exchangeName} - every quote-enabled, active coin, barometer symbols left out";
    }


    /// <summary>
    /// Validates the inputs and, if valid, builds the run config and reports it via
    /// <paramref name="config"/>. On failure <see cref="ValidationMessage"/> explains why and
    /// the method returns false so the dialog stays open.
    /// </summary>
    public bool TryBuild(out EmulatorRunConfig config)
    {
        config = new EmulatorRunConfig();

        if (FromDate == null || ToDate == null)
        {
            ValidationMessage = "Both a from-date and a to-date are required.";
            return false;
        }
        if (ToDate.Value.Date <= FromDate.Value.Date)
        {
            ValidationMessage = "The to-date must be after the from-date.";
            return false;
        }

        ValidationMessage = "";

        // Start from what is on disk instead of from a fresh object. This window edits the period,
        // the label, the symbols, the start capital and the paper balances, while the file holds more
        // than that: the algorithm selection of the sweep dialog, the barometer switch, the window of
        // the duplicate check and the sort of the results grid. Those four are written by other
        // places, and a fresh object silently put all of them back on their default the moment
        // somebody pressed OK here.
        //
        // Reloaded rather than kept from the constructor: this dialog can stay open while the results
        // grid saves a new sort, and the last one to press a button should not undo the other.
        config = RunConfigFile.Load();

        // Always pin the config to the active exchange — the engine looks the exchange up by
        // this name, and the emulator only ever drives the one bootstrapped exchange.
        config.ExchangeName = GlobalData.ActiveExchange?.Name ?? "";
        // The date picker hands out a DateTime of kind Unspecified. Pin it to UTC: the replay
        // window is aligned in UTC and CandleTime.AlignFromDateTime calls ToUniversalTime(),
        // which would otherwise shift the window by the local time zone offset.
        config.FromDate = DateTime.SpecifyKind(FromDate.Value.Date, DateTimeKind.Utc);
        config.ToDate = DateTime.SpecifyKind(ToDate.Value.Date, DateTimeKind.Utc);
        config.Description = Description ?? "";
        // No longer a choice in this window (29-12-2026): a run always replays at full 1m precision.
        config.BaseInterval = "1m";
        //config.SerialTradeHalf = SerialTradeHalf;
        return true;
    }


    /// <summary>Take a (new) start asset list over and show it next to the Assets button.</summary>
    public void SetPaperAssetDefaults(IEnumerable<CryptoPaperAssetDefault> defaults)
    {
        PaperAssetDefaults = EmulatorStartCapital.Normalise(defaults);
        if (PaperAssetDefaults.Count == 0)
            PaperAssetSummary = $"{PaperAssets.DefaultStartCapital.ToString0()} per traded quote coin";
        else
            PaperAssetSummary = string.Join(", ", PaperAssetDefaults.Select(d => $"{d.Name} {PaperAssetsEditor.FormatAmount(d.Name, d.Total)}"));
    }


    /// <summary>
    /// Write the asset choice back into the settings. Returns whether anything changed, so the caller
    /// only saves the settings file when it has to.
    /// </summary>
    public bool ApplyAssetSettings()
    {
        SettingsTrading trading = GlobalData.Settings.Trading;
        bool changed = trading.UseAssetManagement != UseAssetManagement
            || !EmulatorStartCapital.Normalise(trading.PaperAssetDefaults)
                .Select(d => (d.Name, d.Total))
                .SequenceEqual(PaperAssetDefaults.Select(d => (d.Name, d.Total)));
        if (!changed)
            return false;

        trading.UseAssetManagement = UseAssetManagement;
        trading.PaperAssetDefaults = [.. PaperAssetDefaults.Select(d => new CryptoPaperAssetDefault { Name = d.Name, Total = d.Total })];
        return true;
    }
}
