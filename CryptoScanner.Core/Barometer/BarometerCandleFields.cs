using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Barometer;

/// <summary>
/// Which figure of a barometer measurement the graph draws.
/// </summary>
public enum BarometerGraphValue
{
    // Stored in the candles of the primary barometer symbol ($BMP)
    Average,
    Median,
    Rising,
    Spread,
    SymbolCount,

    // Stored in the candles of the second symbol ($BMX)
    Movement,
    BitcoinVersusMarket,

    // The market trend: the average trend percentage over the coins that took part, primary and
    // secondary. Also in $BMX, in the two fields that were still free.
    MarketTrendPrimary,
    MarketTrendSecondary,

    // The market state score and its parts, in the candles of the third symbol ($BMS). See
    // Barometer.MarketState.
    MarketState,
    MarketStateBtc,
    MarketStateBreadth,
    MarketState72h,

    // The market RSI, in the last free field of the third symbol. See Barometer.MarketRsi.
    MarketRsi,
}

/// <summary>
/// How a barometer measurement is stored in the price fields of a barometer candle, and how to read
/// it back out.
/// <para>
/// A barometer is one number, so a candle has four price fields it does not need - all four used to
/// hold the same value. They now carry the separate figures of the same measurement, which gives all
/// of them a history and a graph for free. Note that High and Low are therefore NOT the highest and
/// lowest value; nothing draws these candles as candlesticks, but keep it in mind when reading raw
/// candle output.
/// </para>
/// <para>
/// Storing and reading live here together on purpose: split over two files they would drift apart at
/// the first change, and the failure would be silent - a graph quietly plotting the wrong figure.
/// </para>
/// </summary>
public static class BarometerCandleFields
{
    /// <summary>
    /// Write a completed measurement into the price fields of the PRIMARY barometer candle ($BMP).
    /// <para>
    /// The ref is essential: CryptoCandle is a STRUCT. Taking it by value would assign to a copy that
    /// is thrown away on return, and the caller would store an all-zero candle - which is exactly
    /// what happened once. The same reason the caller ends with candles[time] = candle.
    /// </para>
    /// </summary>
    public static void Store(ref CryptoCandle candle, BarometerResult result)
    {
        candle.Open = result.Median;
        candle.High = result.PercentageRising;
        candle.Low = result.Spread;
        candle.Close = result.Average;          // the original barometer value, unchanged
        candle.Volume = result.SymbolCount;
    }


    /// <summary>
    /// Write the same measurement into the SECOND barometer candle ($BMX). A candle holds five
    /// numbers and the first symbol is full, so the figures that came later live here. Two of the
    /// five are in use; the rest is room for what comes next.
    /// <para>
    /// Both candles are written in the same pass from the same measurement, so they always describe
    /// the same minute. Bitcoin-versus-market has no value on a quote without a bitcoin pair; a zero
    /// is stored then, and the tooltip leaves the line out rather than showing a fake zero.
    /// </para>
    /// <para>Takes the candle by ref for the same reason as Store() above.</para>
    /// <para>
    /// The two market trend fields are deliberately NOT touched here. They are no part of a
    /// barometer measurement - measured over the same coins, but from their trend instead of their
    /// price change - and they are written by <see cref="StoreMarketTrend"/> for the one minute they
    /// belong to. Overwriting them with a zero on every pass is exactly the bug this split removes:
    /// a barometer recalculation walks the last minutes again, so the value would be wiped the
    /// moment after it was written.
    /// </para>
    /// </summary>
    public static void StoreExtra(ref CryptoCandle candle, BarometerResult result)
    {
        candle.Open = result.BitcoinVersusMarket ?? 0m;
        candle.High = result.OutlierCount;      // see the overload below - both paths must agree
        candle.Close = result.AverageAbsolute;
        // Low and Volume hold the market trend - see StoreMarketTrend.
    }


