using CryptoScanner.Emulator.ViewModels;

using System.Reflection;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// The run's GitSha comes from the commit stamped into the emulator assembly at build time
/// (Directory.Build.props, target StampGitCommit), not from a git call in the current directory:
/// the emulator runs from a copied bin folder where that call finds no repository, which left the
/// field empty for every Session2 run. Only stored, never read by the trader.
/// </summary>
[TestClass]
public class BuildGitCommitTests
{
    private static string? StampedCommit()
    {
        return typeof(MainWindowViewModel).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "GitCommit")?.Value;
    }


    [TestMethod]
    public void GitShaIsTheCommitStampedIntoTheEmulatorAssembly()
    {
        string? stamped = StampedCommit();
        if (string.IsNullOrWhiteSpace(stamped))
            Assert.Inconclusive("this build carries no GitCommit stamp (DisableGitStamp, or no git at build time)");

        Assert.AreEqual(stamped!.Trim(), MainWindowViewModel.GetBuildGitCommit());
    }


    [TestMethod]
    public void StampLooksLikeAShortCommitWithAnOptionalDirtyFlag()
    {
        string? commit = MainWindowViewModel.GetBuildGitCommit();
        if (commit == null)
            Assert.Inconclusive("this build carries no GitCommit stamp");

        // git describe --always --dirty --abbrev=8: eight hex digits, "-dirty" when the build had
        // uncommitted changes. A tag in the repository would make describe return the tag name
        // instead; there are none today, and this test is where that would show.
        StringAssert.Matches(commit, new System.Text.RegularExpressions.Regex("^[0-9a-f]{8}(-dirty)?$"));
    }
}
