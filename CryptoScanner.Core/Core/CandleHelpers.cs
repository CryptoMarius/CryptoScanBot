using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Trader;

using System.Globalization;
using System.Text;

namespace CryptoScanner.Core.Core;

public static class Helper
{

    public static DateTime ToDateTime(this long? unixDate)
    {
        if (unixDate == null)
            throw new Exception("GetUnixDate null argument");
        DateTime datetime = DateTimeOffset.FromUnixTimeSeconds((long)unixDate).UtcDateTime;
        return datetime;
    }

    public static DateTime GetExpirationDate(this CryptoSignal signal, CryptoInterval interval)
    {
        // No more per-strategy bonus here. Zone strategies (dlz, fvg, smc) used to get 5x because
        // signal.Interval reported the 1m interval they are evaluated on instead of the zone's own
        // interval, making a single RemoveSignalAfterxCandles window far too short; fixed 31-05-2026
        // (signal classes now report the zone's own interval back) and 02-11-2026 (the expiration is
        // computed after that interval is set). Trend/trend.secondary had the same 5x, but the reason
        // they can stay on the lookout for a pullback far longer than this window is a matter for the
        // strategy's own give-up logic (SignalTrendLongBase.GiveUpStrategy), not for how long the
        // notification stays visible here.
        return signal.CloseDate.AddMinutes(GlobalData.Settings.General.RemoveSignalAfterxCandles * interval.Duration);
    }

    public static decimal ConvertRadiansToDegrees(this decimal radians)
    {
        double degrees = (double)radians * (180 / Math.PI);
        return (decimal)degrees;
    }


    public static decimal ConvertDegreesToRadians(this decimal degrees)
    {
        double radians = (double)degrees * (Math.PI / 180);
        return (decimal)radians;
    }


    /// <summary>Remove trailing zeroes on the decimal.</summary>
    /// <param name="value">The value to normalize.</param>
    /// From the CryptoAdvisor sources, thanks!
    /// <returns>1.230000 becomes 1.23</returns>
    public static decimal Normalize(this decimal value)
    {
        return value / 1.000000000000000000000000000000000m;
    }


    public static string OhlcText(this CryptoCandle candle, CryptoSymbol symbol, CryptoInterval interval,
        string fmt, bool includeSymbol = false, bool includeInterval = false, bool includeVolume = false)
    {
        // Include the next time so it is clear what candle has focus (it saves a lot of questions)
        DateTime date = candle.OpenTime.ToDateTime();
        string s = date.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + "-" + date.AddMinutes(interval.Duration).ToLocalTime().ToString("HH:mm");

        if (includeSymbol)
            s += " " + symbol.Name;

        if (includeInterval)
            s = s + " interval=" + interval.Name;

        //if (fmt == "N0")
        //  fmt = "N2";

        s = s + " open=" + candle.Open.ToString(fmt);
        s = s + " high=" + candle.High.ToString(fmt);
        s = s + " low=" + candle.Low.ToString(fmt);
        s = s + " close=" + candle.Close.ToString(fmt);
        if (includeVolume)
        {
            s = s + " volume=" + candle.Volume.ToString();
        }
        return s;
    }

    /// <summary>
    /// Remove any trailing 0's
    /// </summary>
    /// <param name="value"></param>
    /// <param name="fmt"></param>
    /// <returns></returns>
    public static string ToString0(this decimal? value, string fmt = "N8")
    {
        // Een alternatief hievoor is de Normalize() functie herboven
        // (maar dat zal qua performance niet veel uitmaken denk ik)
        string text = value.HasValue ? ((decimal)value).ToString(fmt) : "0"; //GetSymbolData the stock string

        //If there is a decimal point present
        string seperator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        if (text.Contains(seperator))
        {
            //Remove all trailing zeros
            text = text.TrimEnd('0');

            //If all we are left with is a decimal point
            if (text.EndsWith(seperator)) //then remove it
                text = text.TrimEnd(seperator[0]);
        }

        return text;
    }