    /// <summary>
    /// Write the market trend of one moment into the candle of the SECOND barometer symbol ($BMX).
    /// <para>
    /// Separate from <see cref="StoreExtra"/> because it answers a different question and, above
    /// all, because it belongs to a different minute. A barometer figure can be computed for any
    /// minute that has candles; the trend can only be read as it stands NOW, so the caller attaches
    /// it to the newest minute it actually wrote - which is never the running minute, because the
    /// 1m candle of the minute in progress has not been flushed yet and a barometer candle is only
    /// created for minutes that have one.
    /// </para>
    /// <para>Null leaves the field alone, so a measurement that carried too few coins does not erase
    /// a value that is still perfectly current.</para>
    /// </summary>
    public static void StoreMarketTrend(ref CryptoCandle candle, decimal? primary, decimal? secondary)
    {
        candle.Low = primary ?? candle.Low;
        candle.Volume = secondary ?? candle.Volume;
    }


    /// <summary>
    /// Write the market state of one minute into the candle of the THIRD barometer symbol ($BMS).
    /// Unlike the market trend it can be calculated for any minute that has candles, so every minute
    /// the barometer writes gets it. Volume holds the market RSI, see <see cref="StoreMarketRsi"/>.
    /// </summary>
    public static void StoreState(ref CryptoCandle candle, MarketStateValue state)
    {
        candle.Open = (decimal)Math.Round(state.BtcPart, 2);
        candle.High = (decimal)Math.Round(state.Breadth, 2);
        candle.Low = (decimal)Math.Round(state.Market72h, 2);
        candle.Close = (decimal)Math.Round(state.Score, 2);
    }


    /// <summary>
    /// Write the market RSI of one minute into the Volume field of the THIRD barometer symbol ($BMS).
    /// Separate from <see cref="StoreState"/> because either of the two can be missing on its own (too
    /// few coins with 14 hours of history, or no BTC trend yet).
    /// </summary>
    public static void StoreMarketRsi(ref CryptoCandle candle, double marketRsi)
    {
        candle.Volume = (decimal)Math.Round(marketRsi, 2);
    }


    /// <summary>
    /// The same two writes, but from a stored measurement instead of a fresh <see cref="BarometerResult"/>.
    /// <para>
    /// The emulator needs this: it measures per quote coin and per interval and then writes the
    /// heartbeat from what was stored, so the shared result object it calculated with has moved on
    /// to another interval by then. Kept here next to <see cref="Store"/> for the reason this whole
    /// class exists - a second copy of the field layout somewhere else would drift at the first
    /// change, and the failure would be a graph quietly plotting the wrong figure.
    /// </para>
    /// </summary>
    public static void Store(ref CryptoCandle candle, CryptoBarometerData data)
    {
        candle.Open = data.PriceMedian ?? 0m;
        candle.High = data.PricePercentageRising ?? 0m;
        candle.Low = data.PriceSpread ?? 0m;
        candle.Close = data.PriceBarometer ?? 0m;
        candle.Volume = data.PriceSymbolCount ?? 0;
    }


    /// <summary>
    /// The second page from a stored measurement. Outliers land in the High field, which was free:
    /// they say "this reading rests on fewer coins than it looks", and that is exactly the sort of
    /// thing you want to be able to see back afterwards rather than only in a live tooltip.
    /// </summary>
    public static void StoreExtra(ref CryptoCandle candle, CryptoBarometerData data)
    {
        candle.Open = data.PriceBitcoinVersusMarket ?? 0m;
        candle.High = data.PriceOutlierCount ?? 0m;
        candle.Low = data.MarketTrendPrimary ?? 0m;
        candle.Close = data.PriceMovement ?? 0m;
        candle.Volume = data.MarketTrendSecondary ?? 0m;
    }


    /// <summary>
    /// Whether a candle still holds the layout from before this class existed, when all four price
    /// fields carried the same number. Reading such a candle would show the average as the breadth
    /// and again as the spread, so it has to be recomputed instead of drawn.
    /// <para>
    /// These candles survive a restart: barometer candles are stored in candles.db and reloaded,
    /// while LastCandleSynchronized makes the calculation resume at the end of the previous session.
    /// Everything older than that point keeps whatever layout it was written with.
    /// </para>
    /// <para>
    /// The test cannot mistake a valid candle for an old one: breadth (0..100) equalling the average
    /// (around zero) to the cent, at the same moment as the median and the spread, does not occur in
    /// practice. The all-zero case is the exception, and recomputing that costs nothing.
    /// </para>
    /// </summary>
    public static bool IsLegacyLayout(CryptoCandle candle)
    {
        return candle.Open == candle.Close && candle.High == candle.Close && candle.Low == candle.Close;
    }


