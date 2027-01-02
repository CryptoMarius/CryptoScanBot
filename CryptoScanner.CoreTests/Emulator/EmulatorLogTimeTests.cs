using CryptoScanner.Core.Core;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The time of a log line of the emulator: the candle time during a replay, the real time outside it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class EmulatorLogTimeTests
{
    [TestMethod]
    public void EmulatorLogTime_FollowsTheClockOnlyDuringAReplay()
    {
        IClock clock = GlobalData.Clock;
        DateTime simulated = new(2026, 3, 4, 5, 6, 0, DateTimeKind.Utc);
        try
        {
            GlobalData.Clock = new EmulatorClock { UtcNow = simulated };

            ScannerLog.ReplayActive = true;
            Assert.AreEqual(simulated, ScannerLog.EmulatorLogTime());

            // The clock stands still on the end of the run; the log must not
            ScannerLog.ReplayActive = false;
            DateTime before = DateTime.UtcNow;
            DateTime time = ScannerLog.EmulatorLogTime();
            Assert.IsTrue(time >= before && time <= DateTime.UtcNow, $"{time:O}");
        }
        finally
        {
            ScannerLog.ReplayActive = false;
            GlobalData.Clock = clock;
        }
    }
}
