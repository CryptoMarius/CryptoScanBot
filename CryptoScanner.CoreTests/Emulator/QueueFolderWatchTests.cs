using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The waiting time of a queue file in the log, and the line for a look that comes late. A file that is
/// released by renaming it is the case it was made for: its own dates say nothing about when that was.
/// </summary>
[TestClass]
public class QueueFolderWatchTests
{
    private static readonly DateTime Start = new(2027, 1, 1, 19, 0, 0, DateTimeKind.Utc);
    private string _folder = "";

    [TestInitialize]
    public void Setup()
    {
        _folder = Path.Combine(Path.GetTempPath(), "CryptoScanBot-QueueFolderWatchTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }


    [TestMethod]
    public void WaitedText_AFileReleasedByRenamingCountsFromTheLookBeforeIt()
    {
        string parked = Path.Combine(_folder, "71b.json.na-nieuwe-build");
        string file = Path.Combine(_folder, "71b.json");
        File.WriteAllText(parked, "[]");
        File.SetCreationTimeUtc(parked, Start.AddHours(-1));
        File.SetLastWriteTimeUtc(parked, Start.AddHours(-1));

        QueueFolderWatch watch = new();
        watch.Look(_folder, Start);
        File.Move(parked, file);
        watch.Look(_folder, Start.AddSeconds(262));

        Assert.AreEqual("it waited between 0:00:00 and 0:04:22 (not there yet at the look of 19:00:00 UTC)", watch.WaitedText(file));
    }


    [TestMethod]
    public void WaitedText_AFileThatWasSeenBeforeCountsFromThatLook()
    {
        string file = Path.Combine(_folder, "b.json");
        QueueFolderWatch watch = new();
        watch.Look(_folder, Start);
        File.WriteAllText(file, "[]");
        watch.Look(_folder, Start.AddSeconds(30));
        watch.Look(_folder, Start.AddSeconds(3690));

        Assert.AreEqual("it waited between 1:01:00 and 1:01:30 (not there yet at the look of 19:00:00 UTC)", watch.WaitedText(file));
    }


    [TestMethod]
    public void WaitedText_AFileOfTheFirstLookHasNoLongestTime()
    {
        string file = Path.Combine(_folder, "a.json");
        File.WriteAllText(file, "[]");
        QueueFolderWatch watch = new();
        watch.Look(_folder, Start);

        Assert.AreEqual("it waited at least 0:00:00 (already there at the first look, 19:00:00 UTC)", watch.WaitedText(file));
    }


    [TestMethod]
    public void WaitedText_AFileThatComesBackStartsAgain()
    {
        string file = Path.Combine(_folder, "a.json");
        File.WriteAllText(file, "[]");
        QueueFolderWatch watch = new();
        watch.Look(_folder, Start);
        File.Delete(file);
        watch.Look(_folder, Start.AddMinutes(10));
        Assert.AreEqual("waiting time unknown", watch.WaitedText(file));
        File.WriteAllText(file, "[]");
        watch.Look(_folder, Start.AddMinutes(11));

        Assert.AreEqual("it waited between 0:00:00 and 0:01:00 (not there yet at the look of 19:10:00 UTC)", watch.WaitedText(file));
    }


    [TestMethod]
    public void LateLookText_OnlyWhenItIsMoreThanTheToleranceLate()
    {
        TimeSpan planned = TimeSpan.FromSeconds(30);
        Assert.IsNull(QueueFolderWatch.LateLookText(planned, planned, TimeSpan.FromSeconds(40)));
        Assert.AreEqual("this look comes 0:04:10 after the previous one instead of 0:00:30: "
            + "the timer fired after 0:00:31, the window went on 0:03:39 later",
            QueueFolderWatch.LateLookText(planned, TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(250)));
    }


    [TestMethod]
    public void SlowLookText_OnlyWhenTheLookItselfTookLong()
    {
        Assert.IsNull(QueueFolderWatch.SlowLookText(TimeSpan.FromSeconds(10)));
        StringAssert.StartsWith(QueueFolderWatch.SlowLookText(TimeSpan.FromSeconds(75)), "this look took 0:01:15 ");
    }
}