    /// <summary>
    /// Read one figure back out of a barometer candle. The candle has to come from the symbol that
    /// figure lives in - see GetSymbolName.
    /// </summary>
    public static decimal Read(CryptoCandle candle, BarometerGraphValue value)
    {
        return value switch
        {
            // Primary symbol ($BMP)
            BarometerGraphValue.Median => candle.Open,
            BarometerGraphValue.Rising => candle.High,
            BarometerGraphValue.Spread => candle.Low,
            BarometerGraphValue.SymbolCount => candle.Volume,

            // Second symbol ($BMX)
            BarometerGraphValue.BitcoinVersusMarket => candle.Open,
            BarometerGraphValue.Movement => candle.Close,
            BarometerGraphValue.MarketTrendPrimary => candle.Low,
            BarometerGraphValue.MarketTrendSecondary => candle.Volume,

            // Third symbol ($BMS)
            BarometerGraphValue.MarketState => candle.Close,
            BarometerGraphValue.MarketStateBtc => candle.Open,
            BarometerGraphValue.MarketStateBreadth => candle.High,
            BarometerGraphValue.MarketState72h => candle.Low,
            BarometerGraphValue.MarketRsi => candle.Volume,

            _ => candle.Close,
        };
    }


    /// <summary>
    /// Whether the interval a dashboard is set to changes this figure.
    /// <para>
    /// It does for everything the barometer measures: that is an average price CHANGE over the
    /// interval, so an hour and a day are different questions. The market trend is not - it belongs
    /// to the quote coin. Its value is already a weighting over every interval from one minute to one
    /// day (see MarketTrend), which is why the same number is stored in the candles of every
    /// interval. Both dashboards switch their interval selection off while such a figure is shown,
    /// rather than offer a choice that changes nothing.
    /// </para>
    /// </summary>
    public static bool UsesInterval(BarometerGraphValue value)
    {
        return value is not (BarometerGraphValue.MarketTrendPrimary or BarometerGraphValue.MarketTrendSecondary
            or BarometerGraphValue.MarketState or BarometerGraphValue.MarketStateBtc
            or BarometerGraphValue.MarketStateBreadth or BarometerGraphValue.MarketState72h
            or BarometerGraphValue.MarketRsi);
    }


    /// <summary>
    /// Which barometer symbol holds this figure. The name still needs the quote appended, the same
    /// way the rest of the code builds it.
    /// </summary>
    public static string GetSymbolName(BarometerGraphValue value)
    {
        if (value is BarometerGraphValue.MarketState or BarometerGraphValue.MarketStateBtc
                or BarometerGraphValue.MarketStateBreadth or BarometerGraphValue.MarketState72h
                or BarometerGraphValue.MarketRsi)
            return Const.Constants.SymbolNameBarometerState;
        return value is BarometerGraphValue.Movement or BarometerGraphValue.BitcoinVersusMarket
                or BarometerGraphValue.MarketTrendPrimary or BarometerGraphValue.MarketTrendSecondary
            ? Const.Constants.SymbolNameBarometerExtra
            : Const.Constants.SymbolNameBarometerPrice;
    }


