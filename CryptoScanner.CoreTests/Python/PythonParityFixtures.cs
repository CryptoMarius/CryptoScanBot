using System.Globalization;
using System.Text.Json;

using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal.Indicators;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.CoreTests.Python;

/// <summary>
/// Writes the inputs and outputs of the trader rules the Python studies copy (CryptoScanBot.tools\scanbot_rules)
/// to one JSON file, so the Python test (scanbot_rules\tests\test_parity.py) can check that its copy gives exactly
/// the same answers. Covered: price rounding onto the tick grid under every PriceRounding setting, PricePlacement,
/// the stobb.band levels and take profit percentage, the maker/taker decision and the stop fill price of the paper
/// trader, and the indicators the studies compute themselves (Bollinger Bands, Stochastic, RSI) from the hub.
/// <para>
/// Only runs when CRYPTOSCANBOT_PARITY_FIXTURES names the file to write; otherwise inconclusive. Every case is
/// generated from a fixed seed, so the file only changes when a rule changes.
/// </para>
/// </summary>
[TestClass]
public class PythonParityFixtures
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string S(decimal value) => value.ToString(Inv);
    private static string? S(decimal? value) => value?.ToString(Inv);
    private static int Side(CryptoTradeSide side) => side == CryptoTradeSide.Long ? 1 : -1;


    [TestMethod]
    public void WriteFixtures()
    {
        string? path = Environment.GetEnvironmentVariable("CRYPTOSCANBOT_PARITY_FIXTURES");
        if (string.IsNullOrWhiteSpace(path))
        {
            Assert.Inconclusive("Set CRYPTOSCANBOT_PARITY_FIXTURES to the file the fixtures are written to");
            return;
        }

        CryptoPriceRounding savedRounding = GlobalData.Settings.Trading.PriceRounding;
        try
        {
            var fixtures = new Dictionary<string, object>
            {
                ["clamp_price"] = ClampPriceCases(),
                ["clamp_quantity"] = ClampQuantityCases(),
                ["placement"] = PlacementCases(),
                //["stobb_band_levels"] = StobbBandLevelCases(),
                // StobbBandLevels was removed on 08-12-2026: the stop-loss in band widths is BandLevels now
                ["band_levels_stop_loss"] = BandLevelStopLossCases(),
                ["stobb_band_take_profit"] = TakeProfitPercentageCases(),
                ["maker_fill"] = MakerFillCases(),
                ["stop_fill"] = StopFillCases(),
                ["indicators"] = IndicatorCases(),
                ["double_to_decimal"] = DoubleToDecimalCases(),
                ["entry_quantity"] = EntryQuantityCases(),
            };
            string? folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder))
                Directory.CreateDirectory(folder);
            File.WriteAllText(path, JsonSerializer.Serialize(fixtures, new JsonSerializerOptions { WriteIndented = false }));
        }
        finally
        {
            GlobalData.Settings.Trading.PriceRounding = savedRounding;
        }
    }


    // Prices of very different sizes, each also exactly on its grid and exactly half a tick off it
    private static IEnumerable<(decimal value, decimal tick)> PriceSamples(Random random)
    {
        decimal[] ticks = [5m, 1m, 0.5m, 0.1m, 0.01m, 0.001m, 0.0001m, 0.00001m, 0.000001m, 0.0000001m];
        foreach (decimal tick in ticks)
        {
            for (int i = 0; i < 40; i++)
            {
                decimal scale = tick * (decimal)Math.Pow(10, random.Next(1, 6));
                decimal value = Math.Round((decimal)random.NextDouble() * scale + tick, 12);
                yield return (value, tick);
            }
            decimal onGrid = tick * 1234;
            yield return (onGrid, tick);
            yield return (onGrid + tick / 2, tick);
            yield return (onGrid + tick / 3, tick);
        }
    }


    private static List<object> ClampPriceCases()
    {
        var random = new Random(20261206);
        var cases = new List<object>();
        foreach (var (value, tick) in PriceSamples(random))
        {
            foreach (CryptoPriceRounding rounding in Enum.GetValues<CryptoPriceRounding>())
            {
                GlobalData.Settings.Trading.PriceRounding = rounding;
                foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
                {
                    decimal result = value.ClampPrice(side, 0m, 0m, tick);
                    cases.Add(new { value = S(value), tick = S(tick), side = Side(side), rounding = (int)rounding, result = S(result) });
                }
            }
        }
        // the limits
        GlobalData.Settings.Trading.PriceRounding = CryptoPriceRounding.AgainstPosition;
        foreach (var (value, minimum, maximum) in new[] { (25.37m, 26m, 0m), (25.37m, 0m, 20m), (25.37m, 1m, 30m) })
        {
            decimal result = value.ClampPrice(CryptoTradeSide.Long, minimum, maximum, 0.1m);
            cases.Add(new { value = S(value), tick = "0.1", side = 1, rounding = 2, minimum = S(minimum), maximum = S(maximum), result = S(result) });
        }
        return cases;
    }


    // (decimal)double, as the stobb.band levels take the band width and the bands from the indicator doubles
    private static List<object> DoubleToDecimalCases()
    {
        var random = new Random(15);
        var cases = new List<object>();
        var values = new List<double> { 1.131 - 0.5 * 0.010, 0.1 + 0.2, 1.0 / 3.0, 2.0 / 3.0, 123456.789012345678, 1e-9 / 3.0, 0.0 };
        for (int i = 0; i < 300; i++)
            values.Add(random.NextDouble() * Math.Pow(10, random.Next(-8, 7)));
        foreach (double value in values)
            cases.Add(new { value = value.ToString("R", Inv), result = S((decimal)value) });
        return cases;
    }


    // TradeTools.EntryQuantityOnGrid: the entry quantity on the quantity grid, up within 25%, otherwise down
    private static List<object> EntryQuantityCases()
    {
        var random = new Random(23);
        var cases = new List<object>();
        decimal[] steps = [1000m, 1m, 0.1m, 0.01m, 0.001m];
        decimal[] amounts = [100m, 15m, 5m, 250m];
        foreach (decimal step in steps)
        {
            foreach (decimal amount in amounts)
            {
                for (int i = 0; i < 12; i++)
                {
                    decimal price = Math.Round((decimal)random.NextDouble() * step * amount * 4m + step * 0.0001m, 8);
                    if (price <= 0)
                        continue;
                    decimal minimum = i % 3 == 0 ? step * 2 : step;
                    decimal maximum = i % 4 == 0 ? step * 50 : 0m;
                    var symbol = new CryptoSymbol
                    {
                        Name = "TESTUSDT",
                        Base = "TEST",
                        Quote = "USDT",
                        Exchange = new CryptoScanner.Core.Model.CryptoExchange { Id = 1, Name = "TEST" },
                        ExchangeName = "TEST",
                        QuoteData = new CryptoQuoteData { Name = "USDT" },
                        QuantityTickSize = step,
                        QuantityMinimum = minimum,
                        QuantityMaximum = maximum,
                    };
                    decimal result = TradeTools.EntryQuantityOnGrid(symbol, amount, price);
                    cases.Add(new { amount = S(amount), price = S(price), step = S(step), minimum = S(minimum), maximum = S(maximum), result = S(result) });
                }
            }
        }
        return cases;
    }


    private static List<object> ClampQuantityCases()
    {
        var random = new Random(7);
        var cases = new List<object>();
        foreach (var (value, step) in PriceSamples(random))
            cases.Add(new { value = S(value), step = S(step), result = S(value.Clamp(0m, 0m, step)) });
        return cases;
    }


    private static List<object> PlacementCases()
    {
        var random = new Random(11);
        var cases = new List<object>();
        decimal[] percentages = [0m, 0.5m, 1.5m, 2.4222m, 8m, 28.8m, 99.99m, 100m, 150m, 200m, -50m, -100m, -150m];
        for (int i = 0; i < 25; i++)
        {
            decimal anchor = Math.Round((decimal)random.NextDouble() * 1000m + 0.0001m, 8);
            foreach (decimal percentage in percentages)
            {
                foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
                {
                    cases.Add(new
                    {
                        side = Side(side),
                        anchor = S(anchor),
                        percentage = S(percentage),
                        take_profit = S(PricePlacement.TakeProfit(side, anchor, percentage)),
                        favorable = S(PricePlacement.Favorable(side, anchor, percentage)),
                        adverse = S(PricePlacement.Adverse(side, anchor, percentage)),
                    });
                }
            }
        }
        return cases;
    }


    /// <summary>
    /// BandLevels.StopLossPercentage: the stop-loss a number of band widths beyond the break-even
    /// price after the last DCA, with the DCAs from the break-even price (trading ladder) or from the
    /// entry (a strategy's own ladder), fees counted twice.
    /// </summary>
    private static List<object> BandLevelStopLossCases()
    {
        var random = new Random(13);
        var cases = new List<object>();
        (decimal p, decimal f)[][] ladders = [[(1m, 100m)], [], [(1m, 100m), (2m, 200m)], [(1.5m, 50m)]];
        decimal[] stops = [0m, 2m, 3m, 4m];
        decimal[] fees = [0m, 0.05m, 0.1m];
        for (int i = 0; i < 60; i++)
        {
            decimal width = Math.Round((decimal)random.NextDouble() * 8m + 0.2m, 6);
            var ladder = ladders[i % ladders.Length];
            decimal stop = stops[i % stops.Length];
            decimal fee = fees[i % fees.Length];
            bool fromBreakEven = i % 2 == 0;
            List<CryptoDcaEntry> dcas = ladder.Select(d => new CryptoDcaEntry { Percentage = Math.Round(d.p * width, 4), Factor = d.f }).ToList();
            foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
            {
                decimal? result = BandLevels.StopLossPercentage(side, width, stop, dcas, fromBreakEven, fee);
                cases.Add(new
                {
                    side = Side(side),
                    width = S(width),
                    stop_band_widths = S(stop),
                    dcas = dcas.Select(d => new { percentage = S(d.Percentage), factor = S(d.Factor) }).ToList(),
                    dca_from_break_even = fromBreakEven,
                    fee = S(fee),
                    stop = S(result),
                });
            }
        }
        return cases;
    }


    private static List<object> TakeProfitPercentageCases()
    {
        var random = new Random(17);
        var cases = new List<object>();
        decimal[] bands = [75m, 100m, 50m, 0m];
        decimal[] minimums = [0.5m, 0m, 1m];
        for (int i = 0; i < 80; i++)
        {
            decimal mid = Math.Round((decimal)random.NextDouble() * 200m + 0.01m, 6);
            decimal half = Math.Round(mid * (decimal)(random.NextDouble() * 0.04 + 0.001), 6);
            decimal entry = Math.Round(mid - half * (decimal)(random.NextDouble() * 2.2 - 0.1), 6);
            decimal band = bands[i % bands.Length];
            decimal minimum = minimums[i % minimums.Length];
            foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
            {
                decimal sideEntry = side == CryptoTradeSide.Long ? entry : 2 * mid - entry;
                decimal? result = BandLevels.TakeProfitPercentage(side, sideEntry, mid - half, mid + half, band, minimum);
                cases.Add(new
                {
                    side = Side(side),
                    entry = S(sideEntry),
                    lower = S(mid - half),
                    upper = S(mid + half),
                    band = S(band),
                    minimum = S(minimum),
                    result = S(result),
                });
            }
        }
        return cases;
    }


    private static List<object> MakerFillCases()
    {
        var cases = new List<object>();
        DateTime created = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        foreach (CryptoOrderSide side in new[] { CryptoOrderSide.Buy, CryptoOrderSide.Sell })
        {
            foreach (decimal open in new[] { 99m, 100m, 101m })
            {
                foreach (int minutesAfter in new[] { 0, 1, 2, 5 })
                {
                    foreach (uint duration in new uint[] { 1, 5 })
                    {
                        var step = new CryptoPositionStep { Side = side, Price = 100m, CreateTime = created };
                        var candle = new CryptoCandle
                        {
                            TickDecimals = 2,
                            OpenTime = CandleTime.FromDateTime(created.AddMinutes(minutesAfter)),
                            Open = open,
                            High = 102m,
                            Low = 98m,
                            Close = 100m,
                        };
                        cases.Add(new
                        {
                            side = side == CryptoOrderSide.Buy ? 1 : -1,
                            price = "100",
                            open = S(open),
                            minutes_after = minutesAfter,
                            duration,
                            maker = PaperTrading.IsMakerFill(step, candle, duration),
                        });
                    }
                }
            }
        }
        return cases;
    }


    private static List<object> StopFillCases()
    {
        var cases = new List<object>();
        foreach (CryptoOrderSide side in new[] { CryptoOrderSide.Buy, CryptoOrderSide.Sell })
        {
            foreach (decimal open in new[] { 90m, 95m, 100m, 105m })
            {
                var candle = new CryptoCandle { TickDecimals = 2, Open = open, High = 110m, Low = 85m, Close = open };
                cases.Add(new
                {
                    side = side == CryptoOrderSide.Buy ? 1 : -1,
                    stop = "95",
                    open = S(open),
                    result = S(PaperTrading.StopFillPrice(side, 95m, candle)),
                });
            }
        }
        return cases;
    }


    /// <summary>
    /// A random walk with gaps, flat candles and a spike, fed candle by candle through the hub the scanner uses;
    /// per candle the values the studies compute themselves.
    /// </summary>
    private static object IndicatorCases()
    {
        SettingsBasic savedSettings = GlobalData.Settings;
        try
        {
            GlobalData.Settings = new SettingsBasic();
            var random = new Random(23);
            var candles = new List<object>();
            var values = new List<object>();
            var hub = new IntervalIndicatorHub();
            decimal close = 50m;
            for (int i = 0; i < 400; i++)
            {
                decimal open = close;
                double move = random.NextDouble() * 2 - 1;
                if (i == 250)
                    move = 12;
                close = Math.Max(1m, Math.Round(open * (1m + (decimal)move / 100m), 4));
                decimal high = Math.Max(open, close) + Math.Round((decimal)random.NextDouble() * 0.2m, 4);
                decimal low = Math.Min(open, close) - Math.Round((decimal)random.NextDouble() * 0.2m, 4);
                if (i % 37 == 0)
                {
                    // a flat candle
                    open = high = low = close;
                }
                var candle = new CryptoCandle
                {
                    TickDecimals = 4,
                    OpenTime = new CandleTime((uint)(i * 5)),
                    Open = open,
                    High = high,
                    Low = low,
                    Close = close,
                    Volume = i % 37 == 0 ? 0m : 1000m + random.Next(0, 500),
                };
                hub.Add(candle);
                CryptoData data = hub.BuildCurrent();
                candles.Add(new { o = S(candle.Open), h = S(candle.High), l = S(candle.Low), c = S(candle.Close), v = S(candle.Volume) });
                values.Add(new
                {
                    sma20 = data.Sma20,
                    bb_deviation = data.BollingerBandsDeviation,
                    bb_percentage = data.BollingerBandsPercentage,
                    stoch_k = data.StochOscillator,
                    stoch_d = data.StochSignal,
                    rsi = data.Rsi,
                });
            }
            var g = GlobalData.Settings.General;
            return new
            {
                bb_length = g.SettingsBb.Length,
                bb_deviation = g.SettingsBb.Deviation,
                stoch_length = g.SettingsStoch.Length,
                stoch_smoothing_k = g.SettingsStoch.SmoothingK,
                stoch_smoothing_d = g.SettingsStoch.SmoothingD,
                rsi_length = g.SettingsRsi.Length,
                candles,
                values,
            };
        }
        finally
        {
            GlobalData.Settings = savedSettings;
        }
    }
}
