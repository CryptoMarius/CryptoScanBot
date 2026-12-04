namespace CryptoScanner.Analyzers.TrendBreak;

/// <summary>
/// The whole trend breakout rule, one candle at a time: the trend EMA, ATR(14) and ADX(14), the
/// highest high and lowest low of the previous candles, the average volume, the step filter and the
/// trade the strategy follows itself. The indicator extension feeds it the candles of one
/// symbol+interval, the chart overlay replays it over the candles it shows; both see the same thing.
/// <para>
/// The strategy follows its own trade on the candles (stop or take profit hit by the high or low of a
/// later candle), whether or not the trader opened it. That is what decides when the next signal may
/// come and what "the previous entry" of the step filter is, so it does not depend on slot limits,
/// other strategies or a restart of the scanner.
/// </para>
/// </summary>
public sealed class TrendBreakCalculator
{
    public const int AtrLength = 14;
    public const int AdxLength = 14;
    public const int VolumeLength = 20;

    // Reasons for "no signal" are shared strings, so a candle costs no allocation.
    public const string ReasonWarmUp = "indicators not ready";
    public const string ReasonTradeRunning = "the previous trade of the strategy is still running";
    public const string ReasonNoBreakout = "no close beyond the breakout level on the side of the trend EMA";
    public const string ReasonVolume = "volume too low";
    public const string ReasonAdx = "adx too low";
    public const string ReasonEmaDistance = "too close to the trend EMA";
    public const string ReasonStepFilter = "step filter: not beyond the previous entry on this side";
    public const string ReasonNoRisk = "no stop distance";

    /// <summary>The trade the strategy follows on the candles.</summary>
    public struct Trade
    {
        public bool Open;
        public int Side;            // 1 long, -1 short
        public DateTime Start;      // open time of the signal candle
        public double Entry;
        public double Stop;
        public double Target;
    }

    /// <summary>What one candle gives.</summary>
    public struct Value
    {
        public bool HasValue;
        public double Ema;
        public double Atr;
        public double? Adx;
        public double Upper;        // highest high of the previous candles
        public double Lower;        // lowest low of the previous candles
        public int Signal;          // 1 long, -1 short, 0 none
        public bool StepSkipped;    // a breakout that the step filter held back
        public string Reason;       // why there is no signal (empty with a signal)
        public decimal StopLossPercentage;
        public decimal TakeProfitPercentage;
        public Trade Trade;         // the trade as it stands after this candle
    }

    private readonly int _breakoutCandles;
    private readonly int _emaLength;
    private readonly double _stopAtr;
    private readonly double _takeProfitR;
    private readonly bool _stepFilter;
    private readonly double _minimumAdx;
    private readonly double _minimumEmaDistanceAtr;
    private readonly double _volumeMultiple;

    private readonly double[] _highs;
    private readonly double[] _lows;
    private readonly double[] _volumes = new double[VolumeLength];
    private int _rangeCount;
    private int _rangeNext;
    private int _volumeCount;
    private int _volumeNext;

    private double _emaSum;
    private int _emaCount;
    private double _ema = double.NaN;

    private readonly Rma _atr = new(AtrLength);
    private readonly Rma _plusDm = new(AdxLength);
    private readonly Rma _minusDm = new(AdxLength);
    private readonly Rma _dmiTr = new(AdxLength);
    private readonly Rma _adx = new(AdxLength);

    private bool _hasPrevious;
    private double _prevHigh;
    private double _prevLow;
    private double _prevClose;

    private double _lastLong = double.NaN;
    private double _lastShort = double.NaN;
    private Trade _trade;


    public TrendBreakCalculator(TrendBreakSettings settings)
        : this(settings.BreakoutCandles, settings.TrendEmaLength, (double)settings.StopLossAtr, (double)settings.TakeProfitR,
              settings.StepFilter, (double)settings.MinimumAdx, (double)settings.MinimumEmaDistanceAtr, (double)settings.VolumeMultiple)
    {
    }