    /// The label of each figure, as shown in the dropdown of both dashboards.
    public static string GetName(BarometerGraphValue value)
    {
        return value switch
        {
            BarometerGraphValue.Median => "Median",
            BarometerGraphValue.Rising => "Rising",
            BarometerGraphValue.Spread => "Spread",
            BarometerGraphValue.SymbolCount => "Coins",
            BarometerGraphValue.Movement => "Movement",
            BarometerGraphValue.BitcoinVersusMarket => "BTC vs rest",
            BarometerGraphValue.MarketTrendPrimary => "Market trend (primary)",
            BarometerGraphValue.MarketTrendSecondary => "Market trend (secondary)",
            BarometerGraphValue.MarketState => "Market state",
            BarometerGraphValue.MarketStateBtc => "Market state: BTC",
            BarometerGraphValue.MarketStateBreadth => "Market state: above EMA50",
            BarometerGraphValue.MarketState72h => "Market state: 72h",
            BarometerGraphValue.MarketRsi => "Market RSI",
            _ => "Average",
        };
    }


    /// <summary>
    /// What a figure means, in a few lines, for the tooltip of each choice in the graph dropdown of
    /// both dashboards. The labels themselves have to be short to fit next to the heading, which
    /// leaves "Market state: 72h" meaning nothing to someone who has not read the wiki. Ends with the
    /// period the graph covers, because that differs per figure (see BarometerHourHistory).
    /// </summary>
    public static string GetDescription(BarometerGraphValue value)
    {
        string text = value switch
        {
            BarometerGraphValue.Median => "Like the average, but not pulled along by a few coins that shoot up or crash.\n"
                + "The % change of the coin in the middle when all coins are ranked. An average far above the median "
                + "means a few coins carry the market.",
            BarometerGraphValue.Rising => "Whether a move is broad or carried by a few coins.\n"
                + "The share of the coins that rose, 0..100%. Above the red 50% line more coins rose than fell.",
            BarometerGraphValue.Spread => "Whether the choice of coin matters right now.\n"
                + "How far the coins lie apart: the 75th minus the 25th percentile of their % change. Small: the coins "
                + "move together. Large: some coins rise while others fall.",
            BarometerGraphValue.Movement => "How restless the market is, whatever the direction.\n"
                + "How far the typical coin moved in %, up or down alike. High means large swings.",
            BarometerGraphValue.BitcoinVersusMarket => "Where the money goes: to Bitcoin or to the other coins.\n"
                + "Bitcoin's % change minus that of the median coin. Positive: Bitcoin does better than the rest. "
                + "Negative: the other coins do better.",
            BarometerGraphValue.MarketTrendPrimary => "The direction of the whole market by chart structure (higher or lower "
                + "highs and lows), -100 (every coin in a downtrend) .. +100 (every coin in an uptrend).\n"
                + "The primary trend of every coin, weighted over the intervals 1m to 1d, averaged over the coins.",
            BarometerGraphValue.MarketTrendSecondary => "Same as the market trend (primary), but on the secondary trend of every coin, which follows every small swing.\n"
                + "It shows a turn sooner than the primary one, and also turns more often for nothing.",
            BarometerGraphValue.MarketState => "Whether the market as a whole is going up, down or nowhere, as one score from "
                + "-100 (everything down) to +100 (everything up). The trader can only step in while it lies in a band "
                + "(Market state filter).\n"
                + "The average of three parts, each with its own graph: BTC, the coins above their EMA50 and the 72h "
                + "change. Calculated once per hour.",
            BarometerGraphValue.MarketStateBtc => "Whether Bitcoin itself is in an uptrend or a downtrend, -100..+100. One of the "
                + "three parts of the market state.\n"
                + "The average of two scores: the BTC price against its EMA200 (+5% = +100, -5% = -100) and the change "
                + "of its EMA50 over 24 hours (+1.5% = +100, -1.5% = -100), on the BTC trend interval of the Market "
                + "state filter.",
            BarometerGraphValue.MarketStateBreadth => "How many coins are in an uptrend of their own, 0..100%. One of the three "
                + "parts of the market state.\n"
                + "The share of the coins whose last 1h close is above their own 1h EMA50. Above the red 50 line most "
                + "coins are.",
            BarometerGraphValue.MarketState72h => "Whether the market rose or fell over the last three days. One of the three "
                + "parts of the market state.\n"
                + "The average % change of all coins over 72 hours. In the market state +6% counts as +100 and -6% as -100.",
            BarometerGraphValue.MarketRsi => "Whether the coins have mostly risen or fallen in the last hours, 0..100. High: most "
                + "coins rose strongly. Low: most fell strongly. Around 50: no clear direction. The trader can skip "
                + "signals while it lies in a band (Market RSI filter).\n"
                + "The average RSI 14 (1h) of all coins.",
            BarometerGraphValue.SymbolCount => "How many coins the other figures are measured over.\n"
                + "A sudden drop means coins are missing, and the other figures are less reliable at that moment.",
            _ => "How the market as a whole is doing right now. Above zero it rises, below zero it falls.\n"
                + "The average % change of all coins of the quote over the chosen interval.",
        };

        string period = BarometerHourHistory.DrawsDays(value)
            ? $"Graph: last {Const.Constants.BarometerHistoryDays} days, one point per hour."
            : $"Graph: last {Const.Constants.BarometerGraphHours} hours, one point per minute.";
        return text + "\n" + period;
    }


