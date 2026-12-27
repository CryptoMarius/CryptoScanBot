using System.Text.Json;

using CryptoScanner.Core.Core;
using CryptoScanner.Core.Services;

namespace CryptoScanner.Emulator;

/// <summary>
/// One small JSON file that remembers a handful of choices across restarts, outside the database and
/// outside the DI-registered <see cref="ApplicationStateService"/> (whose services are not up yet when
/// the SetupWindow needs this): the data folder, the candle folder and the exchange chosen in the
/// SetupWindow, so the next launch pre-fills them instead of forcing them through the picker/combo
/// again, and the end date last typed into the Results tab's "Extend to…" dialog, so repeated extends
/// default to the same date instead of each defaulting to the end of the candles that are in.
/// <para>
/// Lives at the OS user-app base (not inside the chosen emulator folder — it has to survive folder
/// switches). With <c>-f</c> on the command line it lives in that folder instead, the same folder the
/// live scanner takes from <c>-f</c>. Two emulators started side by side (Binance and HyperLiquid, each
/// with its own <c>-f</c>) then each remember their own choices instead of overwriting each other's -
/// without <c>-f</c>, or with the same <c>-f</c> on both, they share one file and the last one to save
/// wins. <c>-e</c> (the exchange to start with) has no effect on where this file lives.
/// </para>
/// <para>
/// Replaces the three separate files "emulator-last-folder.txt", "emulator-last-candle-folder.txt" and
/// "emulator-last-exchange.txt" (14-12-2026). A memory folder that still has those and not yet the new
/// file is read once to seed it, so nobody's last choices are lost by the switch.
/// </para>
/// </summary>
public static class LastFolderMemory
{
    private const string FileName = "emulator-last-choices.json";

    // The three files this replaces, kept only to migrate their content once.
    private const string LegacyFolderFileName = "emulator-last-folder.txt";
    private const string LegacyCandleFolderFileName = "emulator-last-candle-folder.txt";
    private const string LegacyExchangeFileName = "emulator-last-exchange.txt";


    private class Choices
    {
        public string? Folder { get; set; }
        public string? CandleFolder { get; set; }
        public string? Exchange { get; set; }

        /// <summary>The end date last typed into "Extend to…" (yyyy-MM-dd), so repeated extends agree.</summary>
        public string? ExtendDefaultDate { get; set; }
    }


    /// <summary>
    /// The OS-specific platform service. The setup dialog runs before the services are registered,
    /// so it is created here instead of taken from GlobalData.
    /// </summary>
    internal static IPlatformService CreatePlatformService()
    {
        return OperatingSystem.IsWindows()
            ? new WindowsPlatformService()
            : OperatingSystem.IsMacOS()
                ? new MacOSPlatformService()
                : OperatingSystem.IsLinux()
                    ? new LinuxPlatformService()
                    : throw new PlatformNotSupportedException($"Platform not supported: {Environment.OSVersion.Platform}");
    }


    /// <summary>
    /// The folder the file is kept in: the <c>-f</c> folder when one was given, otherwise the
    /// application folder of the user ({AppData}/CryptoScanBot) - both through
    /// <see cref="IPlatformService.GetDataDirectory"/>, the same rules as the live scanner.
    /// </summary>
    internal static string MemoryFolder()
    {
        return CreatePlatformService().GetDataDirectory();
    }


    private static string FilePathFor(string fileName) => Path.Combine(MemoryFolder(), fileName);


    private static Choices Load_()
    {
        string path = FilePathFor(FileName);
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Choices>(File.ReadAllText(path)) ?? new Choices();
        }
        catch
        {
            // Fall through to a blank set of choices - an unreadable file is not worth surfacing.
        }

        // Not written yet: seed it from the three files it replaces, read once.
        Choices seeded = new()
        {
            Folder = ReadLegacy(LegacyFolderFileName),
            CandleFolder = ReadLegacy(LegacyCandleFolderFileName),
            Exchange = ReadLegacy(LegacyExchangeFileName),
        };
        if (seeded.Folder != null || seeded.CandleFolder != null || seeded.Exchange != null)
            Save_(seeded);
        return seeded;
    }


    private static string? ReadLegacy(string fileName)
    {
        try
        {
            string path = FilePathFor(fileName);
            if (!File.Exists(path))
                return null;
            string content = File.ReadAllText(path).Trim();
            return string.IsNullOrEmpty(content) ? null : content;
        }
        catch
        {
            return null;
        }
    }


    private static void Save_(Choices choices)
    {
        try
        {
            string path = FilePathFor(FileName);
            string? parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.WriteAllText(path, JsonSerializer.Serialize(choices));
        }
        catch
        {
            // Non-fatal: forgetting the last choice is annoying, not a bug worth surfacing.
        }
    }


    /// <summary>The folder given with <c>-f</c>, or null when the emulator was started without it.</summary>
    internal static string? FolderParameter()
    {
        ApplicationParams.InitApplicationOptions();
        string? folder = ApplicationParams.Options?.AppDataFolder;
        return string.IsNullOrWhiteSpace(folder) ? null : folder;
    }


    /// <summary>The exchange given with <c>-e</c>, or null when the emulator was started without it.</summary>
    internal static string? ExchangeParameter()
    {
        ApplicationParams.InitApplicationOptions();
        string? exchange = ApplicationParams.Options?.ExchangeName;
        return string.IsNullOrWhiteSpace(exchange) ? null : GlobalData.FixLegacyExchangeName(exchange.Trim());
    }


    public static string? Load() => Load_().Folder;

    public static void Save(string folder)
    {
        Choices choices = Load_();
        choices.Folder = folder;
        Save_(choices);
    }


    public static string? LoadCandleFolder() => Load_().CandleFolder;

    public static void SaveCandleFolder(string folder)
    {
        Choices choices = Load_();
        choices.CandleFolder = folder;
        Save_(choices);
    }


    public static string? LoadExchange() => Load_().Exchange;

    public static void SaveExchange(string exchange)
    {
        Choices choices = Load_();
        choices.Exchange = exchange;
        Save_(choices);
    }


    /// <summary>
    /// The end date last confirmed in "Extend to…" (so every extend defaults to the same date instead
    /// of each one defaulting to the end of the candles that are in), or null the first time.
    /// </summary>
    public static DateTime? LoadExtendDefaultDate()
    {
        string? text = Load_().ExtendDefaultDate;
        return DateTime.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateTime date) ? date : null;
    }

    public static void SaveExtendDefaultDate(DateTime date)
    {
        Choices choices = Load_();
        choices.ExtendDefaultDate = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Save_(choices);
    }
}