    public static string ToString0(this double? value, string fmt = "N8")
    {
        // Een alternatief hievoor is de Normalize() functie herboven
        // (maar dat zal qua performance niet veel uitmaken denk ik)
        string text = value.HasValue ? ((double)value).ToString(fmt) : "0"; //GetSymbolData the stock string

        //If there is a decimal point present
        string seperator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        if (text.Contains(seperator))
        {
            //Remove all trailing zeros
            text = text.TrimEnd('0');

            //If all we are left with is a decimal point
            if (text.EndsWith(seperator)) //then remove it
                text = text.TrimEnd(seperator[0]);
        }

        return text;
    }

    /// <summary>
    /// Remove any trailing 0's
    /// </summary>
    /// <param name="value"></param>
    /// <param name="fmt"></param>
    /// <returns></returns>
    public static string ToString0(this decimal value, string fmt = "N15")
    {
        string text = value.ToString(fmt); //GetSymbolData the stock string

        //If there is a decimal point present
        string seperator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        if (text.Contains(seperator))
        {
            //Remove all trailing zeros
            text = text.TrimEnd('0');

            //If all we are left with is a decimal point
            if (text.EndsWith(seperator)) //then remove it
                text = text.TrimEnd(seperator[0]);
        }

        return text;
    }


    public static string ToString0(this double value, string fmt = "N15")
    {
        string text = value.ToString(fmt); //GetSymbolData the stock string

        //If there is a decimal point present
        string seperator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        if (text.Contains(seperator))
        {
            //Remove all trailing zeros
            text = text.TrimEnd('0');

            //If all we are left with is a decimal point
            if (text.EndsWith(seperator)) //then remove it
                text = text.TrimEnd(seperator[0]);
        }

        return text;
    }



    /// <summary>
    /// Clamp a decimal to a min and max value
    /// </summary>
    /// <param name="minValue">Min value</param>
    /// <param name="maxValue">Max value</param>
    /// <param name="stepSize">Smallest unit value should be evenly divisible by</param>
    /// <param name="value">Value to clamp</param>
    /// Uit de CryptoAdvisor sources, thanks!
    /// <returns>Clamped value</returns>
    public static decimal Clamp(this decimal value, decimal minValue, decimal maxValue, decimal? stepSize)
    {
        return ClampCore(value, minValue, maxValue, stepSize, RoundingDirection.Down, out _);
    }


    /// <summary>
    /// Clamp a PRICE to a min and max value. Which way it is put onto the tick grid is decided by
    /// Settings.Trading.PriceRounding together with <paramref name="side"/>.
    /// </summary>
    /// <param name="minValue">Min value</param>
    /// <param name="maxValue">Max value</param>
    /// <param name="tickSize">Smallest unit value should be evenly divisible by</param>
    /// <param name="value">Value to clamp</param>
    /// <param name="side">Side of the trade this price belongs to; decides up or down for the two
    /// direction-aware settings and is ignored by the other two</param>
    /// <returns>Clamped value</returns>
    /// <remarks>
    /// Rounding down is right for a QUANTITY - up could cost more than the balance holds, and the
    /// exchange rejects anything that is not a multiple of the step - but for a price it is the one
    /// setting that treats a long and a short differently, because "down" is towards the entry on one
    /// side and away from it on the other.
    /// <para>
    /// Measured over 50.683 positions of the emulator runs 98-163, on a nominal target of 1.8%: the
    /// long target landed at 1.78772% and the short at 1.81225%, while the average half tick over
    /// those same positions is 0.01220%. Equal, opposite, and matching the half tick to three
    /// decimals. That is 43% of the gap in target distance between the two sides and about 0.27
    /// percentage points of the gap in win rate - a real share of it, but not all of it: the rest is
    /// the arithmetic of the anchor.
    /// </para>
    /// <para>
    /// The three other settings all treat long and short the same. Nearest leaves no systematic shift
    /// at all; AgainstPosition and FavourPosition shift every price by half a tick on average, the
    /// first away from what the position wants and the second towards it. See CryptoPriceRounding.
    /// </para>
    /// <para>
    /// Exactly halfway rounds up under Nearest. That is a hair's width on a tick and only reachable
    /// when the value is an exact multiple of half a tick.
    /// </para>
    /// </remarks>
    public static decimal ClampPrice(this decimal value, CryptoTradeSide side, decimal minValue, decimal maxValue, decimal? tickSize)
    {
        return ClampCore(value, minValue, maxValue, tickSize, ResolveRounding(side), out _);
    }


