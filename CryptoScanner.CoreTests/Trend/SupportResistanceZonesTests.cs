using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trend;

namespace CryptoScanner.CoreTests.Trend;

/// <summary>The support and resistance zones (31-12-2026) and the flips on them, on hand-made price paths and on HBARUSDT 12h.</summary>
[TestClass]
public class SupportResistanceZonesTests : TestBase
{
    /// <summary>
    /// Candles that walk in steps of one from point to point, each candle one high with a wick of 0.25 on both
    /// sides. The first 13 have no ATR, so the first point has to lie further away than that.
    /// </summary>
    private static List<CryptoCandle> Path(params decimal[] points)
    {
        InitTestSession();
        List<CryptoCandle> candles = [];
        decimal price = points[0];
        for (int p = 1; p < points.Length; p++)
        {
            while (price != points[p])
            {
                decimal next = price + Math.Sign(points[p] - price);
                candles.Add(new CryptoCandle
                {
                    OpenTime = new CandleTime((uint)(1_000_000 + candles.Count * 60)),
                    TickDecimals = 2,
                    Open = price,
                    High = Math.Max(price, next) + 0.25m,
                    Low = Math.Min(price, next) - 0.25m,
                    Close = next,
                    Volume = 1,
                });
                price = next;
            }
        }
        return candles;
    }

    private static List<SupportResistanceZone> Zones(List<CryptoCandle> candles)
        => [.. SupportResistanceZones.Find(candles).Select(z => z.Zone)];

    [TestMethod]
    public void ARangeHasItsZonesAtTheEdges()
    {
        List<SupportResistanceZone> zones = Zones(Path(80, 110, 100, 110, 100, 110, 100, 105));

        Assert.AreEqual(2, zones.Count, "the two edges, nothing in the middle");
        SupportResistanceZone support = zones.Single(z => z.IsSupport);
        SupportResistanceZone resistance = zones.Single(z => !z.IsSupport);
        Assert.AreEqual(3, resistance.Touches);
        Assert.AreEqual(110.25, resistance.High, 1e-9, "up to the tip of the wick");
        Assert.IsTrue(resistance.Low <= 110 && resistance.Low > 109.5, "from the bodies");
        Assert.AreEqual(3, support.Touches);
        Assert.AreEqual(99.75, support.Low, 1e-9);
    }

    [TestMethod]
    public void OneTurnIsNoZone()
        => Assert.AreEqual(0, Zones(Path(100, 120, 95)).Count);

    [TestMethod]
    public void ABrokenResistanceIsSupport()
    {
        // Twice a high at 110, then through it, and back to it from above
        List<SupportResistanceZone> zones = Zones(Path(80, 110, 100, 110, 103, 120, 110, 118));
        SupportResistanceZone zone = zones.Single(z => z.Low <= 110.25 && z.High >= 109.75);
        Assert.IsTrue(zone.IsSupport);
        Assert.AreEqual(3, zone.Touches, "two highs and the retest from above");
    }

    [TestMethod]
    public void AZoneThePriceWentThroughAndCameBackIsGone()
    {
        // Two lows at 100, then down through it and straight back up
        List<CryptoCandle> before = Path(115, 100, 110, 100, 110);
        Assert.IsTrue(Zones(before).Any(z => z.Low <= 100 && z.High >= 99.75), "it was there before");
        List<CryptoCandle> after = Path(115, 100, 110, 100, 110, 85, 110);
        Assert.IsFalse(Zones(after).Any(z => z.Low <= 100 && z.High >= 99.75), "ignored twice in a row");
    }

