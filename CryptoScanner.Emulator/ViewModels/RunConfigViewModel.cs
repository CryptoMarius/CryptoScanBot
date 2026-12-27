using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using CryptoScanner.Core.Core;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;
using CryptoScanner.Emulator.Engine;

using System.Collections.ObjectModel;
using System.ComponentModel;

namespace CryptoScanner.Emulator.ViewModels;

/// <summary>
/// One selectable symbol in the run-parameters dialog: the name, its current 24h volume, plus a
/// checkbox state. Raises change notification on <see cref="IsSelected"/> so the parent VM can keep
/// the "N selected" counter live.
/// </summary>
public partial class SymbolSelectionItem : ObservableObject
{
    public string Name { get; }

    // 24h quote volume, as already tracked on CryptoSymbol.Volume. 0 for a symbol that came only from
    // a saved run config and isn't (yet) known on the active exchange (e.g. Fetch symbols not run).
    public double Volume { get; }
    public string VolumeText => Volume.ToString("N0");

    [ObservableProperty]
    private bool _isSelected;

    public SymbolSelectionItem(string name, bool isSelected, double volume = 0)
    {
        Name = name;
        Volume = volume;
        _isSelected = isSelected;
    }
}


/// <summary>
/// Backs the run-parameters dialog (<c>RunConfigWindow</c>) that replaces the old "Open run.json"
/// button. Edits the same CryptoScanBot-Emulator.json the engine reads — label, replay period and symbol
/// selection — without the user hand-editing JSON. Strategies/intervals/indicators still come
/// from the scanner settings (Configure dialog); this only covers the per-run knobs.
/// </summary>
public partial class RunConfigViewModel : ObservableObject
{
    [ObservableProperty]
    private string _label = "";

    [ObservableProperty]
    private DateTime? _fromDate;

    [ObservableProperty]
    private DateTime? _toDate;

    public List<string> BaseIntervals { get; } = GlobalData.IntervalListPeriodName.Values
        .OrderBy(i => i.Duration).Select(i => i.Name).ToList();

    [ObservableProperty]
    private string _selectedBaseInterval = "1m";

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

    /// <summary>Live text filter over the symbol list (substring, case-insensitive).</summary>
    [ObservableProperty]
    private string _symbolFilter = "";

    /// <summary>When on, the list shows ONLY the currently selected (active) symbols — so a large
    /// selection is easy to review and switch off without hunting through the whole exchange list.</summary>
    [ObservableProperty]
    private bool _showOnlySelected;

    [ObservableProperty]
    private string _selectedSummary = "";

    [ObservableProperty]
    private string _validationMessage = "";

    /// <summary>The full symbol set; <see cref="FilteredSymbols"/> is the filtered view shown.</summary>
    private readonly List<SymbolSelectionItem> _allSymbols = [];

    [ObservableProperty]
    private ObservableCollection<SymbolSelectionItem> _filteredSymbols = [];


