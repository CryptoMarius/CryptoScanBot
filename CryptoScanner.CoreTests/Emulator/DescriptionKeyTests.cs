using CryptoScanner.Emulator.Engine;

using System.Text.Json;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>"Label" became "Description" on 02-01-2027; files and stored runs from before that date keep working.</summary>
[TestClass]
public class DescriptionKeyTests
{
    [TestMethod]
    [DataRow("""{"Label":"old"}""", "old")]
    [DataRow("""{"Description":"new"}""", "new")]
    [DataRow("""{"Label":"old","Description":"new"}""", "new")]
    [DataRow("""{"Description":"new","Label":"old"}""", "new")]
    public void BothNamesAreRead(string json, string expected)
    {
        Assert.AreEqual(expected, JsonSerializer.Deserialize<EmulatorQueueEntry>(json)!.Description);
        Assert.AreEqual(expected, JsonSerializer.Deserialize<EmulatorRunConfig>(json)!.Description);
    }


    [TestMethod]
    public void OnlyDescriptionIsWritten()
    {
        foreach (string json in new[]
        {
            JsonSerializer.Serialize(new EmulatorQueueEntry { Description = "text" }),
            JsonSerializer.Serialize(new EmulatorRunConfig { Description = "text" }),
        })
        {
            Assert.IsTrue(json.Contains("\"Description\":\"text\""));
            Assert.IsFalse(json.Contains("\"Label\""));
        }
    }
}
