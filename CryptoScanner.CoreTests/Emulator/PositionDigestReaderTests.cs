using CryptoScanner.Core.Context;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The positions of one coin read back from a digest, for the chart of an emulator run (14-12-2026):
/// what <see cref="PositionDigest.Row"/> writes comes back, and an older digest without the new
/// columns still reads.
/// </summary>
[TestClass]
public class PositionDigestReaderTests
{
    private static readonly DateTime Open = new(2026, 2, 23, 2, 10, 0);


    private static RunPosition Position(int id, int symbolId, DateTime open, DateTime? close) => new()
    {
        Id = id,
        SymbolId = symbolId,
        Side = (int)CryptoTradeSide.Long,
        Status = (int)CryptoPositionStatus.Ready,
        Strategy = "stobb",
        IntervalId = 3,
        CreateTime = open,
        CloseTime = close,
        PartCount = 2,
        Profit = 1.06m,
        Invested = 60m,
        SignalPrice = 233.5m,
        SlPercentage = 31.13m,
        ExitPrice = 236.25m,
        TakeProfitPrice = 236.4m,
        StopPrice = 160.81m,
        // Handed in out of time order: the digest puts them in order
        Fills = [new RunPosition.RunFill(open.AddMinutes(40), 40m, 231m), new RunPosition.RunFill(open.AddMinutes(2), 20m, 233.5m)],
    };


    [TestMethod]
    public void APositionComesBackWithItsFillsExitTakeProfitAndStop()
    {
        string digest = PositionDigest.Pack(PositionDigest.Build(
        [
            Position(1, 7, Open, Open.AddHours(5)),
            Position(2, 8, Open, Open.AddHours(5)),
            Position(3, 7, Open.AddDays(3), Open.AddDays(3).AddHours(1)),
        ]))!;

        List<PositionDigestReader.Entry> entries = PositionDigestReader.ForSymbol(digest, 7, Open.AddHours(-1), Open.AddHours(6));

        Assert.AreEqual(1, entries.Count, "only coin 7, and only inside the window");
        PositionDigestReader.Entry entry = entries[0];
        Assert.AreEqual(1, entry.Number);
        Assert.AreEqual(Open, entry.CreateTime);
        Assert.AreEqual(Open.AddHours(5), entry.CloseTime);
        Assert.AreEqual(236.25m, entry.ExitPrice);
        Assert.AreEqual(236.4m, entry.TakeProfitPrice);
        Assert.AreEqual(160.81m, entry.StopPrice);
        Assert.AreEqual(233.5m, entry.SignalPrice);
        Assert.AreEqual(2, entry.Fills.Count);
        Assert.AreEqual(new PositionDigestReader.Fill(Open.AddMinutes(2), 233.5m, 20m), entry.Fills[0]);
        Assert.AreEqual(new PositionDigestReader.Fill(Open.AddMinutes(40), 231m, 40m), entry.Fills[1]);
    }


    /// <summary>
    /// The chart places a position with CandleTime.FromDateTime, which turns a time that is not UTC
    /// into UTC as if it were local. The moments of the digest must come back as UTC, or a position
    /// stands an hour early in winter (14-12-2026: XPL and DOGE of run 265, RESOLV).
    /// </summary>
    [TestMethod]
    public void TheMomentsComeBackAsUtcSoTheChartPutsThemOnTheirOwnMinute()
    {
        // Winter, when local time differs from UTC here
        DateTime open = new(2026, 1, 2, 11, 42, 0);
        long minutes = (long)(open - CandleTime.Epoch).TotalMinutes;
        string digest = PositionDigest.Pack(PositionDigest.Build([Position(1, 7, open, open.AddHours(3))]))!;

        PositionDigestReader.Entry entry = PositionDigestReader.ForSymbol(digest, 7, open.AddHours(-1), open.AddHours(4))[0];

        Assert.AreEqual(DateTimeKind.Utc, entry.CreateTime.Kind);
        Assert.AreEqual(DateTimeKind.Utc, entry.CloseTime!.Value.Kind);
        Assert.AreEqual(DateTimeKind.Utc, entry.Fills[0].FilledAt.Kind);
        Assert.AreEqual(minutes, CandleTime.FromDateTime(entry.CreateTime).Minutes);
        Assert.AreEqual(minutes + 180, CandleTime.FromDateTime(entry.CloseTime.Value).Minutes);
    }


    [TestMethod]
    public void AnOlderDigestWithoutTheNewColumnsStillReads()
    {
        long open = (long)(Open - CandleTime.Epoch).TotalMinutes;
        string digest = "{\"v\":1,\"cols\":[\"sym\",\"side\",\"open\",\"close\",\"profit\",\"invested\",\"dca\",\"status\",\"strat\",\"iv\",\"price\",\"sl\"]," +
            $"\"rows\":[[7,0,{open},{open + 300},1.06,20,1,2,\"stobb\",3,233.5,31.13]]}}";

        List<PositionDigestReader.Entry> entries = PositionDigestReader.ForSymbol(digest, 7, Open, Open.AddHours(1));

        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual(233.5m, entries[0].SignalPrice);
        Assert.AreEqual(31.13m, entries[0].SlPercentage);
        Assert.IsNull(entries[0].ExitPrice);
        Assert.IsNull(entries[0].TakeProfitPrice);
        Assert.IsNull(entries[0].StopPrice);
        Assert.AreEqual(0, entries[0].Fills.Count);
    }
}