    /// <summary>
    /// The same as <see cref="ClampPrice(decimal, CryptoTradeSide, decimal, decimal, decimal?)"/>, and
    /// also tells whether the price had to be moved onto <paramref name="minValue"/> or
    /// <paramref name="maxValue"/>. Rounding onto the tick grid does not count, only the limits do.
    /// <para>
    /// A price that is moved onto a limit is no longer the price that was asked for. On 27-06-2026
    /// LABUSDT.PERP (maximum price 20.0) went short at 19.792: both DCA's (20.74 and 21.73) and the
    /// stop were put on 20.0, and the first candle that reached 20 filled all three at once - the
    /// whole ladder in and straight out again on a rise of 1.4%. The entry check uses this to refuse
    /// such a position instead.
    /// </para>
    /// </summary>
    /// <param name="outsideLimits">True when the price lay beyond the minimum or the maximum</param>
    public static decimal ClampPrice(this decimal value, CryptoTradeSide side, decimal minValue, decimal maxValue, decimal? tickSize, out bool outsideLimits)
    {
        return ClampCore(value, minValue, maxValue, tickSize, ResolveRounding(side), out outsideLimits);
    }


    /// <summary>
    /// Turns the setting plus the side of the trade into one of three plain rounding directions.
    /// Kept separate so the decision is in one readable place instead of spread over the call sites.
    /// </summary>
    private static RoundingDirection ResolveRounding(CryptoTradeSide side)
    {
        return GlobalData.Settings.Trading.PriceRounding switch
        {
            CryptoPriceRounding.Nearest => RoundingDirection.Nearest,
            // Away from what the position wants: a long is helped by a lower price, so up hurts it.
            CryptoPriceRounding.AgainstPosition => side == CryptoTradeSide.Long ? RoundingDirection.Up : RoundingDirection.Down,
            CryptoPriceRounding.FavourPosition => side == CryptoTradeSide.Long ? RoundingDirection.Down : RoundingDirection.Up,
            // CryptoPriceRounding.Down, and anything unknown, keeps the original behaviour.
            _ => RoundingDirection.Down,
        };
    }


    private enum RoundingDirection
    {
        Down,
        Up,
        Nearest,
    }


    private static decimal ClampCore(decimal value, decimal minValue, decimal maxValue, decimal? stepSize, RoundingDirection direction, out bool outsideLimits)
    {
        outsideLimits = false;

        // TODO: Bybit heeft geen min- of maxPrice!?
        // Deze moeten dus nullable worden en moeten hieronder gecontroleerd worden

        if (minValue < 0)
            throw new ArgumentOutOfRangeException(nameof(minValue));
        else if (maxValue < 0)
            throw new ArgumentOutOfRangeException(nameof(maxValue));
        else if (value < 0)
            throw new ArgumentOutOfRangeException(nameof(value));
        // Only a maximum that is actually set can be held against the minimum. Zero means "no
        // maximum" further down in this method, and an exchange that publishes a minimum quantity
        // but no maximum is the ordinary case rather than the exception: Alpaca, Bitvavo, BitMart
        // and Mexc all end up that way, and HyperLiquid now joins them. Comparing the two whatever
        // the maximum was made every one of those throw on the first order it sized.
        else if (maxValue > 0)
            ArgumentOutOfRangeException.ThrowIfGreaterThan(minValue, maxValue, nameof(minValue));

        if (stepSize.HasValue)
        {
            if (stepSize < 0)
                throw new ArgumentOutOfRangeException(nameof(stepSize));
            decimal mod = value % stepSize.Value;
            value -= mod;
            // Decimal remainder is exact, so no epsilon is needed here. mod is zero when the value
            // was already on the grid, and then no direction may move it - rounding "up" a value
            // that needs no rounding would add a whole tick out of nowhere.
            if (mod > 0)
            {
                if (direction == RoundingDirection.Up)
                    value += stepSize.Value;
                else if (direction == RoundingDirection.Nearest && mod + mod >= stepSize.Value)
                    value += stepSize.Value;
            }
        }

        if (maxValue > 0 && value > maxValue)
        {
            value = maxValue;
            outsideLimits = true;
        }

        if (value < minValue)
        {
            value = minValue;
            outsideLimits = true;
        }

        return value.Normalize();
    }


