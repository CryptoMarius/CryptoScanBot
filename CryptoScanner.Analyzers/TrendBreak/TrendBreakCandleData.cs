namespace CryptoScanner.Analyzers.TrendBreak;

/// <summary>
/// The trend breakout values of one candle, computed once by
/// <see cref="Indicators.TrendBreakIndicatorExtension"/> and shared by the long and short signal.
/// Only attached once the indicators are ready, so a missing slot means "no value", never "zero".
/// </summary>
public sealed class TrendBreakCandleData
{
    /// <summary>The trend EMA of the close.</summary>
    public double Ema { get; set; }

    /// <summary>The highest high of the previous candles (the candle itself not included).</summary>
    public double Upper { get; set; }

    /// <summary>The lowest low of the previous candles (the candle itself not included).</summary>
    public double Lower { get; set; }

    /// <summary>ATR(14), Wilder.</summary>
    public double Atr { get; set; }

    /// <summary>1 long, -1 short, 0 no signal on this candle.</summary>
    public int Signal { get; set; }

    /// <summary>Why there is no signal (empty with a signal).</summary>
    public string Reason { get; set; } = "";

    /// <summary>Stop loss distance in percent of the close (0..100), only with a signal.</summary>
    public decimal StopLossPercentage { get; set; }

    /// <summary>Take profit distance in percent of the close (0..100), only with a signal.</summary>
    public decimal TakeProfitPercentage { get; set; }
}