    /// <summary>The tooltip of a dropdown label, see <see cref="GetDescription(BarometerGraphValue)"/>.</summary>
    public static string GetDescription(string name)
    {
        return GetDescription(Parse(name));
    }


    /// <summary>
    /// The figures the graph can draw, in dropdown order. Average comes first: it is the barometer
    /// as it always was.
    /// <para>
    /// SymbolCount is deliberately missing. It is stored in every candle and shown in the tooltip,
    /// but as a graph it says nothing: in a healthy market it is a flat line by definition, because
    /// the number of participating coins only moves when something is broken. It answers "can I
    /// trust this reading", and that is a question you ask at one moment, not over seven hours.
    /// </para>
    /// </summary>
    private static readonly BarometerGraphValue[] GraphValues =
    [
        BarometerGraphValue.Average,
        BarometerGraphValue.Median,
        BarometerGraphValue.Rising,
        BarometerGraphValue.Spread,
        BarometerGraphValue.Movement,
        BarometerGraphValue.BitcoinVersusMarket,
        BarometerGraphValue.MarketTrendPrimary,
        BarometerGraphValue.MarketTrendSecondary,
        BarometerGraphValue.MarketState,
        BarometerGraphValue.MarketStateBtc,
        BarometerGraphValue.MarketStateBreadth,
        BarometerGraphValue.MarketState72h,
        BarometerGraphValue.MarketRsi,
    ];

    /// The labels of the figures the graph can draw, in dropdown order.
    public static IReadOnlyList<string> Names { get; } = [.. GraphValues.Select(GetName)];


    /// <summary>
    /// The current label for a label that may come from a saved state. The choice on the dashboard is
    /// saved by its label, and the two market trends were renamed on 02-01-2027; without this a saved
    /// "Market trend" would silently fall back to the average.
    /// </summary>
    public static string GetCurrentName(string? name)
    {
        return name switch
        {
            null => "",
            "Market trend" => GetName(BarometerGraphValue.MarketTrendPrimary),
            "Market trend (2nd)" => GetName(BarometerGraphValue.MarketTrendSecondary),
            _ => name,
        };
    }


    /// Resolve a dropdown label back to its figure, falling back to the original barometer value.
    public static BarometerGraphValue Parse(string name)
    {
        name = GetCurrentName(name);
        foreach (BarometerGraphValue value in Enum.GetValues<BarometerGraphValue>())
        {
            if (GetName(value) == name)
                return value;
        }
        return BarometerGraphValue.Average;
    }


