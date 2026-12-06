using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;

namespace CryptoScanner.Analyzers.StobbBand.Signal;

/// <summary>
/// The parts stobb.band adds to the stobb signal, shared by the long and the short class. Those two
/// derive from the plain stobb signals (so the band, stochastic and filter rules stay identical) and
/// only forward to the members here.
/// <para>
/// Everything is worked out on the signal candle and handed to the trader as a percentage from the
/// entry: the limit entry an ATR fraction behind the close, the DCAs in band widths, the stop-loss
/// beyond the average after the last DCA and the take profit on a level inside the band.
/// </para>
/// </summary>
internal sealed class StobbBandLevelsOfSignal
{
    public decimal? EntryPrice { get; private set; }
    public decimal? StopLossPercentage { get; private set; }
    public decimal? ProfitPercentage { get; private set; }
    /// <summary>With TakeProfitMoving: the opposite band of the signal candle, the safety net for Altrady.</summary>
    public decimal? SafetyNetProfitPercentage { get; private set; }
    public List<CryptoDcaEntry>? DcaList { get; private set; }


    public void Clear()
    {
        EntryPrice = null;
        StopLossPercentage = null;
        ProfitPercentage = null;
        SafetyNetProfitPercentage = null;
        DcaList = null;
    }


    /// <summary>
    /// Works out every level of the signal. False with a reason when a value is missing.
    /// </summary>
    public bool Calculate(SignalCreateBase signal, StobbBandSettings settings, out string text)
    {
        Clear();
        text = "";
        MyData last = signal.CandleLast;
        CryptoTradeSide side = signal.SignalSide;

        double? sma = last.CandleData?.Sma20;
        double? deviation = last.CandleData?.BollingerBandsDeviation;
        double? width = last.CandleData?.BollingerBandsPercentage;
        if (sma == null || deviation == null || width == null)
        {
            text = "no bollinger band values";
            return false;
        }

        decimal close = last.Candle.Close;
        decimal entry = close;

        // The limit entry: only for a limit order. A market order fills at the market, and the trader
        // sizes the entry on the signal price, so a price behind the close would buy the wrong amount.
        if (settings.EntryAtrFactor > 0)
        {
            if (GlobalData.Settings.Trading.EntryOrderType != CryptoOrderType.Limit)
            {
                text = ", ATR entry ignored, the entry order type is not Limit";
            }
            else
            {
                if (!AverageTrueRange(signal, 14, out decimal atr))
                {
                    text = "not enough candles for the ATR(14)";
                    return false;
                }

                entry = side == CryptoTradeSide.Long
                    ? close - settings.EntryAtrFactor * atr
                    : close + settings.EntryAtrFactor * atr;
                if (entry <= 0)
                {
                    text = "the ATR entry lies at or under zero";
                    return false;
                }
                EntryPrice = entry;
                text = $", limit {entry.ToString(signal.Symbol.PriceDisplayFormat)} ({settings.EntryAtrFactor} ATR)";
            }
        }

        decimal widthPercentage = (decimal)width.Value;
        var levels = StobbBandLevels.Calculate(side, entry, widthPercentage, settings.DcaBandWidths,
            settings.Dca1Factor, settings.Dca2Factor, settings.StopLossBandWidths);
        if (levels.DcaList.Count > 0)
            DcaList = levels.DcaList;
        StopLossPercentage = levels.StopLossPercentage;

        decimal lower = (decimal)(sma.Value - deviation.Value);
        decimal upper = (decimal)(sma.Value + deviation.Value);
        ProfitPercentage = StobbBandLevels.TakeProfitPercentage(side, entry, lower, upper,
            settings.TakeProfitBandPercentage, settings.TakeProfitMinimumPercentage);
        if (settings.TakeProfitMoving)
            SafetyNetProfitPercentage = StobbBandLevels.TakeProfitPercentage(side, entry, lower, upper,
                100m, settings.TakeProfitMinimumPercentage);

        if (DcaList != null)
            text += $", dca {string.Join("/", DcaList.Select(d => d.Percentage.ToString("N2")))}%";
        if (StopLossPercentage != null)
            text += $", sl {StopLossPercentage:N2}%";
        if (ProfitPercentage != null)
            text += $", tp {ProfitPercentage:N2}%";
        return true;
    }


    /// <summary>
    /// The take profit of an open position when it moves with the band (TakeProfitMoving): the same
    /// level in the band of the last closed candle, as a percentage from the break-even price and
    /// never closer to it than TakeProfitMinimumPercentage. Null when the band is not known.
    /// </summary>
    public static decimal? MovingTakeProfitPercentage(SignalCreateBase signal, StobbBandSettings settings, decimal breakEvenPrice)
    {
        if (!settings.TakeProfitMoving || breakEvenPrice <= 0)
            return null;
        double? sma = signal.CandleLast?.CandleData?.Sma20;
        double? deviation = signal.CandleLast?.CandleData?.BollingerBandsDeviation;
        if (sma == null || deviation == null)
            return null;
        decimal lower = (decimal)(sma.Value - deviation.Value);
        decimal upper = (decimal)(sma.Value + deviation.Value);
        return StobbBandLevels.TakeProfitPercentage(signal.SignalSide, breakEvenPrice, lower, upper,
            settings.TakeProfitBandPercentage, settings.TakeProfitMinimumPercentage);
    }


    /// <summary>
    /// At least <c>VolumeCandlesMinimum</c> of the last <c>VolumeCandlesLookback</c> candles (the
    /// signal candle included) have volume, and the signal candle itself has.
    /// </summary>
    public static bool VolumeOkay(SignalCreateBase signal, StobbBandSettings settings, out string text)
    {
        text = "";
        if (settings.VolumeCandlesMinimum <= 0)
            return true;

        if (signal.CandleLast.Candle.Volume <= 0)
        {
            text = "the signal candle has no volume";
            return false;
        }

        int lookback = Math.Max(settings.VolumeCandlesMinimum, settings.VolumeCandlesLookback);
        int withVolume = 0;
        MyData? walk = signal.CandleLast;
        for (int i = 0; i < lookback; i++)
        {
            if (walk!.Candle.Volume > 0)
                withVolume++;
            if (i == lookback - 1)
                break;
            if (!signal.GetPrevCandle(walk, out walk) || walk == null)
            {
                text = $"not enough candles for the volume check ({i + 1} of {lookback})";
                return false;
            }
        }

        if (withVolume < settings.VolumeCandlesMinimum)
        {
            text = $"only {withVolume} of the last {lookback} candles have volume (minimum {settings.VolumeCandlesMinimum})";
            return false;
        }
        return true;
    }


    /// <summary>
    /// The average true range over the last <paramref name="length"/> candles, the signal candle
    /// included: the plain average of the true ranges.
    /// </summary>
    private static bool AverageTrueRange(SignalCreateBase signal, int length, out decimal atr)
    {
        atr = 0m;
        decimal sum = 0m;
        MyData? walk = signal.CandleLast;
        for (int i = 0; i < length; i++)
        {
            if (!signal.GetPrevCandle(walk, out MyData? previous) || previous == null)
                return false;
            decimal high = walk!.Candle.High;
            decimal low = walk.Candle.Low;
            decimal previousClose = previous.Candle.Close;
            sum += Math.Max(high - low, Math.Max(Math.Abs(high - previousClose), Math.Abs(low - previousClose)));
            walk = previous;
        }

        if (sum <= 0)
            return false;
        atr = sum / length;
        return true;
    }
}