    public TrendBreakCalculator(int breakoutCandles, int emaLength, double stopAtr, double takeProfitR, bool stepFilter,
        double minimumAdx = 0, double minimumEmaDistanceAtr = 0, double volumeMultiple = 0)
    {
        _breakoutCandles = Math.Max(1, breakoutCandles);
        _emaLength = Math.Max(1, emaLength);
        _stopAtr = stopAtr;
        _takeProfitR = takeProfitR;
        _stepFilter = stepFilter;
        _minimumAdx = minimumAdx;
        _minimumEmaDistanceAtr = minimumEmaDistanceAtr;
        _volumeMultiple = volumeMultiple;
        _highs = new double[_breakoutCandles];
        _lows = new double[_breakoutCandles];
    }


    /// <summary>Feed the next closed candle, in ascending order of time.</summary>
    public Value Add(DateTime openTime, decimal open, decimal high, decimal low, decimal close, decimal volume)
    {
        double h = (double)high;
        double l = (double)low;
        double c = (double)close;
        double v = (double)volume;

        // Indicators on this candle
        UpdateEma(c);
        double tr = _hasPrevious ? Math.Max(h - l, Math.Max(Math.Abs(h - _prevClose), Math.Abs(l - _prevClose))) : h - l;
        double atr = _atr.Add(tr);
        double? adx = null;
        if (_hasPrevious)
        {
            double up = h - _prevHigh;
            double down = _prevLow - l;
            double plus = _plusDm.Add(up > down && up > 0 ? up : 0);
            double minus = _minusDm.Add(down > up && down > 0 ? down : 0);
            double trDmi = _dmiTr.Add(tr);
            if (!double.IsNaN(plus) && !double.IsNaN(trDmi) && trDmi > 0)
            {
                double plusDi = 100 * plus / trDmi;
                double minusDi = 100 * minus / trDmi;
                double sum = plusDi + minusDi;
                double a = _adx.Add(sum > 0 ? 100 * Math.Abs(plusDi - minusDi) / sum : 0);
                if (!double.IsNaN(a))
                    adx = a;
            }
        }

        // The breakout levels and the average volume of the PREVIOUS candles, before this one joins them
        bool rangeReady = _rangeCount >= _breakoutCandles;
        double upper = double.NaN;
        double lower = double.NaN;
        if (rangeReady)
        {
            upper = _highs.Max();
            lower = _lows.Min();
        }
        double volumeAverage = _volumeCount >= VolumeLength ? _volumes.Average() : double.NaN;

        Value value = Evaluate(openTime, h, l, c, v, atr, adx, upper, lower, volumeAverage);

        // Now this candle joins the window of the next one
        _highs[_rangeNext] = h;
        _lows[_rangeNext] = l;
        _rangeNext = (_rangeNext + 1) % _breakoutCandles;
        if (_rangeCount < _breakoutCandles)
            _rangeCount++;
        _volumes[_volumeNext] = v;
        _volumeNext = (_volumeNext + 1) % VolumeLength;
        if (_volumeCount < VolumeLength)
            _volumeCount++;

        _prevHigh = h;
        _prevLow = l;
        _prevClose = c;
        _hasPrevious = true;
        return value;
    }


