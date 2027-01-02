using CryptoScanner.Core.Model;
using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// A hole in a higher interval may only be filled flat when the exchange was asked for that interval. A
/// purely derived one misses a candle because the 1m is not there: the daily candles of 894 Mexc Spot coins
/// stood still for months that way.
/// </summary>
[TestClass]
public class EmulatorFlatFillTests
{
    private static readonly CandleTime OneMinuteStart = new(8_930_880);

    [TestMethod]
    public void DerivedIntervalIsNotFilled()
        => Assert.IsFalse(EmulatorCandleSync.MayFillFlat(true, false, OneMinuteStart, OneMinuteStart));

    [TestMethod]
    public void WarmupOfAHigherIntervalIsFilled()
        => Assert.IsTrue(EmulatorCandleSync.MayFillFlat(true, false, OneMinuteStart - 1440, OneMinuteStart));

    [TestMethod]
    public void OneMinuteIsFilled()
        => Assert.IsTrue(EmulatorCandleSync.MayFillFlat(true, true, OneMinuteStart, OneMinuteStart));

    [TestMethod]
    public void EveryIntervalIsFilledWhenEachIsAskedOnItsOwn()
        => Assert.IsTrue(EmulatorCandleSync.MayFillFlat(false, false, OneMinuteStart, OneMinuteStart));
}
