using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.Core.Core;

public class SymbolTools
{
    protected Model.CryptoExchange Exchange;
    protected CryptoSymbol Symbol;
    protected CryptoSymbolInterval SymbolInterval;
    protected CryptoInterval Interval;
    protected CryptoQuoteData QuoteData;
    protected CryptoCandleList Candles;


    public SymbolTools(CryptoSymbol symbol, CryptoInterval interval)
    {
        Symbol = symbol;
        Exchange = symbol.Exchange;
        Interval = interval;
        QuoteData = symbol.QuoteData;
        SymbolInterval = Symbol.GetSymbolInterval(Interval.IntervalPeriod);
        Candles = SymbolInterval.CandleList;
    }


    public static bool CheckValidMinimalVolume(CryptoSymbol symbol, CandleTime candleStart, uint candleDuration, out string reaction)
    {
        //Indien volume regels : Voldoende volume -> nee = signaal negeren
        //In principe is dit bij de CC signals al gedaan, maar een tweede keer kan geen kwaad
        if (!symbol.CheckValidMinimalVolume(candleStart, candleDuration, out string text))
        {
            reaction = text;
            return false;
        }

        reaction = "";
        return true;
    }


    public static bool CheckValidMinimalPrice(CryptoSymbol symbol, out string reaction)
    {
        //Indien prijs regels : Prijs hoog genoeg (geen barcode chart)
        //In principe is dit bij de CC signals al gedaan, maar een tweede keer kan geen kwaad
        if (!symbol.CheckValidMinimalPrice(out string text))
        {
            reaction = text;
            return false;
        }

        reaction = "";
        return true;
    }


    public static bool CheckSymbolBlackListOversold(CryptoSymbol symbol, CryptoTradeSide mode, out string reaction)
    {
        //Als de muntpaar op de zwarte lijst staat dit signaal overslagen
        //Indien blacklist: Staat de muntpaar op de blacklist -> ja = signaal negeren
        if (TradingConfig.Signals[mode].InBlackList(symbol.Name) == MatchBlackAndWhiteList.Present)
        {
            reaction = "Symbol zit in de black list";
            return false;
        }

        reaction = "";
        return true;
    }


    public static bool CheckSymbolWhiteListOversold(CryptoSymbol symbol, CryptoTradeSide mode, out string reaction)
    {
        // Als de muntpaar niet op de toegelaten lijst staat dit signaal overslagen
        // Indien whitelist: Staat de muntpaar op de whitelist -> nee = signaal negeren
        if (TradingConfig.Signals[mode].InWhiteList(symbol.Name) == MatchBlackAndWhiteList.NotPresent)
        {
            reaction = "Symbol zit niet in de white list";
            return false;
        }

        reaction = "";
        return true;
    }


    public static bool CheckMinimumTickPercentage(CryptoSymbol symbol, out string reaction)
    {
        // Munten waarvan de ticksize percentage groot is (barcode charts)
        if (symbol.LastPrice == null)
        {
            // Er zijn nogal wat van die flut munten, laat de tekst maar achterwege
            reaction = $"{symbol.Name} No lastPrice";
            return false;
        }

        decimal barcodePercentage = 100 * symbol.PriceTickSize / symbol.LastPrice.Value;
        if (barcodePercentage > GlobalData.Settings.Signal.MinimumTickPercentage)
        {
            // Er zijn nogal wat van die flut munten, laat de tekst maar achterwege
            reaction = string.Format("{0} Tick percentage te hoog {1:N3} (removed)", symbol.Name, barcodePercentage);
            return false;
        }

        reaction = "";
        return true;
    }



    /// <summary>
    /// Is er nog een slot beschikbaar (het aantal openstaande posities in 1 munt)
    /// </summary>
    public static bool CheckAvailableSlotsSymbol(Model.CryptoExchange activeExchange, CryptoSymbol symbol, int slotLimit, out string reaction)
    {
        // Zijn er slots beschikbaar?

        // The positions of the ordinary strategies; a strategy with parallel positions counts its own.
        // A position its strategy already asked out of does not take the slot any more (OccupyingPositionsOf).
        int slotsOccupied = PositionTools.OccupyingPositionsOf(activeExchange, symbol).Count;

        if (slotsOccupied >= slotLimit)
        {
            reaction = string.Format("No more pair-slots available {0}", slotLimit);
            return false;
        }

        reaction = "";
        return true;
    }

    /// <summary>
    /// Is er nog een slot beschikbaar (het aantal openstaande posities ten opzichte van de configuratie)
    /// </summary>
    public static bool CheckAvailableSlotsLongShort(Model.CryptoExchange activeExchange, CryptoTradeSide side, int slotLimit, out string reaction)
    {
        int slotsOccupied = 0;
        foreach (var position in activeExchange.Data.PositionList.Values)
        {
            if (position.Side == side)
                slotsOccupied++;
        }

        if (slotsOccupied >= slotLimit)
        {
            reaction = $"No more slots available {slotLimit} for {side}";
            return false;
        }

        reaction = "";
        return true;
    }


    /// <param name="parallel">
    /// True for a strategy with parallel positions (StrategyRegistration.ParallelPositions): the coin
    /// may then hold more than one position, so only the long/short slots are counted. Each parallel
    /// position takes a slot of its own there.
    /// </param>
    public static bool CheckAvailableSlots(Model.CryptoExchange activeExchange, CryptoSymbol symbol, CryptoTradeSide side, out string reaction, bool parallel = false)
    {
        //if (!CheckAvailableSlotsExchange(tradeAccount, GlobalData.Settings.Trading.SlotsMaximalExchange, out reaction))
        //    return false;

        //if (!CheckAvailableSlotsSymbol(tradeAccount, symbol, GlobalData.Settings.Trading.SlotsMaximalSymbol, out reaction))
        //    return false;
        if (!parallel && !CheckAvailableSlotsSymbol(activeExchange, symbol, PositionTools.MaxPositionsPerCoin, out reaction))
            return false;

        //if (!CheckAvailableSlotsBase(tradeAccount, symbol, GlobalData.Settings.Trading.SlotsMaximalBase, out reaction))
        //    return false;

        //if (!CheckAvailableSlotsQuote(tradeAccount, symbol, symbol.QuoteData.SlotsMaximal, out reaction))
        //    return false;

        if (side == CryptoTradeSide.Long && !CheckAvailableSlotsLongShort(activeExchange, side, GlobalData.Settings.Trading.SlotsMaximalLong, out reaction))
            return false;

        if (side == CryptoTradeSide.Short && !CheckAvailableSlotsLongShort(activeExchange, side, GlobalData.Settings.Trading.SlotsMaximalShort, out reaction))
            return false;

        reaction = "";
        return true;
    }


    /// <summary>
    /// Te nieuwe coin (daar is over het algemeen weinig vertrouwen in)
    /// </summary>
    public static bool CheckNewCoin(CryptoSymbol symbol, out string reaction)
    {
        // Zijn er X days aan candles aanwezig in het dag interval?
        CryptoSymbolInterval symbolPeriod = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1d);
        if (symbolPeriod.CandleList.Count < GlobalData.Settings.Signal.SymbolMustExistsDays)
        {
            reaction = $"De munt is te nieuw, geen {GlobalData.Settings.Signal.SymbolMustExistsDays} dagen beschikbaar";
            return false;
        }

        reaction = "";
        return true;
    }
}
