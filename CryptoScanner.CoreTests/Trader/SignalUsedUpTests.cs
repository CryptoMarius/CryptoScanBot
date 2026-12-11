using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// A signal that opened a position is used up (04-12-2026). Left in its list it was judged again on
/// every close of its interval until it expired, and while the entry still waited it replaced its own
/// position on the same signal and price (run 2528: 4.018 cancelled 15m positions). Only that signal
/// goes: the signals of other intervals stay, so a newer signal can still replace a waiting entry.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SignalUsedUpTests : TestBase
{
    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
    }


    private static CryptoSignal Signal(CryptoSymbol symbol, CryptoInterval interval, decimal price) => new()
    {
        Exchange = symbol.Exchange,
        ExchangeId = symbol.ExchangeId,
        Symbol = symbol,
        SymbolId = symbol.Id,
        Interval = interval,
        IntervalId = interval.Id,
        Candle = null,
        Side = CryptoTradeSide.Long,
        //Strategy = "stobb.band",
        Strategy = "stobb",
        SignalPrice = price,
    };

    private static CryptoSymbolInterval Interval(CryptoIntervalPeriod period)
    {
        CryptoInterval interval = GlobalData.IntervalList.First(x => x.IntervalPeriod == period);
        return new CryptoSymbolInterval { Interval = interval, IntervalPeriod = period };
    }


    [TestMethod]
    public void TheSignalThatOpenedThePosition_LeavesItsList()
    {
        CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoSymbolInterval interval15m = Interval(CryptoIntervalPeriod.interval15m);
        CryptoSignal signal = Signal(symbol, interval15m.Interval!, 100m);
        interval15m.SignalList.Add(signal);

        PositionMonitor.SignalUsedUp(interval15m, signal);

        Assert.AreEqual(0, interval15m.SignalList.Count, "judged again on the next 15m close, it would replace its own waiting position");
    }


    [TestMethod]
    public void OtherSignals_Stay()
    {
        CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoSymbolInterval interval15m = Interval(CryptoIntervalPeriod.interval15m);
        CryptoSymbolInterval interval1h = Interval(CryptoIntervalPeriod.interval1h);
        CryptoSignal used = Signal(symbol, interval15m.Interval!, 100m);
        CryptoSignal other = Signal(symbol, interval15m.Interval!, 99m);
        CryptoSignal higher = Signal(symbol, interval1h.Interval!, 98m);
        interval15m.SignalList.Add(used);
        interval15m.SignalList.Add(other);
        interval1h.SignalList.Add(higher);

        PositionMonitor.SignalUsedUp(interval15m, used);

        CollectionAssert.AreEqual(new[] { other }, interval15m.SignalList);
        CollectionAssert.AreEqual(new[] { higher }, interval1h.SignalList);
    }


    [TestMethod]
    public void ASignalThatIsNotInTheList_ChangesNothing()
    {
        CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CryptoSymbolInterval interval15m = Interval(CryptoIntervalPeriod.interval15m);
        CryptoSignal inList = Signal(symbol, interval15m.Interval!, 100m);
        interval15m.SignalList.Add(inList);

        // The parallel path and the path for more positions per coin remove it themselves as well
        PositionMonitor.SignalUsedUp(interval15m, Signal(symbol, interval15m.Interval!, 100m));

        CollectionAssert.AreEqual(new[] { inList }, interval15m.SignalList);
    }
}
