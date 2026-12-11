using CommunityToolkit.Mvvm.ComponentModel;

using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Settings;

namespace CryptoScanner.Config.ViewModels;

public partial class TraderEntryViewModel : ObservableObject
{
    private readonly Dictionary<string, CryptoOrderType> _orderTypeList = new()
    {
        { "Market order", CryptoOrderType.Market },
        { "Limit order", CryptoOrderType.Limit }
    };

    [ObservableProperty]
    private CryptoOrderType _entryOrderType = CryptoOrderType.Market; // enum (EXACT match)

    [ObservableProperty]
    private int _entryRemoveTime = 5; // int (EXACT match, in minutes)

    [ObservableProperty]
    private decimal _entryLimitOffsetPercentage = 0m;

    [ObservableProperty]
    private int _removeTimeoutPositionsAfterHours = 24;

    public Dictionary<string, CryptoOrderType> OrderTypeList => _orderTypeList;

    public void LoadConfig(SettingsTrading settings)
    {
        // An order type that is not in the list - a StopLimit or an Oco written by an older
        // build - leaves the combobox empty and would be written back untouched on OK.
        EntryOrderType = _orderTypeList.ContainsValue(settings.EntryOrderType) ? settings.EntryOrderType : CryptoOrderType.Market;
        EntryRemoveTime = settings.EntryRemoveTime;
        EntryLimitOffsetPercentage = settings.EntryLimitOffsetPercentage;
        RemoveTimeoutPositionsAfterHours = settings.RemoveTimeoutPositionsAfterHours;
    }

    public void SaveConfig(SettingsTrading settings)
    {
        settings.EntryOrderType = EntryOrderType;
        settings.EntryRemoveTime = EntryRemoveTime;
        settings.EntryLimitOffsetPercentage = EntryLimitOffsetPercentage;
        settings.RemoveTimeoutPositionsAfterHours = Math.Max(0, RemoveTimeoutPositionsAfterHours);
    }
}