    /// <summary>
    /// All figures of one measurement, one per line, for the tooltip both dashboards put on a
    /// barometer row. The panels only have room for the average and the breadth; the rest is just as
    /// informative but needed far less often, so it stays a hover away.
    /// </summary>
    public static string Describe(CryptoBarometerData barometer)
    {
        if (barometer.PriceBarometer == null)
            return "";

        List<string> lines =
        [
            $"Average {barometer.PriceBarometer.Value:N2}%",
        ];

        if (barometer.PriceMedian.HasValue)
            lines.Add($"Median {barometer.PriceMedian.Value:N2}%");
        if (barometer.PricePercentageRising.HasValue)
            lines.Add($"Rising {barometer.PricePercentageRising.Value:N1}% of the coins");
        if (barometer.PriceSpread.HasValue)
            lines.Add($"Spread {barometer.PriceSpread.Value:N2}% (75th minus 25th percentile)");
        if (barometer.PriceMovement.HasValue)
            lines.Add($"Movement {barometer.PriceMovement.Value:N2}% (regardless of direction)");

        // Absent on a quote without a bitcoin pair - better no line than a fake zero, which would
        // read as "bitcoin moves exactly with the market".
        if (barometer.PriceBitcoinVersusMarket.HasValue)
            lines.Add($"BTC vs rest {barometer.PriceBitcoinVersusMarket.Value:N2}%");

        // The structural figure next to all the returns above, so it is worth a line of its own. It
        // stays absent until it has been measured, which is what a fresh candle store looks like.
        if (barometer.MarketTrendPrimary.HasValue)
            lines.Add($"Market trend (primary) {barometer.MarketTrendPrimary.Value:N1}% (-100..+100)");
        if (barometer.MarketTrendSecondary.HasValue)
            lines.Add($"Market trend (secondary) {barometer.MarketTrendSecondary.Value:N1}%");

        // The market state score, with the parts it was made of
        if (barometer.MarketState.HasValue)
        {
            lines.Add($"Market state {barometer.MarketState.Value:+0;-0;0} (-100..+100; BTC {barometer.MarketStateBtc ?? 0:+0;-0;0}, "
                + $"{barometer.MarketStateBreadth ?? 0:N0}% above EMA50, 72h {barometer.MarketState72h ?? 0:N1}%)");
        }

        if (barometer.MarketRsi.HasValue)
            lines.Add($"Market RSI {barometer.MarketRsi.Value:N1} (1h RSI 14 of every coin, averaged)");

        if (barometer.PriceSymbolCount.HasValue)
            lines.Add($"Based on {barometer.PriceSymbolCount.Value} coins");

        // Only worth a line when it actually happens - it points at a data problem, not at the market.
        if (barometer.PriceOutlierCount > 0)
            lines.Add($"Skipped {barometer.PriceOutlierCount!.Value} outliers");

        return string.Join("\n", lines);
    }


    /// <summary>
    /// How much is subtracted from a figure before the graph draws it, so a figure whose neutral
    /// point is not zero can still use a scale centred on zero. Breadth is neutral at 50 percent:
    /// shifted down by that, "more coins rose than fell" is simply above the line and green, exactly
    /// like a positive average. The stored value is not touched - the panel and the tooltip keep
    /// showing 53 percent, not +3.
    /// <para>Kept separate from GetScale() so a drawing loop can call it per candle without
    /// allocating a scale object every time.</para>
    /// </summary>
    public static decimal GetOffset(BarometerGraphValue value)
    {
        return value == BarometerGraphValue.Rising ? 50m : 0m;
    }


    /// Read one figure and shift it onto the scale the graph draws it on. See GetOffset.
    public static decimal ReadForGraph(CryptoCandle candle, BarometerGraphValue value)
    {
        return Read(candle, value) - GetOffset(value);
    }