    public RunConfigViewModel()
    {
        EmulatorRunConfig config = RunConfigFile.Load();

        Label = config.Label;
        FromDate = config.FromDate == default ? DateTime.UtcNow.Date.AddDays(-7) : config.FromDate;
        ToDate = config.ToDate == default ? DateTime.UtcNow.Date : config.ToDate;
        SelectedBaseInterval = BaseIntervals.Contains(config.BaseInterval) ? config.BaseInterval : "1m";
        // The start capital and asset management are scanner settings since 26-10-2026, given per
        // queue entry in TradingOverrides. This window no longer has fields for them.
        //SerialTradeHalf = config.SerialTradeHalf;
        UseAssetManagement = GlobalData.Settings.Trading.UseAssetManagement;
        SetPaperAssetDefaults(GlobalData.Settings.Trading.PaperAssetDefaults);

        // Pre-check the symbols already in the run config. Build the full list from the active
        // exchange's known symbols; any config symbol not (yet) on the exchange is still added so
        // a saved selection is never silently dropped just because Fetch symbols wasn't run.
        var selected = new HashSet<string>(config.Symbols, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (GlobalData.ActiveExchange != null)
        {
            foreach (var (name, symbol) in GlobalData.ActiveExchange.SymbolListName)
            {
                if (seen.Add(name))
                    AddSymbol(name, selected.Contains(name), symbol.Volume);
            }
        }
        foreach (string name in config.Symbols)
        {
            if (seen.Add(name))
                AddSymbol(name, true);
        }

        _allSymbols.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        ApplyFilter();
        UpdateSummary();
    }


    private void AddSymbol(string name, bool isSelected, double volume = 0)
    {
        var item = new SymbolSelectionItem(name, isSelected, volume);
        item.PropertyChanged += OnSymbolItemChanged;
        _allSymbols.Add(item);
    }


    private void OnSymbolItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SymbolSelectionItem.IsSelected))
            UpdateSummary();
    }


    partial void OnSymbolFilterChanged(string value) => ApplyFilter();

    partial void OnShowOnlySelectedChanged(bool value) => ApplyFilter();


    private void ApplyFilter()
    {
        IEnumerable<SymbolSelectionItem> query = _allSymbols;
        string f = SymbolFilter?.Trim() ?? "";
        if (f.Length > 0)
            query = query.Where(s => s.Name.Contains(f, StringComparison.OrdinalIgnoreCase));
        if (ShowOnlySelected)
            query = query.Where(s => s.IsSelected);
        FilteredSymbols = new ObservableCollection<SymbolSelectionItem>(query);
    }


    private void UpdateSummary()
    {
        int n = _allSymbols.Count(s => s.IsSelected);
        SelectedSummary = $"{n} symbol(s) selected";
    }


    /// <summary>
    /// Replaces the current selection with exactly <paramref name="symbols"/>: used to pre-fill the
    /// dialog from an existing run's configuration ("Configure like this…") instead of
    /// CryptoScanBot-Emulator.json. A symbol not (yet) on the active exchange is added to the list as
    /// well, same as the constructor does, so it is never silently dropped.
    /// </summary>
    public void SelectSymbols(IEnumerable<string> symbols)
    {
        var selected = new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase);
        foreach (SymbolSelectionItem item in _allSymbols)
            item.IsSelected = selected.Remove(item.Name);
        // Whatever is left in "selected" was not in the list at all (not on the active exchange)
        foreach (string name in selected)
            AddSymbol(name, true);

        _allSymbols.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        ApplyFilter();
        UpdateSummary();
    }


    /// <summary>Select every symbol currently visible under the filter.</summary>
    [RelayCommand]
    private void SelectAllFiltered()
    {
        foreach (var s in FilteredSymbols)
            s.IsSelected = true;
    }


    /// <summary>Deselect every symbol currently visible under the filter.</summary>
    [RelayCommand]
    private void DeselectAllFiltered()
    {
        foreach (var s in FilteredSymbols)
            s.IsSelected = false;
    }


    /// <summary>
    /// Validates the inputs and, if valid, builds the run config and reports it via
    /// <paramref name="config"/>. On failure <see cref="ValidationMessage"/> explains why and
    /// the method returns false so the dialog stays open.
    /// </summary>
    public bool TryBuild(out EmulatorRunConfig config)
    {
        config = new EmulatorRunConfig();

        var symbols = _allSymbols.Where(s => s.IsSelected).Select(s => s.Name).ToList();
        if (symbols.Count == 0)
        {
            ValidationMessage = "Select at least one symbol.";
            return false;
        }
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

        // Start from what is on disk instead of from a fresh object. This window edits the symbols,
        // the period, the label, the base interval, the start capital and the paper balances, while
        // the file holds more than that: the algorithm selection of the sweep dialog, the barometer
        // switch, the window of the duplicate check and the sort of the results grid. Those four are
        // written by other places, and a fresh object silently put all of them back on their default
        // the moment somebody pressed OK here.
        //
        // Reloaded rather than kept from the constructor: this dialog can stay open while the results
        // grid saves a new sort, and the last one to press a button should not undo the other.
        config = RunConfigFile.Load();

        // Always pin the config to the active exchange — the engine looks the exchange up by
        // this name, and the emulator only ever drives the one bootstrapped exchange.
        config.ExchangeName = GlobalData.ActiveExchange?.Name ?? "";
        config.Symbols = symbols;
        // The date picker hands out a DateTime of kind Unspecified. Pin it to UTC: the replay
        // window is aligned in UTC and CandleTime.AlignFromDateTime calls ToUniversalTime(),
        // which would otherwise shift the window by the local time zone offset.
        config.FromDate = DateTime.SpecifyKind(FromDate.Value.Date, DateTimeKind.Utc);
        config.ToDate = DateTime.SpecifyKind(ToDate.Value.Date, DateTimeKind.Utc);
        config.Label = Label ?? "";
        config.BaseInterval = SelectedBaseInterval ?? "1m";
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