    /// <summary>
    /// The scan of srflip on these zones: twice a high at 110, one candle that closes beyond the zone, away from
    /// it, and back to its top. The stop lies beyond the other edge.
    /// </summary>
    [TestMethod]
    public void AZoneThatBreaksAndHoldsIsAFlip()
    {
        List<CryptoCandle> candles = Path(80, 110, 100, 110, 103, 120, 110, 118);
        List<SupportResistanceEvent> events = [.. SupportResistance.Scan(candles).Events.Where(e => e.Kind == SupportResistanceKind.Horizontal)];

        SupportResistanceEvent breakout = events.First(e => e.Side == CryptoTradeSide.Long && Math.Abs(e.Level - 110) < 0.5);
        Assert.AreEqual(SupportResistanceEventType.Breakout, breakout.Type);
        Assert.AreEqual(111m, candles[breakout.Index].Close, "the first close above the zone");
        Assert.AreEqual(110m, candles[breakout.Index].Open);

        SupportResistanceEvent flip = events.Single(e => e.Type == SupportResistanceEventType.Flip && e.Side == CryptoTradeSide.Long);
        Assert.AreEqual(2, flip.Touches, "the two highs, the retest itself does not count yet");
        Assert.IsTrue(flip.Index > breakout.Index + 5, "after the price ran away and came back");
        Assert.IsTrue(candles[flip.Index].Close > 110.25m, "closed above the zone");
        Assert.IsTrue(flip.Cancel < 110 && flip.Stop < flip.Cancel, "the stop lies beyond the bottom of the zone");
    }

    [TestMethod]
    public void ACloseBackThroughTheZoneIsNoFlip()
    {
        // The same breakout, but the price falls straight back through the zone
        List<CryptoCandle> candles = Path(80, 110, 100, 110, 103, 114, 100);
        Assert.IsFalse(SupportResistance.Scan(candles).Events.Any(e => e.Kind == SupportResistanceKind.Horizontal
            && e.Type == SupportResistanceEventType.Flip && Math.Abs(e.Level - 110) < 0.5 && candles[e.Index].Close < 110));
    }

    [TestMethod]
    public void TooFewCandlesGiveNoZones()
    {
        Assert.AreEqual(0, SupportResistanceZones.Find([]).Count);
        Assert.AreEqual(0, Zones(Path(100, 110)).Count);
    }

    /// <summary>
    /// HBARUSDT 12h (Binance Perpetual, 02-03-2026 .. 07-11-2026), the chart where the merged levels made one
    /// block of 0.0637 .. 0.0778 and later one of 0.0715 .. 0.0768. The zone at 0.0645 .. 0.0665 was drawn by
    /// hand on TradingView.
    /// </summary>
    [TestMethod]
    public void TheZonesOfHbarAreNarrowAndApart()
    {
        InitTestSession();
        CryptoCandleList list = [];
        string path = System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!;
        LoadCandleDataFromDisk(list, System.IO.Path.Combine(path, "Zones", "Data", "HBARUSDT-12h.json"));
        List<CryptoCandle> candles = [.. list.Values];

        List<SupportResistanceZone> zones = Zones(candles);
        foreach (SupportResistanceZone z in zones)
            Console.WriteLine($"{(z.IsSupport ? "support" : "resistance")} {z.Low:0.00000}-{z.High:0.00000} {z.Touches}x");

        double price = (double)candles[^1].Close;
        Assert.IsTrue(zones.Count(z => z.IsSupport) <= SupportResistanceZones.PerSide);
        Assert.IsTrue(zones.Count(z => !z.IsSupport) <= SupportResistanceZones.PerSide);
        foreach (SupportResistanceZone zone in zones)
        {
            Assert.IsTrue(zone.Touches >= 2);
            Assert.IsTrue(zone.High - zone.Low < 0.002, "a zone stays narrow");
            Assert.AreEqual(zone.IsSupport, zone.Price < price);
            Assert.IsFalse(zones.Any(o => o != zone && o.Low <= zone.High && o.High >= zone.Low), "no overlap");
        }
        Assert.IsTrue(zones.Any(z => z.IsSupport && z.Low <= 0.0665 && z.High >= 0.0645), "the zone drawn by hand");
    }
}
