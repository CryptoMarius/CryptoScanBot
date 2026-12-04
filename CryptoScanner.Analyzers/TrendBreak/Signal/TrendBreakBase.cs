using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Signal;

namespace CryptoScanner.Analyzers.TrendBreak.Signal;

/// <summary>
/// Trend breakout. The whole rule (EMA side, breakout level, filters, step filter and the trade the
/// strategy follows itself) is decided by <see cref="TrendBreakCalculator"/> in the indicator
/// extension; this class only reads its verdict from the plugin slot and hands the stop and take
/// profit to the trader as percentages of the entry. One take profit for the whole position, no
/// DCA's.
/// </summary>
public class TrendBreakBase : SignalCreateBase
{
    private decimal? _slPercentage;
    private decimal? _tpPercentage;

    public override decimal? OverrideSlPercentage => _slPercentage;
    public override decimal? OverrideProfitPercentage => _tpPercentage;
    public override bool WithoutDca => true;


    public override bool IsSignal()
    {
        ExtraText = "";
        _slPercentage = null;
        _tpPercentage = null;

        var data = CandleLast.CandleData?.GetPluginData<TrendBreakCandleData>();
        if (data == null)
        {
            ExtraText = TrendBreakCalculator.ReasonWarmUp;
            return false;
        }

        int side = SignalSide == CryptoTradeSide.Long ? 1 : -1;
        if (data.Signal != side)
        {
            // A breakout to the other side is not a reason worth showing for this side.
            ExtraText = data.Signal == 0 ? data.Reason : TrendBreakCalculator.ReasonNoBreakout;
            return false;
        }

        _slPercentage = data.StopLossPercentage;
        _tpPercentage = data.TakeProfitPercentage;
        double level = side == 1 ? data.Upper : data.Lower;
        ExtraText = $"close beyond {level:N8}, ema {data.Ema:N8}, stop {data.StopLossPercentage:N2}%, tp {data.TakeProfitPercentage:N2}%";
        return true;
    }
}


public class TrendBreakLong : TrendBreakBase
{
}


public class TrendBreakShort : TrendBreakBase
{
}
