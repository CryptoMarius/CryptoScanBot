using CryptoScanner.Core.Contracts;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal.Indicators;

using Skender.Stock.Indicators;

namespace CryptoScanner.Analyzers.TrendBreak.Indicators;

/// <summary>
/// Runs the <see cref="TrendBreakCalculator"/> per symbol+interval and writes its value to the plugin
/// slot of CryptoData. No Skender hubs: the calculator also follows the trade of the strategy and the
/// step filter, which need the candles in order anyway, and the chart replays the same class.
/// </summary>
public class TrendBreakIndicatorExtension : IIndicatorExtension
{
    private TrendBreakCalculator? _calculator;
    private TrendBreakCalculator.Value _current;

    public void Init(IndicatorRegistry registry)
    {
        _calculator = new TrendBreakCalculator(TrendBreakPlugin.Settings);
    }

    public void OnCandleAdded(IQuote candle)
    {
        if (_calculator == null)
            return;
        _current = _calculator.Add(candle.Timestamp, candle.Open, candle.High, candle.Low, candle.Close, candle.Volume);
    }

    public void FillData(CryptoData data)
    {
        // Leave the slot empty during the warm-up, so the signal can tell "not ready" from a value.
        if (!_current.HasValue)
            return;

        data.SetPluginData(new TrendBreakCandleData
        {
            Ema = _current.Ema,
            Upper = _current.Upper,
            Lower = _current.Lower,
            Atr = _current.Atr,
            Signal = _current.Signal,
            Reason = _current.Reason,
            StopLossPercentage = _current.StopLossPercentage,
            TakeProfitPercentage = _current.TakeProfitPercentage,
        });
    }
}