    /// <summary>
    /// How the graph should scale one figure vertically. The average, the median and the shifted
    /// breadth all swing around zero and share a symmetric scale that grows with the data; the
    /// spread is never negative and starts at the bottom of the picture.
    /// </summary>
    public static BarometerGraphScale GetScale(BarometerGraphValue value)
    {
        return value switch
        {
            // Breadth after its 50-point shift: same treatment as the average, only wider. It swings
            // tens of points where the average moves in single percents, so zooming in to a span of
            // 5 would make every graph look like a panic.
            BarometerGraphValue.Rising => new BarometerGraphScale
            {
                CenteredOnZero = true,
                MinimumSpan = 20m,
                Decimals = 0,
            },
            // The market state figures get a FIXED scale. They change once per hour, so over the
            // graph window they are long flat stretches, and a scale that follows the data puts its
            // lowest value exactly on the bottom edge - where such a flat line disappears into the
            // border. A fixed scale also keeps the picture comparable from one day to the next.
            // Above the EMA50 and the market RSI: 0..100 with the neutral 50 as reference line.
            BarometerGraphValue.MarketStateBreadth or BarometerGraphValue.MarketRsi => new BarometerGraphScale
            {
                CenteredOnZero = false,
                Low = 0m,
                High = 100m,
                ReferenceLine = 50m,
                GridStep = 25m,
                Decimals = 0,
            },
            // The score and its BTC part: -100..+100 around zero
            BarometerGraphValue.MarketState or BarometerGraphValue.MarketStateBtc => new BarometerGraphScale
            {
                CenteredOnZero = false,
                Low = -100m,
                High = 100m,
                ReferenceLine = 0m,
                GridStep = 50m,
                Decimals = 0,
            },
            // The market over 72 hours: -20..+20 percent, which holds all but the most extreme days
            BarometerGraphValue.MarketState72h => new BarometerGraphScale
            {
                CenteredOnZero = false,
                Low = -20m,
                High = 20m,
                ReferenceLine = 0m,
                GridStep = 10m,
                Decimals = 0,
            },
            BarometerGraphValue.Spread => new BarometerGraphScale
            {
                CenteredOnZero = false,
                Low = 0m,
                High = null,            // grows with the data
                ReferenceLine = null,
                GridStep = null,        // a quarter of the range
                Decimals = 2,
            },
            BarometerGraphValue.SymbolCount => new BarometerGraphScale
            {
                CenteredOnZero = false,
                Low = 0m,
                High = null,
                ReferenceLine = null,
                GridStep = null,
                Decimals = 0,
            },
            // How far the typical coin moved, ignoring direction. Never negative, and like the
            // spread it is neither good nor bad, so it gets no reference line.
            BarometerGraphValue.Movement => new BarometerGraphScale
            {
                CenteredOnZero = false,
                Low = 0m,
                High = null,            // grows with the data
                ReferenceLine = null,
                GridStep = null,
                Decimals = 2,
            },
            // The market trend runs from -100 to +100, so it needs a wider floor than the average -
            // which moves in single percents. Not as wide as the range itself though: measured live
            // the primary stays within a point and a half of zero for hours on end, and against a
            // span of 40 that is a flat line on a tenth of the picture. Ten is enough to see it move
            // while the scale still grows with the data - a reading beyond half the span doubles it,
            // so a market trend of -13 draws itself a picture of 26 points wide.
            // No IgnoreBeyond: the scale cannot exceed 100 by construction, so there is nothing to
            // guard against, and clipping would hide a market that really is fully trending.
            BarometerGraphValue.MarketTrendPrimary or BarometerGraphValue.MarketTrendSecondary =>
                new BarometerGraphScale
                {
                    CenteredOnZero = true,
                    MinimumSpan = 10m,
                    Decimals = 1,
                },
            // Bitcoin against the median coin: zero means it moves exactly with the market, so this
            // belongs on the same zero-centred scale as the average, and it moves in the same order
            // of magnitude. Same floor of 1 therefore - erring high is the dangerous side, see the
            // note on the average below.
            BarometerGraphValue.BitcoinVersusMarket => new BarometerGraphScale
            {
                CenteredOnZero = true,
                MinimumSpan = 1m,
                IgnoreBeyond = 50m,     // same malfunction guard as the average
                Decimals = 2,
            },
            // Average and median. MinimumSpan is deliberately NOT the 5 the graph was born with:
            // that number came from a comment reading "barometer, something like -5 .. +5", which is
            // the range of a single coin, not of an average over hundreds of them. Measured over a
            // full graph window the average spans 0.7 and the median 0.3 percentage points, so a
            // floor of 5 flattened the line onto a fifteenth of the picture. Do not restore it in
            // the name of matching the original behaviour - the original behaviour is the bug.
            _ => new BarometerGraphScale
            {
                CenteredOnZero = true,
                MinimumSpan = 1m,
                IgnoreBeyond = 50m,     // malfunctions seen on Bybit Perpetual
                Decimals = 2,
            },
        };
    }