    private Value Evaluate(DateTime openTime, double h, double l, double c, double v, double atr, double? adx,
        double upper, double lower, double volumeAverage)
    {
        Value value = new() { Ema = _ema, Atr = atr, Adx = adx, Upper = upper, Lower = lower, Reason = ReasonWarmUp };
        if (double.IsNaN(_ema) || double.IsNaN(atr) || double.IsNaN(upper) || double.IsNaN(lower))
        {
            value.Trade = _trade;
            return value;
        }
        value.HasValue = true;

        // The step filter forgets the previous entry of a side once the close crosses the EMA
        if (c < _ema)
            _lastLong = double.NaN;
        if (c > _ema)
            _lastShort = double.NaN;

        // The trade the strategy follows: closed by a stop or take profit touched on this candle. On
        // the candle it closes a new entry may already come.
        if (_trade.Open)
        {
            bool isLong = _trade.Side == 1;
            bool stopHit = isLong ? l <= _trade.Stop : h >= _trade.Stop;
            bool targetHit = isLong ? h >= _trade.Target : l <= _trade.Target;
            if (stopHit || targetHit)
                _trade.Open = false;
            else
            {
                value.Reason = ReasonTradeRunning;
                value.Trade = _trade;
                return value;
            }
        }

        int side = 0;
        if (c > upper && c > _ema)
            side = 1;
        else if (c < lower && c < _ema)
            side = -1;
        if (side == 0)
        {
            value.Reason = ReasonNoBreakout;
            value.Trade = _trade;
            return value;
        }

        if (_volumeMultiple > 0 && !(v > _volumeMultiple * volumeAverage))
        {
            value.Reason = ReasonVolume;
            value.Trade = _trade;
            return value;
        }
        if (_minimumAdx > 0 && !(adx > _minimumAdx))
        {
            value.Reason = ReasonAdx;
            value.Trade = _trade;
            return value;
        }
        if (_minimumEmaDistanceAtr > 0 && Math.Abs(c - _ema) < _minimumEmaDistanceAtr * atr)
        {
            value.Reason = ReasonEmaDistance;
            value.Trade = _trade;
            return value;
        }
        if (_stepFilter)
        {
            double previous = side == 1 ? _lastLong : _lastShort;
            if (!double.IsNaN(previous) && (c - previous) * side <= 0)
            {
                value.Reason = ReasonStepFilter;
                value.StepSkipped = true;
                value.Trade = _trade;
                return value;
            }
        }

        double stop = c - side * _stopAtr * atr;
        double risk = Math.Abs(c - stop);
        if (!(risk > 0) || c <= 0)
        {
            value.Reason = ReasonNoRisk;
            value.Trade = _trade;
            return value;
        }

        _trade = new Trade
        {
            Open = true,
            Side = side,
            Start = openTime,
            Entry = c,
            Stop = stop,
            Target = c + side * _takeProfitR * risk,
        };
        if (side == 1)
            _lastLong = c;
        else
            _lastShort = c;

        decimal stopPercentage = (decimal)(100.0 * risk / c);
        value.Signal = side;
        value.Reason = "";
        value.StopLossPercentage = stopPercentage;
        value.TakeProfitPercentage = stopPercentage * (decimal)_takeProfitR;
        value.Trade = _trade;
        return value;
    }


    /// <summary>Replay the calculator over a list of candles (the chart), one value per candle.</summary>
    public static Value[] Compute(IReadOnlyList<CryptoScanner.Core.Model.CryptoCandle> candles, TrendBreakSettings settings)
    {
        var calculator = new TrendBreakCalculator(settings);
        var values = new Value[candles.Count];
        for (int i = 0; i < candles.Count; i++)
        {
            var c = candles[i];
            values[i] = calculator.Add(c.Timestamp, c.Open, c.High, c.Low, c.Close, c.Volume);
        }
        return values;
    }


    /// <summary>EMA seeded with the simple average of the first closes.</summary>
    private void UpdateEma(double close)
    {
        if (_emaCount < _emaLength)
        {
            _emaSum += close;
            _emaCount++;
            if (_emaCount == _emaLength)
                _ema = _emaSum / _emaLength;
            return;
        }
        _ema += (close - _ema) * 2.0 / (_emaLength + 1.0);
    }


    /// <summary>Wilder's moving average, seeded with the simple average of the first values.</summary>
    private sealed class Rma(int length)
    {
        private double _sum;
        private int _count;
        private double _value = double.NaN;

        public double Add(double x)
        {
            if (_count < length)
            {
                _sum += x;
                _count++;
                if (_count == length)
                    _value = _sum / length;
                return _value;
            }
            _value += (x - _value) / length;
            return _value;
        }
    }
}
