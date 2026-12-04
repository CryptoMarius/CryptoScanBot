using CryptoScanner.Analyzers.Stobb;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Signal;

namespace CryptoScanner.CoreTests.Signal;

/// <summary>
/// The indicators are prepared on the intervals of the side a strategy is enabled on, and only that
/// side (04-12-2026). A long-only stobb.band run also prepared the intervals of the short side
/// (1m, 2m, 3m) that no strategy read: 2.1 preparations per 1m candle instead of 0.77 (run 2528).
/// </summary>
[DoNotParallelize]
[TestClass]
public class SignalPreparePerSideTests : TestBase
{
    private List<string> _longStrategies = [];
    private List<string> _shortStrategies = [];
    private List<string> _longIntervals = [];
    private List<string> _shortIntervals = [];

    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        _longStrategies = [.. GlobalData.Settings.Signal.Long.Strategy];
        _shortStrategies = [.. GlobalData.Settings.Signal.Short.Strategy];
        _longIntervals = [.. GlobalData.Settings.Signal.Long.Interval];
        _shortIntervals = [.. GlobalData.Settings.Signal.Short.Interval];
        RegisterPlugin(new StobbPlugin());

        GlobalData.Settings.Signal.Long.Interval = ["2m", "5m", "15m"];
        GlobalData.Settings.Signal.Short.Interval = ["1m", "2m", "3m"];
    }

    [TestCleanup]
    public void Restore()
    {
        GlobalData.Settings.Signal.Long.Strategy = _longStrategies;
        GlobalData.Settings.Signal.Short.Strategy = _shortStrategies;
        GlobalData.Settings.Signal.Long.Interval = _longIntervals;
        GlobalData.Settings.Signal.Short.Interval = _shortIntervals;
        SignalPrepare.Prepare();
    }


    [TestMethod]
    public void LongOnly_PreparesOnlyTheLongIntervals()
    {
        GlobalData.Settings.Signal.Long.Strategy = ["stobb"];
        GlobalData.Settings.Signal.Short.Strategy = [];

        SignalPrepare.Prepare();

        CollectionAssert.AreEqual(new List<string> { "2m", "5m", "15m" }, SignalPrepare.IndicatorIntervals.ToList());
    }


    [TestMethod]
    public void ShortOnly_PreparesOnlyTheShortIntervals()
    {
        GlobalData.Settings.Signal.Long.Strategy = [];
        GlobalData.Settings.Signal.Short.Strategy = ["stobb"];

        SignalPrepare.Prepare();

        CollectionAssert.AreEqual(new List<string> { "1m", "2m", "3m" }, SignalPrepare.IndicatorIntervals.ToList());
    }


    [TestMethod]
    public void BothSides_PrepareTheIntervalsOfBoth()
    {
        GlobalData.Settings.Signal.Long.Strategy = ["stobb"];
        GlobalData.Settings.Signal.Short.Strategy = ["stobb"];

        SignalPrepare.Prepare();

        CollectionAssert.AreEqual(new List<string> { "1m", "2m", "3m", "5m", "15m" }, SignalPrepare.IndicatorIntervals.ToList());
    }
}