    /// <summary>
    /// Round steps a grid line may sit on, from fine to coarse. Only values that read well on an
    /// axis - no 0.3 or 0.7 - so the reader can tell what a line is worth without a label.
    /// </summary>
    private static readonly decimal[] GridSteps =
        [0.01m, 0.02m, 0.05m, 0.1m, 0.2m, 0.25m, 0.5m, 1m, 2m, 5m, 10m, 20m, 25m, 50m];

    /// <summary>Above this the lines start to read as a grey block instead of a grid.</summary>
    private const int MaxGridLines = 8;

    /// <summary>
    /// Grid lines for a scale centred on zero, derived from the span that is actually in view.
    /// <para>
    /// The grid was fixed at -3..+3 with one line per percent, which only suits one span. Now that
    /// the span follows the data down to a single percentage point, a fixed grid would leave nothing
    /// but the zero line in view - so the step is picked from the span instead: the finest round step
    /// that keeps the count under MaxGridLines.
    /// </para>
    /// <para>
    /// Both bounds are whole multiples of the step, which is what puts a line on zero. Deriving them
    /// from the span directly would offset the whole grid by half a step and lose that line, and the
    /// zero line is the one the graph is read against.
    /// </para>
    /// </summary>
    public static (decimal Low, decimal High, decimal Step) GetCenteredGrid(decimal span)
    {
        decimal half = span / 2m;

        decimal step = GridSteps[^1];
        foreach (decimal candidate in GridSteps)
        {
            if (span / candidate <= MaxGridLines)
            {
                step = candidate;
                break;
            }
        }

        decimal lines = Math.Floor(half / step);
        return (-lines * step, lines * step, step);
    }
}


/// <summary>
/// The vertical scale of the barometer graph for one figure.
/// <para>
/// CenteredOnZero selects the scale the graph has always used: symmetric around zero, growing with
/// the data but never below MinimumSpan, with the zero line in red and grey lines around it.
/// </para>
/// <para>
/// MinimumSpan has no default worth relying on: it is the one number that decides whether the line
/// fills the picture or lies flat against the middle, and it differs per figure by an order of
/// magnitude (a percentage point for the average, twenty for the breadth). Every centred scale
/// states it, so a new figure cannot silently inherit a floor that flattens it.
/// </para>
/// <para>
/// The remaining fields apply only when CenteredOnZero is false.
/// </para>
/// </summary>
public sealed class BarometerGraphScale
{
    public bool CenteredOnZero { get; init; }

    // --- centred scale ---

    /// <summary>
    /// Never zoom in further than this vertical span. Zero means no floor at all: the scale then
    /// follows the data whatever it does. That is the safe default - forgetting to set it costs a
    /// jumpy graph in a quiet market, which is visible, while a floor that is too high costs a flat
    /// line, which reads as "nothing is happening" and hides itself.
    /// </summary>
    public decimal MinimumSpan { get; init; }

    /// <summary>
    /// Values this far from zero or further are left out of the scale: for a percentage change they
    /// are exchange malfunctions, and one of them would flatten the whole graph. Null when the figure
    /// has no such ceiling - breadth reaches exactly -50 and +50 at its extremes, which are real
    /// readings (no coin rose, or every coin did) and must not be discarded.
    /// </summary>
    public decimal? IgnoreBeyond { get; init; }

    // The centred scale has no grid fields of its own: its lines follow the span that ends up in
    // view, see BarometerCandleFields.GetCenteredGrid.

    // --- scale that does not sit around zero ---

    /// Fixed lower bound, or null to take it from the data.
    public decimal? Low { get; init; }

    /// Fixed upper bound, or null to take it from the data.
    public decimal? High { get; init; }

    /// Where the coloured reference line goes, or null for no such line.
    public decimal? ReferenceLine { get; init; }

    /// Distance between the grey grid lines, or null for a quarter of the range.
    public decimal? GridStep { get; init; }

    /// Decimals used when the figure is written out as text.
    public int Decimals { get; init; }
}
