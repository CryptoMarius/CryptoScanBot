using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The Queue folder the emulator works through on its own. What is worth testing is the order the
/// files are taken in, that a file still being written is left alone, and that a finished file
/// keeps its name behind the time stamp - because those three rules are what someone relies on when
/// dropping a file into the folder while nobody is at the machine.
/// </summary>
[TestClass]
public class EmulatorQueueFolderTests
{
    private string _folder = "";

    [TestInitialize]
    public void Setup()
    {
        _folder = Path.Combine(Path.GetTempPath(), "CryptoScanBot-QueueFolderTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }


    /// <summary>Writes the file with both its creation time and its last write time set to <paramref name="whenUtc"/>.</summary>
    private string Put(string name, DateTime whenUtc)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, "[]");
        File.SetCreationTimeUtc(path, whenUtc);
        File.SetLastWriteTimeUtc(path, whenUtc);
        return path;
    }


    [TestMethod]
    public void PickNext_TakesTheOldestJsonFileRegardlessOfItsName()
    {
        // Until 27-12-2026 this was name order ("01-..." before "02-..."); now it is arrival order, so
        // that a second batch of queue files cannot cut into an earlier batch's remaining files just
        // because its own numbering happens to sort earlier (see PickNext's doc comment)
        DateTime old = new(2026, 9, 7, 8, 0, 0, DateTimeKind.Utc);
        string first = Put("02-halves.json", old);
        Put("01-current.json", old.AddMinutes(1));
        Put("00-notes.txt", old);

        Assert.AreEqual(first, EmulatorQueueFolder.PickNext(_folder, old.AddMinutes(2), TimeSpan.FromSeconds(10)));
    }


    [TestMethod]
    public void PickNext_APriorityFileGoesFirstEvenWhenItArrivedLater()
    {
        DateTime old = new(2026, 9, 7, 8, 0, 0, DateTimeKind.Utc);
        Put("01-current.json", old);
        string priority = Put(EmulatorQueueFolder.PriorityPrefix + "rmk.json", old.AddMinutes(1));

        Assert.AreEqual(priority, EmulatorQueueFolder.PickNext(_folder, old.AddMinutes(2), TimeSpan.FromSeconds(10)));
    }


    [TestMethod]
    public void PickNext_LeavesAFileThatIsStillBeingWritten()
    {
        DateTime now = new(2026, 9, 7, 8, 0, 0, DateTimeKind.Utc);
        Put("01-current.json", now.AddSeconds(-3));

        Assert.IsNull(EmulatorQueueFolder.PickNext(_folder, now, TimeSpan.FromSeconds(10)),
            "a file written three seconds ago may still be half-saved");
        Assert.IsNotNull(EmulatorQueueFolder.PickNext(_folder, now.AddSeconds(10), TimeSpan.FromSeconds(10)));
    }


    [TestMethod]
    public void PickNext_ReturnsNullOnAnEmptyOrMissingFolder()
    {
        Assert.IsNull(EmulatorQueueFolder.PickNext(_folder, DateTime.UtcNow, TimeSpan.Zero));

        string missing = Path.Combine(_folder, "not-there-yet");
        Assert.IsNull(EmulatorQueueFolder.PickNext(missing, DateTime.UtcNow, TimeSpan.Zero));
        Assert.IsTrue(Directory.Exists(missing), "the folder is created so a file can be dropped in");
    }


    [TestMethod]
    public void PickNext_LeavesOutTheFilesItIsToldToSkip()
    {
        DateTime old = new(2026, 9, 7, 8, 0, 0, DateTimeKind.Utc);
        string first = Put("01-current.json", old);
        string second = Put("02-halves.json", old);
        HashSet<string> skip = new(StringComparer.OrdinalIgnoreCase) { first };

        Assert.AreEqual(second, EmulatorQueueFolder.PickNext(_folder, old.AddMinutes(1), TimeSpan.Zero, skip),
            "a file the loop is done with but could not move must not be picked up again");
        skip.Add(second);
        Assert.IsNull(EmulatorQueueFolder.PickNext(_folder, old.AddMinutes(1), TimeSpan.Zero, skip));
    }


    [TestMethod]
    public void MoveTo_PutsTheTimeInFrontAndKeepsTheName()
    {
        string file = Put("01-current.json", DateTime.UtcNow);
        string done = Path.Combine(_folder, "Done");
        DateTime at = new(2026, 9, 7, 8, 15, 0);

        string moved = EmulatorQueueFolder.MoveTo(file, done, at);

        Assert.AreEqual(Path.Combine(done, "20260907-0815 01-current.json"), moved);
        Assert.IsTrue(File.Exists(moved));
        Assert.IsFalse(File.Exists(file));
    }


    [TestMethod]
    public void MoveTo_DoesNotOverwriteAFileDoneInTheSameMinute()
    {
        string done = Path.Combine(_folder, "Done");
        DateTime at = new(2026, 9, 7, 8, 15, 0);

        string first = EmulatorQueueFolder.MoveTo(Put("01-current.json", DateTime.UtcNow), done, at);
        string second = EmulatorQueueFolder.MoveTo(Put("01-current.json", DateTime.UtcNow), done, at);

        Assert.AreNotEqual(first, second);
        Assert.IsTrue(File.Exists(first));
        Assert.IsTrue(File.Exists(second));
        StringAssert.EndsWith(second, "20260907-0815-1 01-current.json");
    }


    [TestMethod]
    public void AReleaseBuildLeavesTheDebugOnlyFilesAlone()
    {
        DateTime old = DateTime.UtcNow.AddHours(-1);
        string debugOnly = Put("01-choch" + EmulatorQueueFolder.DebugOnlySuffix, old);
        string release = Put("02-mac.json", old.AddMinutes(1));

        Assert.AreEqual(release, EmulatorQueueFolder.PickNext(_folder, DateTime.UtcNow, TimeSpan.Zero, includeDebugOnly: false));
        Assert.AreEqual(debugOnly, EmulatorQueueFolder.PickNext(_folder, DateTime.UtcNow, TimeSpan.Zero, includeDebugOnly: true),
            "a Debug build runs everything, oldest first");
    }
}