    public static void ClearSignals(this CryptoSymbol symbol)
    {
        foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
            symbolInterval.SignalList.Clear();
    }

    // Clear signals on the given interval and all lower intervals
    public static void ClearSignalsUpTo(this CryptoSymbol symbol, uint duration)
    {
        foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
        {
            if (symbolInterval.Interval!.Duration <= duration)
                symbolInterval.SignalList.Clear();
        }
    }


    public static bool IsBarometerSymbol(this CryptoSymbol symbol)
    {
        return symbol.Base.StartsWith('$'); // de $BMV (Volume) of $BMP (Price)
        //return ((symbol.Base.Equals(Constants.SymbolNameBarometerPrice)) || (symbol.Base.Equals(Constants.SymbolNameBarometerVolume));
    }


    public static bool CheckValidMinimalVolume(this CryptoSymbol symbol, CandleTime candleStart, uint candleDuration, out string text)
    {
        if (symbol.QuoteData!.MinimalVolume > 0)
        {
            // Controleer of de munt actief is (beetje raar)
            if (!symbol.QuoteData.FetchCandles)
            {
                text = string.Format("{0} not fetching candles for this quote", symbol.Name);
                return false;
            }

            // Controleer of er genoeg volume is (van de afgelopen 24 uur)
            if (symbol.Volume < symbol.QuoteData.MinimalVolume)
            {
                text = $"{symbol.Name} 24 hour volume {symbol.Volume.ToString0()} below minimum {symbol.QuoteData.MinimalVolume.ToString0()}";
                return false;
            }

            // Check the volume of multiple day's (so we know its not just a stupid temporary spike in volume)
            if (GlobalData.Settings.Signal.CheckVolumeOverPeriod) // Need setting?
            {
                CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1d);
                if (symbolInterval.CandleList.Count > 0)
                {
                    CandleTime unixDate = IntervalTools.StartOfIntervalCandle2(candleStart, candleDuration, symbolInterval.Interval.Duration);
                    //DateTime candleStartCheck = CandleTools.GetUnixDate(candleStart);
                    CandleTime loop = unixDate;
                    int count = GlobalData.Settings.Signal.CheckVolumeOverDays;
                    while (count > 0)
                    {
                        //DateTime loopCheck = CandleTools.GetUnixDate(loop);
                        if (symbolInterval.CandleList.TryGetValue(loop, out CryptoCandle candle))
                        {
                            if (candle.Volume < (decimal)symbol.QuoteData.MinimalVolume)
                            {
                                text = $"{symbol.Name} volume in the last {GlobalData.Settings.Signal.CheckVolumeOverDays} days not above {symbol.QuoteData.MinimalVolume.ToString0()}";
                                return false;
                            }

                            // to the previous day
                            if (!symbolInterval.CandleList.TryGetValue(candle.OpenTime - symbolInterval.Interval.Duration, out _))
                            {
                                text = "Method enough volume - no 10 day's of candles available";
                                return false;
                            }
                        }
                        loop -= symbolInterval.Interval.Duration;
                        count--;
                    }
                }
            }

        }

