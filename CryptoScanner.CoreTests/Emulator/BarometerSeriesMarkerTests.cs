using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The marker that says whether a stored barometer series is still right.
/// <para>
/// Since 04-09-2026 a replay measures its barometer once and later runs read the $BMP/$BMX candles
/// back. Until 29-12-2026 the marker was the exact coin list. A run now always replays the whole
/// exchange, so a listing or delisting must not throw away hours of measuring, while a coin that was
/// missing from the measurement still has to be noticed: get that wrong and a run silently trades
/// against the barometer of another market.
/// </para>
/// </summary>
[TestClass]
public class BarometerSeriesMarkerTests
{
    private static readonly CandleTime From = new(8_000_000);
    private static readonly CandleTime Until = new(8_100_000);


    private static Dictionary<string, CandleTime> Coins(params (string Name, uint First)[] coins)
        => coins.ToDictionary(c => c.Name, c => new CandleTime(c.First));


    private static BarometerSeriesMarker Marker(params (string Name, uint First)[] coins) => new()
    {
        Settings = BarometerSeriesMarker.SettingsFor(new CryptoQuoteData { Name = "USDT", MinimalVolume = 15000000 }),
        Id = "abc",
        From = From,
        Until = Until,
        Coins = Coins(coins),
    };


    [TestMethod]
    public void AStoredMarkerReadsBackTheSame()
    {
        // HyperLiquid has names with a colon and with an @ in them
        BarometerSeriesMarker marker = Marker(("BTCUSDT.PERP", 7_000_000), ("xyz:GOLDUSDC.PERP", 8_050_000), ("@107USDC", 7_900_000));

        BarometerSeriesMarker? read = BarometerSeriesMarker.Parse(marker.ToString());

        Assert.IsNotNull(read);
        Assert.AreEqual(marker.ToString(), read.ToString());
        Assert.AreEqual(marker.Settings, read.Settings);
        Assert.AreEqual("abc", read.Id);
        Assert.AreEqual(From, read.From);
        Assert.AreEqual(Until, read.Until);
        Assert.AreEqual(3, read.Coins.Count);
        Assert.AreEqual(new CandleTime(7_900_000), read.Coins["@107USDC"]);
    }


    /// <summary>The markers from before 29-12-2026 describe a series over another set of coins.</summary>
    [TestMethod]
    public void AnOlderOrDamagedMarkerIsNoMarker()
    {
        Assert.IsNull(BarometerSeriesMarker.Parse(null));
        Assert.IsNull(BarometerSeriesMarker.Parse("volume=15000000;volume24=rolling;depth=500;coins=BTCUSDT.PERP,ETHUSDT.PERP"));
        Assert.IsNull(BarometerSeriesMarker.Parse("volume=0;id=abc;from=1;coins=A@1"));
        Assert.IsNull(BarometerSeriesMarker.Parse("volume=0;id=abc;from=1;until=2;coins=A@x"));
    }


    /// <summary>A coin that has gone took part at the time, so its measured minutes stay right.</summary>
    [TestMethod]
    public void ADelistedCoinLeavesTheSeriesValid()
    {
        Assert.IsNull(Marker(("AAA", 7_000_000), ("BBB", 7_000_000)).FindUnmeasuredCoin(Coins(("AAA", 7_000_000))));
    }


    /// <summary>A coin whose candles were not in the store yet should have taken part and did not.</summary>
    [TestMethod]
    public void ACoinThatWasMissingFromTheMeasurementIsFound()
    {
        Assert.AreEqual("BBB", Marker(("AAA", 7_000_000)).FindUnmeasuredCoin(Coins(("AAA", 7_000_000), ("BBB", 8_050_000))));
    }


    /// <summary>
    /// The same for candles that were fetched further back later on, but only when they reach further
    /// back inside the measured period: what lies before it changes nothing.
    /// </summary>
    [TestMethod]
    public void CandlesFetchedFurtherBackCountOnlyInsideThePeriod()
    {
        BarometerSeriesMarker marker = Marker(("AAA", 8_050_000), ("BBB", 7_900_000));

        Assert.AreEqual("AAA", marker.FindUnmeasuredCoin(Coins(("AAA", 8_020_000), ("BBB", 7_900_000))));
        Assert.IsNull(marker.FindUnmeasuredCoin(Coins(("AAA", 8_050_000), ("BBB", 7_000_000))));
    }


    /// <summary>A run over a later period adds its minutes and the coins listed since.</summary>
    [TestMethod]
    public void AnotherPeriodExtendsTheSameSeries()
    {
        BarometerSeriesMarker marker = Marker(("AAA", 7_000_000));

        BarometerSeriesMarker longer = marker.Extend(new CandleTime(8_100_000), new CandleTime(8_200_000),
            Coins(("AAA", 7_000_000), ("NEW", 8_150_000)));

        Assert.AreEqual(marker.Id, longer.Id);
        Assert.AreEqual(From, longer.From);
        Assert.AreEqual(new CandleTime(8_200_000), longer.Until);
        Assert.IsNull(longer.FindUnmeasuredCoin(Coins(("AAA", 7_000_000), ("NEW", 8_150_000))));

        BarometerSeriesMarker shorter = longer.Extend(new CandleTime(8_050_000), new CandleTime(8_060_000), Coins(("AAA", 7_000_000)));
        Assert.AreEqual(longer.ToString(), shorter.ToString(), "a shorter run takes nothing away");
    }


    /// <summary>
    /// The volume threshold decides which of those coins takes part at each moment, so it changes the
    /// outcome over an identical coin list. This is not theory: the emulator ran from 02-09-2026 with
    /// the threshold at 0 instead of 15 million because a HyperLiquid settings file was left behind,
    /// and that alone made the barometer a different series.
    /// </summary>
    [TestMethod]
    public void TheVolumeThresholdIsPartOfTheMarker()
    {
        Assert.AreNotEqual(BarometerSeriesMarker.SettingsFor(new CryptoQuoteData { Name = "USDT", MinimalVolume = 15000000 }),
                           BarometerSeriesMarker.SettingsFor(new CryptoQuoteData { Name = "USDT", MinimalVolume = 0 }));
    }


    /// <summary>Each quote coin keeps its own series, so each has its own key.</summary>
    [TestMethod]
    public void EveryQuoteCoinHasItsOwnKey()
    {
        Assert.AreNotEqual(BarometerReplay.MarkerKey("USDT"), BarometerReplay.MarkerKey("USDC"));
        StringAssert.Contains(BarometerReplay.MarkerKey("USDT"), "USDT");
    }
}
