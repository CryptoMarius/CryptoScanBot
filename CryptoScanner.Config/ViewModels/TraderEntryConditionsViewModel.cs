using CommunityToolkit.Mvvm.ComponentModel;

using CryptoScanner.Core.Settings;

namespace CryptoScanner.Config.ViewModels;

public partial class TraderEntryConditionsViewModel : ObservableObject
{
    // Entry conditions (all bool - EXACT match)
    [ObservableProperty]
    private bool _checkIncreasingRsi = false;

    [ObservableProperty]
    private bool _checkIncreasingMacd = false;

    // 0 = the strategy's own count of rising histogram candles
    [ObservableProperty]
    private int _increasingMacdCandles = 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StochRiseEnabled))]
    private bool _checkIncreasingStoch = false;

    // 0 or 1 = one candle, the original rule
    [ObservableProperty]
    private int _increasingStochCandles = 0;

    // Every step of %K bigger than the one before it (a curve)
    [ObservableProperty]
    private bool _increasingStochAccelerating = false;

    // %K at least this high on the step-in candle (short: at most 100 minus it), 0 = off
    [ObservableProperty]
    private decimal _increasingStochMinimumK = 0m;

    // Only %K above %D (short: below) is required, %K does not have to rise (fall)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StochRiseEnabled))]
    private bool _increasingStochAboveOnly = false;

    // The candle count and the curve only matter while %K has to rise
    public bool StochRiseEnabled => CheckIncreasingStoch && !IncreasingStochAboveOnly;

    [ObservableProperty]
    private bool _checkFurtherPriceMove = false;

    [ObservableProperty]
    private bool _checkTrendPrimaryDirection = false;

    [ObservableProperty]
    private int _TrendPrimaryDirectionCount = 2;

    [ObservableProperty]
    private bool _checkTrendSecondaryDirection = false;

    [ObservableProperty]
    private int _trendSecondaryDirectionCount = 2;

    [ObservableProperty]
    private bool _checkPriceAboveMa200 = false;

    // No short just above a 1h support (open point 46)
    [ObservableProperty]
    private bool _skipShortAboveSupport = false;

    [ObservableProperty]
    private decimal _supportMinimumRoomAtr = 0.5m;

    [ObservableProperty]
    private decimal _ma200MinDistancePercentage = 0m;

    [ObservableProperty]
    private int _ma200ConfirmationCandles = 0;

    [ObservableProperty]
    private int _entryWaitCandles = 0; // minutes; 0 = off

    [ObservableProperty]
    private decimal _entryMaxAdversePercentage = 0m; // %; 0 = no limit

    [ObservableProperty]
    private bool _waitForStochRecovery = false;

    [ObservableProperty]
    private bool _waitForRsiRecovery = false;

    // Stoch OS/OB strength gates
    [ObservableProperty]
    private int _stochExtremeLookback = 20;

    [ObservableProperty]
    private int _stochMinExtremeBars = 0;

    [ObservableProperty]
    private decimal _stochMinExtremeArea = 0m;

    [ObservableProperty]
    private decimal _stochMinExtremeZScore = 0m;

    public void LoadConfig(SettingsTrading settings)
    {
        LoadConfig(settings.EntryConditions);
    }

    public void LoadConfig(SettingsEntryConditions ec)
    {
        CheckIncreasingRsi = ec.CheckIncreasingRsi;
        CheckIncreasingMacd = ec.CheckIncreasingMacd;
        IncreasingMacdCandles = ec.IncreasingMacdCandles;
        CheckIncreasingStoch = ec.CheckIncreasingStoch;
        IncreasingStochCandles = ec.IncreasingStochCandles;
        IncreasingStochAccelerating = ec.IncreasingStochAccelerating;
        IncreasingStochMinimumK = ec.IncreasingStochMinimumK;
        IncreasingStochAboveOnly = ec.IncreasingStochAboveOnly;
        CheckFurtherPriceMove = ec.CheckFurtherPriceMove;
        CheckTrendPrimaryDirection = ec.CheckTrendPrimaryDirection;
        TrendPrimaryDirectionCount = ec.TrendPrimaryDirectionCount;
        CheckTrendSecondaryDirection = ec.CheckTrendSecondaryDirection;
        TrendSecondaryDirectionCount = ec.TrendSecondaryDirectionCount;
        CheckPriceAboveMa200 = ec.CheckPriceAboveMa200;
        Ma200MinDistancePercentage = ec.Ma200MinDistancePercentage;
        Ma200ConfirmationCandles = ec.Ma200ConfirmationCandles;
        SkipShortAboveSupport = ec.SkipShortAboveSupport;
        SupportMinimumRoomAtr = ec.SupportMinimumRoomAtr;
        EntryWaitCandles = ec.EntryWaitCandles;
        EntryMaxAdversePercentage = ec.EntryMaxAdversePercentage;
        WaitForStochRecovery = ec.WaitForStochRecovery;
        WaitForRsiRecovery = ec.WaitForRsiRecovery;

        StochExtremeLookback = ec.StochExtremeLookback;
        StochMinExtremeBars = ec.StochMinExtremeBars;
        StochMinExtremeArea = ec.StochMinExtremeArea;
        StochMinExtremeZScore = ec.StochMinExtremeZScore;
    }

    public void SaveConfig(SettingsTrading settings)
    {
        SaveConfig(settings.EntryConditions);
    }

    public void SaveConfig(SettingsEntryConditions ec)
    {
        ec.CheckIncreasingRsi = CheckIncreasingRsi;
        ec.CheckIncreasingMacd = CheckIncreasingMacd;
        ec.IncreasingMacdCandles = Math.Max(0, IncreasingMacdCandles);
        ec.CheckIncreasingStoch = CheckIncreasingStoch;
        ec.IncreasingStochCandles = Math.Max(0, IncreasingStochCandles);
        ec.IncreasingStochAccelerating = IncreasingStochAccelerating;
        ec.IncreasingStochMinimumK = Math.Clamp(IncreasingStochMinimumK, 0m, 100m);
        ec.IncreasingStochAboveOnly = IncreasingStochAboveOnly;
        ec.CheckFurtherPriceMove = CheckFurtherPriceMove;
        ec.CheckTrendPrimaryDirection = CheckTrendPrimaryDirection;
        ec.TrendPrimaryDirectionCount = TrendPrimaryDirectionCount;
        ec.CheckTrendSecondaryDirection = CheckTrendSecondaryDirection;
        ec.TrendSecondaryDirectionCount = TrendSecondaryDirectionCount;
        ec.CheckPriceAboveMa200 = CheckPriceAboveMa200;
        ec.Ma200MinDistancePercentage = Ma200MinDistancePercentage;
        ec.Ma200ConfirmationCandles = Ma200ConfirmationCandles;
        ec.SkipShortAboveSupport = SkipShortAboveSupport;
        ec.SupportMinimumRoomAtr = Math.Max(0m, SupportMinimumRoomAtr);
        ec.EntryWaitCandles = EntryWaitCandles;
        ec.EntryMaxAdversePercentage = EntryMaxAdversePercentage;
        ec.WaitForStochRecovery = WaitForStochRecovery;
        ec.WaitForRsiRecovery = WaitForRsiRecovery;

        ec.StochExtremeLookback = StochExtremeLookback;
        ec.StochMinExtremeBars = StochMinExtremeBars;
        ec.StochMinExtremeArea = StochMinExtremeArea;
        ec.StochMinExtremeZScore = StochMinExtremeZScore;
    }
}