        text = "";
        return true;
    }

    public static bool CheckValidMinimalPrice(this CryptoSymbol symbol, out string text)
    {
        // Controleer of de munt actief is (beetje raar)
        if (!symbol.QuoteData.FetchCandles)
        {
            text = string.Format("{0} Er worden geen candles opgehaald", symbol.Name);
            return false;
        }

        // Controleer de prijs van de munt
        if (symbol.QuoteData.MinimalPrice > 0 && symbol.LastPrice < symbol.QuoteData.MinimalPrice)
        {
            text = string.Format("{0} Prijs {1} onder het minimum {2}", symbol.Name, symbol.LastPrice.ToString0(), symbol.QuoteData.MinimalPrice.ToString0());
            return false;
        }

        text = "";
        return true;
    }


    public static bool IsBetween<T>(this T item, T start, T end)
    {
        return Comparer<T>.Default.Compare(item, start) >= 0
            && Comparer<T>.Default.Compare(item, end) <= 0;
    }



    public static bool InsideBoundaries(this CryptoSymbol symbol, decimal? quantity, decimal? price, out string text)
    {
        if (quantity.HasValue)
        {
            if (quantity < symbol.QuantityMinimum)
            {
                text = string.Format("ERROR minimum quantity {0} < {1}", quantity.ToString0("N6"), symbol.QuantityMinimum.ToString0());
                return false;
            }
            if (symbol.QuantityMaximum > 0 && quantity > symbol.QuantityMaximum)
            {
                text = string.Format("ERROR maximum quantity {0} > {1}", quantity.ToString0("N6"), symbol.QuantityMaximum.ToString0());
                return false;
            }
        }


        if (price.HasValue)
        {
            if (price < symbol.PriceMinimum)
            {
                text = string.Format("ERROR minimum price {0} < {1}", price.ToString0("N6"), symbol.PriceMinimum.ToString0());
                return false;
            }
            if (symbol.PriceMaximum > 0 && price > symbol.PriceMaximum)
            {
                text = string.Format("ERROR maximum price {0} > {1}", price.ToString0("N6"), symbol.PriceMaximum.ToString0());
                return false;
            }
        }


        //if (quantity.HasValue && price.HasValue)
        //{
        //    // En product van de twee
        //    if (price * quantity <= symbol.MinNotional)
        //    {
        //        //(buyPrice * buyQuantity).ToString0()
        //        text = string.Format("ERROR minimal notation {0} * {1} <= {2}", quantity.ToString0("N6"), price.ToString0("N6"), symbol.MinNotional.ToString0());
        //        return false;
        //    }
        //}

        text = "";
        return true;
    }


    public static void ShowAssets(Model.CryptoExchange activeExchange, StringBuilder stringBuilder, out decimal valueUsdt, out decimal valueBtc)
    {
        valueBtc = 0;
        valueUsdt = 0;

        var exchange = GlobalData.ActiveExchange;
        if (exchange != null)
        {
            // The exchange may not trade USDT at all - Bybit EU Spot and HyperLiquid Perpetual keep
            // their balances in USDC, Coinbase Spot and Kraken Perpetual in USD, Bitvavo Spot in EUR.
            // A hardcoded "USDT" check left this total at zero for those exchanges, the same failure
            // mode AssetSnapshotTools.ResolveReferenceCoin() was written to fix for the capital line
            // on 22-09-2026 - reuse it here instead of a second, separate guess.
            string referenceCoin = AssetSnapshotTools.ResolveReferenceCoin();

            activeExchange.Data.AssetListSemaphore.Wait();
            {
                try
                {
                    try
                    {
                        stringBuilder.AppendLine("Assets:");

                        //AddTextToLogTab("Assets changed");
                        // OrderBy: ConcurrentDictionary has no guaranteed order (unlike the old SortedList), sort here for a stable, readable log.
                        foreach (CryptoAsset asset in activeExchange.Data.AssetList.Values.OrderBy(a => a.Name))
                        {
                            // The generic ToString0() default (N15) shows every digit the internal
                            // calculation of Locked/Free carries, instead of the precision the coin is
                            // actually shown in elsewhere (N2 for USDT/USDC/EUR, N8 for the rest).
                            string displayFormat = GlobalData.Settings.QuoteCoins.TryGetValue(asset.Name, out CryptoQuoteData? quoteData)
                                ? quoteData.DisplayFormat
                                : "N8";

                            if (asset.Total.ToString0(displayFormat) == asset.Free.ToString0(displayFormat))
                                stringBuilder.AppendLine(string.Format("{0} {1}", asset.Name, asset.Total.ToString0(displayFormat)));
                            else
                                stringBuilder.AppendLine(string.Format("{0} {1} Free={2}", asset.Name, asset.Total.ToString0(displayFormat), asset.Free.ToString0(displayFormat)));


                            CryptoSymbol? symbol;
                            if (asset.Name == referenceCoin)
                                valueUsdt += asset.Total;
                            else if (exchange.TryGetSymbolByPair(asset.Name + referenceCoin, out symbol))
                            {
                                if (symbol.LastPrice.HasValue)
                                    valueUsdt += (decimal)symbol.LastPrice * asset.Total;
                            }
                            else if (exchange.TryGetSymbolByPair(referenceCoin + asset.Name, out symbol))
                            {
                                if (symbol.LastPrice.HasValue)
                                    valueUsdt += asset.Total / (decimal)symbol.LastPrice;
                            }


                            if (asset.Name == "BTC")
                                valueBtc += asset.Total;
                            else if (exchange.TryGetSymbolByPair(asset.Name + "BTC", out symbol))
                            {
                                if (symbol.LastPrice.HasValue)
                                    valueBtc += (decimal)symbol.LastPrice * asset.Total;
                            }
                            else if (exchange.TryGetSymbolByPair("BTC" + asset.Name, out symbol))
                            {
                                if (symbol.LastPrice.HasValue)
                                    valueBtc += asset.Total / (decimal)symbol.LastPrice;
                            }
                        }
                        stringBuilder.AppendLine(string.Format("Total {0}={1} BTC=₿{2}", referenceCoin, valueUsdt.ToString0("N2"), valueBtc.ToString0("N8")));
                    }
                    catch (Exception error)
                    {
                        stringBuilder.AppendLine(string.Format("ERROR assets " + error.ToString()));
                        ScannerLog.Logger.Error(error, "ERROR assets");
                    }
                    // Dat doet de aanroepende partij (telegram of knop Show wallets)
                    //GlobalData.AddTextToLogTab(stringBuilder.ToString());
                }
                finally
                {
                    activeExchange.Data.AssetListSemaphore.Release();
                }
            }
        }
    }


    public static void ShowPosition(StringBuilder stringBuilder, CryptoPosition position)
    {
        decimal investedInTrades = position.Invested - position.Returned;
        string s = $"{position.Symbol.Name} {position.Side} {investedInTrades.ToString(position.Symbol.QuoteData.DisplayFormat)} " +
            //$"{position.MarketValue().ToString(position.Symbol.QuoteData.DisplayFormat)} " +
            $"{position.CurrentBreakEvenPercentage():N2}%";

        if (position.PartCount > 0)
            s += " " + position.PartCountText();
        stringBuilder.AppendLine(s);
    }


    public static void ShowPositions(StringBuilder stringBuilder)
    {
        int positionTotal = 0;
        if (GlobalData.ActiveExchange != null)
        {
            if (GlobalData.ActiveExchange.Data.PositionList.Count != 0)
            {
                int positionCount = 0;
                foreach (var position in GlobalData.ActiveExchange.Data.PositionList.Values)
                {
                    //De muntparen toevoegen aan de userinterface
                    ShowPosition(stringBuilder, position);
                    positionCount++;
                    positionTotal++;
                }
                stringBuilder.AppendLine(string.Format("{0} posities", positionCount));
            }
        }
        if (positionTotal == 0)
            stringBuilder.AppendLine("no posities");
    }
}
