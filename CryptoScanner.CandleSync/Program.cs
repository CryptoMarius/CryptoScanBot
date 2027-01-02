using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Emulator;
using CryptoScanner.Emulator.Engine;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CandleSync;

/// <summary>
/// Brings the emulator's candle database of one exchange up to date, without opening an emulator:
/// <code>
/// CryptoScanBot.CandleSync.exe --exchange "Binance Perpetual" --candles E:\CryptoScanBot\Data\Emulator
///                              --from 2026-01-01 [--scanner E:\CryptoScanBot\Data\Binance\Perpetual]
/// </code>
/// <list type="number">
/// <item>The symbols are fetched from the exchange, in a work folder of its own
/// (&lt;candles&gt;\CandleSync\&lt;exchange&gt;), so no emulator or scanner folder is touched.</item>
/// <item>With --scanner: the newest 1m candles of that scanner are copied first, only what lies
/// after the last 1m candle the emulator database already has. A running scanner keeps them up to
/// date anyway, so this saves the exchange the work.</item>
/// <item>Then what is still missing comes from the exchange, up to now, and every higher interval
/// is derived from 1m - the emulator's own routine (<see cref="EmulatorCandleSync"/>), the same as
/// the "Update candles" button.</item>
/// </list>
/// The symbols are the ones the emulator database already holds 1m of, plus every symbol of the
/// exchange whose daily volume reached --min-volume (default 250,000 in the quote) on at least one day
/// since --from. So a missing database is created and filled without a scanner, and a coin that was
/// liquid in January but is quiet now is not left out. On HyperLiquid it is also what keeps the history
/// whole: the exchange serves only its newest 5000 candles per interval (3.5 days of 1m), so run this
/// at least every three days.
/// </summary>
internal static partial class Program
{
    private static readonly Regex SymbolProgress = new(@"(\d+)/(\d+)", RegexOptions.Compiled);
    private static bool _lineOpen;
    // "HyperLiquid.Spot " in front of every console line: the batch file runs one exchange after another
    private static string _exchangeLabel = "";
    private static Dictionary<string, string> Options = [];

    /// <summary>The daily volume a symbol must reach on one day to be brought along (--min-volume)</summary>
    private const decimal DefaultMinimalDailyVolume = 250_000;
    private static decimal MinimalDailyVolume = DefaultMinimalDailyVolume;
    /// <summary>
    /// Where the work folders and the report are (--work), the candle folder when it is not given. Since 02-01-2027
    /// the candle databases of Binance Perpetual and HyperLiquid Perpetual are on another disk than the others, while
    /// all exchanges still share one report.
    /// </summary>
    private static string WorkRoot(string candleFolder)
        => Options.TryGetValue("work", out string? work) ? Path.GetFullPath(work) : candleFolder;
    /// <summary>The start of the candle-sync-all run (--run); null when this sync runs on its own</summary>
    private static DateTime? RunStartedLocal;


    public static async Task<int> Main(string[] args)
    {
        // The status texts carry an ellipsis and arrows
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Options = ParseArguments(args);

        // --report <candle folder> [--log <log of candle-sync-all>] [--day yyyy-mm-dd]: only the HTML pages
        // of the checks the syncs of that day wrote (SyncReport), no exchange is touched
        // Since 30-11-2026 one page per run: [--run yyyyMMddHHmmss], the start of candle-sync-all
        if (Options.TryGetValue("report", out string? reportCandleFolder))
        {
            // --candles <folder>: another folder with candle databases, besides the one of the report (since 02-01-2027)
            if (Options.TryGetValue("candles", out string? otherCandleFolder))
                SyncReport.OtherCandleFolder = Path.GetFullPath(otherCandleFolder);
            return SyncReport.Run(Path.GetFullPath(reportCandleFolder), Options.GetValueOrDefault("log"), Options.GetValueOrDefault("run"), Options.GetValueOrDefault("day"));
        }

        // --vacuum-only <exchange> --candles <folder>: just the VACUUM, nothing else. Since 27-12-2026
        // this is how RunAsync hands a due VACUUM off to a process of its own instead of running it
        // inside the regular sync, so the next exchange in candle-sync-all.cmd does not wait for it
        // (see StartDetachedVacuum).
        if (Options.TryGetValue("vacuum-only", out string? vacuumExchangeName))
        {
            if (!Options.TryGetValue("candles", out string? vacuumCandleFolder))
            {
                Console.WriteLine("--vacuum-only needs --candles <folder>");
                return 2;
            }
            try
            {
                return await VacuumOnlyAsync(vacuumExchangeName, Path.GetFullPath(vacuumCandleFolder));
            }
            finally
            {
                DataFolderLock.Release();
            }
        }

        // --run yyyyMMddHHmmss: the start of the candle-sync-all run this sync is part of, so all its
        // exchanges land on one report page, also when the run passes midnight
        if (Options.TryGetValue("run", out string? runText))
        {
            if (!ExchangeCheck.TryParseRunStamp(runText, out DateTime runStarted))
            {
                Console.WriteLine($"--run {runText} is not a moment (yyyyMMddHHmmss)");
                return 2;
            }
            RunStartedLocal = runStarted;
        }

        if (!Options.TryGetValue("exchange", out string? exchangeName) || !Options.TryGetValue("candles", out string? candleFolder)
            || !Options.TryGetValue("from", out string? fromText)
            || !DateTime.TryParseExact(fromText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime fromDate))
        {
            Console.WriteLine("Usage: CryptoScanBot.CandleSync --exchange \"Binance Perpetual\" --candles <folder> --from yyyy-mm-dd [--scanner <folder>]");
            Console.WriteLine("  --exchange  the exchange, under the name the scanner uses");
            Console.WriteLine("  --candles   the folder with the emulator candle databases (<exchange>.db)");
            Console.WriteLine("  --work      optional: the folder with the CandleSync work folders and report, default the one of --candles");
            Console.WriteLine("  --from      the first day the emulator needs");
            Console.WriteLine("  --scanner   optional: the data folder of a scanner of this exchange, its newest candles are copied first");
            Console.WriteLine("  --symbols   optional, for a trial: only these symbols (comma separated scanner names)");
            Console.WriteLine("  --min-volume optional: the daily volume (in the quote) a new symbol must reach on one day, default 250000");
            Console.WriteLine("  --backfill  optional, yyyy-mm-dd before --from: only add the older history from that day up to --from,");
            Console.WriteLine("              once per symbol (no regular sync in that run); afterwards --from can move to that day");
            Console.WriteLine("  --early-history only  optional: only fetch what lies between --from and a late first 1m candle, as 1m or");
            Console.WriteLine("              else as the lowest interval the exchange still serves (no regular sync in that run)");
            Console.WriteLine("  --day-check only  optional: only lay every day next to the daily candles of the exchange (\"new\": only what was not checked yet)");
            Console.WriteLine("  --known-only yes  optional: no new symbols, only the ones the database already holds");
            Console.WriteLine("  --run       optional, yyyyMMddHHmmss: the start of the candle-sync-all run, its report page");
            Console.WriteLine("  --request-limit optional: page requests the repair of holes may use in this run, default 12000");
            Console.WriteLine("Or: CryptoScanBot.CandleSync --report <folder> [--candles <other candle folder>] [--log <log>] [--run yyyyMMddHHmmss | --day yyyy-mm-dd]");
            Console.WriteLine("  writes the HTML report of the checks of that run (default the newest) and the index");
            return 2;
        }
        Options.TryGetValue("scanner", out string? scannerFolder);
        MinimalDailyVolume = DefaultMinimalDailyVolume;
        if (Options.TryGetValue("min-volume", out string? volumeText))
        {
            if (!decimal.TryParse(volumeText, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal volume) || volume < 0)
            {
                Console.WriteLine($"--min-volume {volumeText} is not a number");
                return 2;
            }
            MinimalDailyVolume = volume;
        }
        DateTime? backfillDate = null;
        if (Options.TryGetValue("backfill", out string? backfillText))
        {
            if (!DateTime.TryParseExact(backfillText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime backfill)
                || backfill >= fromDate)
            {
                Console.WriteLine($"--backfill {backfillText} is not a date (yyyy-mm-dd) before --from {fromText}");
                return 2;
            }
            backfillDate = backfill;
        }

        // The scanner's own command line parser is never fed these arguments (it does not know them)
        ApplicationParams.Options = new ApplicationParams();

        // One exchange after the other on a few connections, so each can have a real page cache
        CandleDatabase.CacheMegabytes = CandleCacheMegabytes;

        // The same process setup as the emulator's Program.Main and App.OnFrameworkInitializationCompleted
        ExchangeProvider.Register();
        GlobalData.IsEmulatorMode = true;
        GlobalData.Clock = new EmulatorClock { UtcNow = DateTime.UtcNow };
        var assembly = Assembly.GetExecutingAssembly().GetName();
        GlobalData.AppVersion = assembly.Version!.ToString();
        GlobalData.AppPath = Path.GetDirectoryName(AppContext.BaseDirectory)!;
        GlobalData.Services = EmulatorServices.Build();
        Analyzers.AnalyzerRegistration.RegisterAll();

        // Ctrl+C finishes the symbol in progress (it is saved) and then stops; a second one ends at once
        using CancellationTokenSource cancel = new();
        Console.CancelKeyPress += (_, e) =>
        {
            if (cancel.IsCancellationRequested)
                return;
            e.Cancel = true;
            cancel.Cancel();
            WriteLine("Stopping after the symbol in progress (Ctrl+C again to stop at once)...");
        };

        // Lines that matter go on their own line; the rest of the fetch log stays in the log file
        GlobalData.LogToLogTabEvent += text =>
        {
            if (text.Contains("FAILED") || text.Contains("ERROR"))
                WriteLine("    " + text);
            CountProgress(text);
        };

        try
        {
            return await RunAsync(exchangeName, Path.GetFullPath(candleFolder), fromDate, scannerFolder, backfillDate, cancel.Token);
        }
        catch (Exception ex)
        {
            WriteLine($"FAILED: {ex.Message}");
            GlobalData.AddErrorToLogTab($"CandleSync: FAILED - {ex}");
            return 1;
        }
        finally
        {
            DataFolderLock.Release();
        }
    }


    private static async Task<int> RunAsync(string exchangeName, string candleFolder, DateTime fromDate, string? scannerFolder,
        DateTime? backfillDate, CancellationToken cancellationToken)
    {
        Stopwatch watch = Stopwatch.StartNew();
        _exchangeLabel = exchangeName.Replace(' ', '.') + " ";
        WriteLine($"CryptoScanBot.CandleSync {GlobalData.AppVersion} - {exchangeName}, candles in {candleFolder}, from {fromDate:yyyy-MM-dd}" +
            (string.IsNullOrEmpty(scannerFolder) ? ", no scanner" : $", scanner {scannerFolder}") +
            (backfillDate.HasValue ? $", backfill from {backfillDate:yyyy-MM-dd}" : ""));

        // A work folder of its own for the symbol list and the settings: never an emulator's or a
        // scanner's data folder, those are in use by their own program. Claimed, so two syncs of the
        // same exchange cannot run at the same time.
        string workFolder = Path.Combine(WorkRoot(candleFolder), "CandleSync", exchangeName);
        Directory.CreateDirectory(workFolder);
        if (!DataFolderLock.TryAcquire(workFolder))
        {
            WriteLine($"SKIPPED: a sync of {exchangeName} is already running ({DataFolderLock.HolderDescription})");
            return 1;
        }

        // The scanner's settings (quotes, products) decide which symbols are brought along. Copied on
        // every run, so a product or quote switched on or off in the scanner counts the next day.
        string? scannerCandleDb = null;
        if (!string.IsNullOrEmpty(scannerFolder))
        {
            string settings = Path.Combine(scannerFolder, "CryptoScanBot-settings.json");
            string workSettings = Path.Combine(workFolder, "CryptoScanBot-settings.json");
            if (File.Exists(settings))
                File.Copy(settings, workSettings, true);
            scannerCandleDb = Path.Combine(scannerFolder, exchangeName + ".db");
            if (!File.Exists(scannerCandleDb))
            {
                WriteLine($"No candle database of the scanner at {scannerCandleDb}, everything comes from the exchange");
                scannerCandleDb = null;
            }
        }

        // The same order as the emulator's App.OnSetupClosed
        GlobalData.AppDataFolder = workFolder;
        GlobalData.CandleDataFolder = candleFolder;
        ScannerLog.InitializeLogging(true);
        GlobalData.AddTextToLogTab($"CandleSync: {exchangeName}, candles {candleFolder}, from {fromDate:yyyy-MM-dd}, scanner {scannerFolder}");

        Status($"starting {exchangeName}...");
        await EmulatorBootstrap.InitializeAsync(exchangeName);
        if (GlobalData.ActiveExchange?.Name != exchangeName)
        {
            WriteLine($"FAILED: exchange \"{exchangeName}\" is not known (or switched off)");
            return 1;
        }

        // The quotes of the scanner. They left its settings file on 31-10-2026 for its database (table
        // Quote, per exchange), so the copy of the file above no longer brings them along. A scanner
        // from before that date has no Quote table yet, and then the copied file still holds them.
        if (!string.IsNullOrEmpty(scannerFolder))
        {
            try
            {
                SortedList<string, CryptoQuoteData>? scannerQuotes = ExchangeSettingsStore.LoadQuotesOfDataFolder(scannerFolder, exchangeName);
                if (scannerQuotes != null && scannerQuotes.Count > 0)
                {
                    GlobalData.Settings.QuoteCoins = scannerQuotes;
                    foreach (CryptoSymbol symbol in GlobalData.ActiveExchange!.SymbolListName.Values)
                        symbol.QuoteData = GlobalData.AddQuoteData(symbol.Quote);
                    ThreadLoadData.IndexQuoteDataSymbols(GlobalData.ActiveExchange!);
                    WriteLine($"Quotes of the scanner: {string.Join(", ", scannerQuotes.Values.Where(q => q.FetchCandles).Select(q => q.Name))}");
                }
            }
            catch (Exception ex)
            {
                WriteLine($"The quotes of the scanner could not be read ({ex.Message}), the copied settings are used");
            }

            // The products went the same way (table Product)
            try
            {
                SortedList<string, CryptoProductData>? scannerProducts = ExchangeSettingsStore.LoadProductsOfDataFolder(scannerFolder, exchangeName);
                if (scannerProducts != null && scannerProducts.Count > 0)
                {
                    GlobalData.Settings.Products = scannerProducts;
                    WriteLine($"Products of the scanner switched off: {string.Join(", ", scannerProducts.Values.Where(p => !p.Active).Select(p => p.Name).DefaultIfEmpty("none"))}");
                }
            }
            catch (Exception ex)
            {
                WriteLine($"The products of the scanner could not be read ({ex.Message}), the copied settings are used");
            }
        }

        // Without a scanner there are no settings to copy, and in the fresh ones no quote fetches
        // candles, so not a single symbol would pass. The scanner switches the exchange's default quote
        // on at its start (ScannerSession); the emulator's bootstrap does not, so it is done here. Not
        // on "the quote is unknown" as the scanner tests: loading the symbols already adds every quote
        // of the exchange, switched off. Only when no quote at all fetches candles, so settings copied
        // from a scanner are left as they are.
        string? defaultQuote = ExchangeBase.ExchangeOptions.DefaultQuote;
        if (!string.IsNullOrEmpty(defaultQuote) && !GlobalData.Settings.QuoteCoins.Values.Any(quote => quote.FetchCandles))
        {
            CryptoQuoteData defaultQuoteData = GlobalData.AddQuoteData(defaultQuote);
            defaultQuoteData.FetchCandles = true;
            defaultQuoteData.MinimalVolume = ExchangeBase.ExchangeOptions.MinimalVolume;
            WriteLine($"No quote in the settings: the exchange's default quote {defaultQuote} is used");
        }

        await EmulatorCandleSync.FetchSymbolsAsync(Status);

        // Which symbols: what the emulator database holds 1m of, and of the others of the exchange the
        // ones whose daily volume reached the minimum on at least one day of the period
        List<string> unknownInstruments = [];
        List<CryptoSymbol> symbols = CollectSymbols(out List<CryptoSymbol> candidates, out int unknown, unknownInstruments);

        // --symbols narrows it down (for a trial on a few coins), before the volume check asks the
        // exchange anything
        if (Options.TryGetValue("symbols", out string? only))
        {
            HashSet<string> wanted = new(only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
            symbols = symbols.Where(s => wanted.Contains(s.Name)).ToList();
            candidates = candidates.Where(s => wanted.Contains(s.Name)).ToList();
        }
        int present = symbols.Count;

        // --backfill: only the older history of the symbols the database already holds, nothing else
        if (backfillDate.HasValue)
            return await BackfillAsync(exchangeName, symbols, fromDate, backfillDate.Value, watch, cancellationToken);

        // --early-history only: the stretch between --from and a late first 1m candle, of every symbol the
        // database already holds and without the limit of the regular sync
        if (Options.ContainsKey("early-history"))
        {
            using var earlyDb = new CandleDatabase(GlobalData.ActiveExchange!);
            earlyDb.Open();
            EarlyHistory.Status = Status;
            string? earlyResult = await EarlyHistory.RunAsync(earlyDb.Connection, symbols, fromDate, int.MaxValue, cancellationToken);
            WriteLine(earlyResult ?? $"Early history: nothing to do, all {symbols.Count} symbol(s) were looked at before");
            return 0;
        }

        // --day-check only: every day of every symbol laid next to the daily candles of the exchange (DayCheck),
        // from the first day on and without a sync; the verdict goes to Report\usable
        if (Options.ContainsKey("day-check"))
        {
            using var dayDb = new CandleDatabase(GlobalData.ActiveExchange!);
            dayDb.Open();
            await DayCheckAsync(dayDb.Connection, symbols, null, candleFolder, fromDate, DateTime.UtcNow, !Options.ContainsKey("symbols"),
                !Options["day-check"].Equals("new", StringComparison.OrdinalIgnoreCase), cancellationToken);
            return 0;
        }

        // --known-only yes: no new symbols (the trial of candle-sync-trial.py, on a few coins)
        if (Options.ContainsKey("known-only"))
            candidates.Clear();

        List<CryptoSymbol> added = await SelectByDailyVolumeAsync(candidates, fromDate, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            WriteLine($"{exchangeName} stopped during the volume check");
            return 0;
        }
        symbols.AddRange(added);
        WriteLine($"{symbols.Count} symbol(s) to bring up to date: {present} already in the emulator database, " +
            $"{added.Count} of {candidates.Count} others reached {MinimalDailyVolume:N0} on at least one day since {fromDate:yyyy-MM-dd}" +
            (unknown > 0 ? $" ({unknown} in the database are left out: delisted, or a product or quote that is switched off)" : ""));
        if (symbols.Count == 0)
        {
            WriteLine("Nothing to do: no symbol in the emulator database and none reached the minimum volume");
            return 0;
        }

        Dictionary<string, long> firstCopied = scannerCandleDb != null
            ? CopyFromScanner(scannerCandleDb, symbols, fromDate)
            : [];

        // A connection of its own to measure, per symbol, what really came in (see CountProgress),
        // and to keep CandleSyncState (since 31-12-2026 only the latter, and for the checks: the save counts)
        using var countDb = new CandleDatabase(GlobalData.ActiveExchange!);
        countDb.Open();

        // Since 12-12-2026: an exchange that revises its candles afterwards (Coinbase) gets its last days
        // asked again, before ReadSyncState below, so the DeriveFrom it sets is derived in this same run
        if (RevisedCandles.DaysFor(exchangeName) > 0 && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                RevisedCandles.Status = Status;
                string? revised = await RevisedCandles.RunAsync(exchangeName, countDb.Connection, symbols, DateTime.UtcNow, cancellationToken);
                if (revised != null)
                    WriteLine(revised);
            }
            catch (Exception ex)
            {
                WriteLine($"Revised candles FAILED: {ex.Message}");
            }
        }

        // Where the derivation of the higher intervals starts, per symbol. Until 25-10-2026 every
        // LastCandleSynchronized was cleared here, so that 1m arriving later in older history (Altrady's
        // fill, a scanner copy) would be turned into higher intervals as well - and every run read the
        // whole year from disk and derived it again, ~12 s per symbol. The stored pointers cannot be
        // used instead: for a symbol listed after the start of the window they stay at that start for
        // good, because the walk forward stops at the first candle that does not exist.
        //
        // CandleSyncState says how far the previous run derived (DerivedUpTo) and from where
        // altrady_candles.py added 1m since (DeriveFrom). The earliest of those two and the first
        // minute copied from the scanner, back to the start of its week (the largest interval needs
        // its whole week of 1m), is where this run starts. No row: everything from the start date.
        DateTime fetchUntil = DateTime.UtcNow;
        Dictionary<string, (long? DerivedUpTo, long? DeriveFrom)> state = ReadSyncState(countDb.Connection);
        CryptoInterval largest = GlobalData.IntervalList[^1];
        int fromScratch = 0;
        foreach (CryptoSymbol symbol in symbols)
        {
            CandleTime? deriveFrom = null;
            if (state.TryGetValue(symbol.ExchangeName, out var row) && row.DerivedUpTo.HasValue)
            {
                long minutes = row.DerivedUpTo.Value;
                if (row.DeriveFrom.HasValue && row.DeriveFrom.Value < minutes)
                    minutes = row.DeriveFrom.Value;
                if (firstCopied.TryGetValue(symbol.ExchangeName, out long copied) && copied < minutes)
                    minutes = copied;
                deriveFrom = IntervalTools.StartOfIntervalCandle(new CandleTime((uint)minutes), largest.Duration);
            }
            else
                fromScratch++;

            foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
                symbolInterval.LastCandleSynchronized = deriveFrom;
        }
        if (fromScratch > 0)
            WriteLine($"{fromScratch} symbol(s) without an earlier sync: derived from {fromDate:yyyy-MM-dd} on, once");

        // The check of what the database holds after the sync, per symbol right after it is saved
        // (SyncCheck), written for the HTML report of the day (SyncReport)
        ExchangeCheck check = new()
        {
            Exchange = exchangeName,
            StartedUtc = DateTime.UtcNow - watch.Elapsed,
            RunStartedLocal = Program.RunStartedLocal,
            FromUtc = fromDate,
            UntilUtc = fetchUntil,
            Total = symbols.Count,
            HasFundingHistory = GlobalData.ActiveExchange!.GetApiInstance().Funding != null,
        };

        CandleFetchResult result = await EmulatorCandleSync.FetchCandlesForSymbolsAsync(
            symbols.Select(s => s.Name).ToList(), fromDate, fetchUntil, true, Status, cancellationToken,
            oneMinuteOnly: true, candlesAdded: added => _symbolAdded = added, symbolSaved: symbol =>
            {
                WriteSyncState(countDb.Connection, symbol, fetchUntil);
                check.Symbols.Add(SyncCheck.Check(countDb.Connection, symbol, fromDate, fetchUntil, check.HasFundingHistory));
            });
        // The repair round: the symbols the check found holes in go through the same fetch once more
        if (result.Error == null && !result.Cancelled)
            await RepairAsync(check, countDb.Connection, fromDate, fetchUntil, cancellationToken);
        // The stretch between --from and a late first 1m candle (since 01-01-2027)
        if (result.Error == null && !result.Cancelled && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                EarlyHistory.Status = Status;
                string? early = await EarlyHistory.RunAsync(countDb.Connection, symbols, fromDate, EarlyHistory.NightlyLimit, cancellationToken);
                if (early != null)
                {
                    WriteLine(early);
                    // Measured again where the start changed, or where it is known now that it is late
                    foreach (SymbolCheck old in check.Symbols.Where(s => s.Error == null && s.First1m > fromDate.AddDays(1)).ToList())
                    {
                        if (!GlobalData.ActiveExchange!.SymbolListName.TryGetValue(old.Name, out CryptoSymbol? symbol))
                            continue;
                        SymbolCheck again = SyncCheck.Check(countDb.Connection, symbol, fromDate, fetchUntil, check.HasFundingHistory);
                        if (again.First1m == old.First1m && again.TradedSince == old.TradedSince && again.InsteadOf1mFrom == old.InsteadOf1mFrom)
                            continue;
                        again.RepairFrom = old.RepairFrom;
                        again.MissingBeforeRepair = old.MissingBeforeRepair;
                        check.Symbols[check.Symbols.IndexOf(old)] = again;
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine($"Early history FAILED: {ex.Message}");
            }
        }
        // The content check: a sample of the stored candles laid next to the exchange (since 02-12-2026)
        if (result.Error == null && !result.Cancelled && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                ContentCheck.Status = Status;
                check.Content = await ContentCheck.RunAsync(countDb.Connection, check, fromDate, fetchUntil, cancellationToken);
                WriteLine($"Content check: {check.Content.Compared:N0} candle(s) of {check.Content.Symbols} symbol(s) compared with the exchange, " +
                    $"{check.Content.Missing + check.Content.FlatButTraded + check.Content.Different:N0} wrong and corrected, " +
                    $"1h {check.Content.HourDifferent} of {check.Content.HourChecked} different, {check.Content.FlatRemoved:N0} flat minute(s) removed");
            }
            catch (Exception ex)
            {
                WriteLine($"The content check failed: {ex.Message}");
            }
        }
        // Every new day next to the daily candle of the exchange, and with it whether a run is possible (since 01-01-2027)
        if (result.Error == null && !result.Cancelled && !cancellationToken.IsCancellationRequested)
            check.DayCheck = await DayCheckAsync(countDb.Connection, symbols, check, candleFolder, fromDate, fetchUntil,
                !Options.ContainsKey("symbols"), false, cancellationToken);
        // What the two checks corrected in the 1m, also in the higher intervals (since 02-01-2027, until then the next run)
        if (result.Error == null && !result.Cancelled && !cancellationToken.IsCancellationRequested)
            await DeriveCorrectedAsync(check, countDb.Connection, symbols, fromDate, fetchUntil, cancellationToken);
        string elapsed = watch.Elapsed.ToString(@"hh\:mm\:ss");

        check.Done = result.Done;
        check.Cancelled = result.Cancelled;
        check.Error = result.Error;
        check.FinishedUtc = DateTime.UtcNow;
        try
        {
            check.LeftOut = SyncCheck.LeftOut(countDb.Connection, unknownInstruments);
            check.Save(WorkRoot(candleFolder));
        }
        catch (Exception ex)
        {
            WriteLine($"The check could not be saved: {ex.Message}");
        }

        if (result.Error != null)
        {
            WriteLine($"FAILED after {elapsed}: {result.Error}");
            return 1;
        }
        WriteLine($"{exchangeName} {(result.Cancelled ? "stopped" : "done")}: {result.Done}/{result.Total} symbol(s) up to now in {elapsed}");

        // Once a month the candle file is rewritten in key order (see CandleDatabase.VacuumIfDue). Until
        // 27-12-2026 this ran right here and candle-sync-all.cmd waited for it before starting the next
        // exchange (Binance Spot, 15 GB: 8 minutes on 01-11-2026; nine of them one after the other took
        // 4h11 on 10-12-2026, see VacuumSchedule). A VACUUM only touches this exchange's own file, so it
        // gains nothing from blocking the next exchange's fetch - when one is due it is handed off to a
        // detached process of its own (StartDetachedVacuum) instead, and this process returns at once.
        // The vacuum needs the file to itself, so the counting connection goes first, and so does giving
        // up the claim on the work folder: the detached process takes that same claim.
        if (!result.Cancelled)
        {
            countDb.Close();
            if (CandleDatabase.IsDue(GlobalData.ActiveExchange!, VacuumSchedule.MinimalAge(exchangeName, DateTime.Now)))
            {
                DataFolderLock.Release();
                StartDetachedVacuum(exchangeName, candleFolder);
            }
        }
        return 0;
    }


    /// <summary>
    /// The symbols of which the content check or the day check corrected 1m candles go through the fetch once more, from
    /// the week of the first corrected minute on, so their higher intervals are made of the corrected minutes. Until
    /// 02-01-2027 that waited for the next run, while the report already called the exchange usable.
    /// </summary>
    private static async Task DeriveCorrectedAsync(ExchangeCheck check, SqliteConnection connection, List<CryptoSymbol> symbols, DateTime fromDate,
        DateTime fetchUntil, CancellationToken cancellationToken)
    {
        Dictionary<string, (long? DerivedUpTo, long? DeriveFrom)> state = ReadSyncState(connection);
        List<string> names = [];
        foreach (CryptoSymbol symbol in symbols)
        {
            if (!state.TryGetValue(symbol.ExchangeName, out var row) || !row.DeriveFrom.HasValue)
                continue;
            CandleTime from = IntervalTools.StartOfIntervalCandle(new CandleTime((uint)row.DeriveFrom.Value), GlobalData.IntervalList[^1].Duration);
            foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
                symbolInterval.LastCandleSynchronized = from;
            names.Add(symbol.Name);
        }
        if (names.Count == 0)
            return;

        CandleFetchResult derived = await EmulatorCandleSync.FetchCandlesForSymbolsAsync(
            names, fromDate, fetchUntil, true, Status, cancellationToken,
            oneMinuteOnly: true, candlesAdded: added => _symbolAdded = added, symbolSaved: symbol =>
            {
                WriteSyncState(connection, symbol, fetchUntil);
                SymbolCheck again = SyncCheck.Check(connection, symbol, fromDate, fetchUntil, check.HasFundingHistory);
                int index = check.Symbols.FindIndex(s => s.Name == symbol.Name);
                if (index < 0)
                {
                    check.Symbols.Add(again);
                    return;
                }
                // Only what was measured again changes, what the repair round did stays as it was
                SymbolCheck old = check.Symbols[index];
                old.First1m = again.First1m;
                old.Last1m = again.Last1m;
                old.Filled1m = again.Filled1m;
                old.LagMinutes = again.LagMinutes;
                old.Intervals = again.Intervals;
                old.Error = again.Error;
            });
        check.DerivedAgain = derived.Done;
        check.NotDerived = names.Count - derived.Done;
        WriteLine($"Corrected candles: the higher intervals of {derived.Done}/{names.Count} symbol(s) derived again" + (derived.Error != null ? $", FAILED: {derived.Error}" : ""));
    }


    /// <summary>
    /// The day check (<see cref="DayCheck"/>) with its line on the console; <paramref name="keep"/> also writes the
    /// verdict as the newest one of this exchange, which is not wanted for a few symbols only.
    /// </summary>
    private static async Task<DayCheckResult?> DayCheckAsync(SqliteConnection connection, List<CryptoSymbol> symbols, ExchangeCheck? check,
        string candleFolder, DateTime fromDate, DateTime untilUtc, bool keep, bool full, CancellationToken cancellationToken)
    {
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            DayCheck.Status = Status;
            DayCheckResult days = await DayCheck.RunAsync(connection, symbols, check, fromDate, untilUtc, full, cancellationToken);
            if (keep)
                days.Save(WorkRoot(candleFolder));
            UsableResult best = days.OneMinute.Usable || !days.FiveMinutes.Usable ? days.OneMinute : days.FiveMinutes;
            WriteLine($"Day check: {days.Days:N0} day(s) of {days.Symbols} symbol(s) next to the daily candles of the exchange in {watch.Elapsed:hh\\:mm\\:ss}, " +
                $"{days.ProblemSymbols} symbol(s) with a wrong day, {days.NewProblems} of them new" +
                (days.AskedAgain > 0 ? $", {days.AskedAgain} day(s) asked again and {days.Corrected:N0} candle(s) replaced" : "") +
                (days.NotAnswered.Count > 0 ? $", {days.NotAnswered.Count} not answered" : ""));
            if (days.RoundedAsked + days.RoundedOpen + days.RoundedTooOld > 0)
                WriteLine($"Prices that lost decimals: {days.RoundedAsked} day(s) asked again and {days.Rounded:N0} candle(s) replaced, {days.RoundedOpen} day(s) left for the next run(s), " +
                    $"{days.RoundedTooOld} too old to ask");
            if (days.HigherDays > 0)
                WriteLine($"Higher intervals that were not made of their own 1m: {days.HigherDays} day(s) of {days.HigherSymbols} symbol(s), derived again");
            WriteLine(days.Usable
                ? $"Usable for a run: YES, base interval {(best == days.OneMinute ? "1m" : "5m")} from {best.From:yyyy-MM-dd}" +
                    (best.Without.Count > 0 ? $", without {best.Without.Count} symbol(s): {string.Join(", ", best.Without.Take(20))}" : "")
                : $"Usable for a run: NO (1m right from {days.OneMinute.From?.ToString("yyyy-MM-dd") ?? "-"}, 5m from {days.FiveMinutes.From?.ToString("yyyy-MM-dd") ?? "-"})");
            return days;
        }
        catch (Exception ex)
        {
            WriteLine($"The day check failed: {ex.Message}");
            return null;
        }
    }


    /// <summary>
    /// Starts a new CryptoScanBot.CandleSync process with --vacuum-only for <paramref name="exchangeName"/>
    /// and does not wait for it: candle-sync-all.cmd's call to this process returns right after this, so
    /// the next exchange starts while the VACUUM still runs in its own process. The caller must already
    /// have released its DataFolderLock on this exchange's work folder, since the detached process claims
    /// that same one (and quietly steps aside, like the VACUUM itself does, if it somehow cannot).
    /// </summary>
    private static void StartDetachedVacuum(string exchangeName, string candleFolder)
    {
        try
        {
            ProcessStartInfo info = new()
            {
                FileName = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "CryptoScanBot.CandleSync.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("--vacuum-only");
            info.ArgumentList.Add(exchangeName);
            info.ArgumentList.Add("--candles");
            info.ArgumentList.Add(candleFolder);
            info.ArgumentList.Add("--work");
            info.ArgumentList.Add(WorkRoot(candleFolder));
            using Process? process = Process.Start(info);
            WriteLine(process != null
                ? $"Vacuum of {exchangeName}.db: due, handed off to its own process (pid {process.Id}) so the next exchange does not wait for it"
                : $"Vacuum of {exchangeName}.db: due, but could not be started as its own process");
        }
        catch (Exception ex)
        {
            WriteLine($"Vacuum of {exchangeName}.db: due, but could not be started as its own process ({ex.Message})");
        }
    }


    /// <summary>
    /// Only the VACUUM of one exchange's candle file (--vacuum-only), nothing else: what
    /// <see cref="StartDetachedVacuum"/> starts once the regular sync found one due and released its
    /// claim on the work folder, so this can take it. Still goes through <see cref="CandleDatabase.VacuumIfDue"/>
    /// rather than an unconditional VACUUM, in case it is somehow asked twice or started late.
    /// </summary>
    private static async Task<int> VacuumOnlyAsync(string exchangeName, string candleFolder)
    {
        string workFolder = Path.Combine(WorkRoot(candleFolder), "CandleSync", exchangeName);
        Directory.CreateDirectory(workFolder);
        if (!DataFolderLock.TryAcquire(workFolder))
        {
            Console.WriteLine($"Vacuum of {exchangeName}.db: skipped, the work folder is in use by {DataFolderLock.HolderDescription}");
            return 1;
        }

        ApplicationParams.Options = new ApplicationParams();
        ExchangeProvider.Register();
        GlobalData.IsEmulatorMode = true;
        GlobalData.Clock = new EmulatorClock { UtcNow = DateTime.UtcNow };
        var assembly = Assembly.GetExecutingAssembly().GetName();
        GlobalData.AppVersion = assembly.Version!.ToString();
        GlobalData.AppPath = Path.GetDirectoryName(AppContext.BaseDirectory)!;
        GlobalData.AppDataFolder = workFolder;
        GlobalData.CandleDataFolder = candleFolder;
        GlobalData.Services = EmulatorServices.Build();
        Analyzers.AnalyzerRegistration.RegisterAll();
        ScannerLog.InitializeLogging(true);

        await EmulatorBootstrap.InitializeAsync(exchangeName);
        if (GlobalData.ActiveExchange?.Name != exchangeName)
        {
            Console.WriteLine($"Vacuum of {exchangeName}.db: FAILED - exchange \"{exchangeName}\" is not known (or switched off)");
            return 1;
        }

        string? line = CandleDatabase.VacuumIfDue(GlobalData.ActiveExchange!, VacuumSchedule.MinimalAge(exchangeName, DateTime.Now), size =>
            Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} Vacuum of {exchangeName}.db ({size / 1048576:N0} MB): once a month the whole file is rewritten, this can take minutes"));
        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line ?? $"Vacuum of {exchangeName}.db: no longer due"}");
        return 0;
    }


    /// <summary>
    /// The symbols the emulator candle database holds 1m of, as the exchange knows them now, and in
    /// <paramref name="candidates"/> the other symbols the settings allow. The database is keyed on the
    /// exchange instrument (Symbol.ExchangeName), so that is what is matched; a symbol the exchange no
    /// longer lists is counted in <paramref name="unknown"/>. The barometer symbols are left out without
    /// being counted: they are in the database, but the emulator measures their candles itself.
    /// <para>
    /// Until 25-10-2026 the Symbol table of the scanner's candle database was read here as well. That
    /// table holds nearly every market the exchange lists (Bybit Perpetual 815, of which the scanner had
    /// 1m of 135), so a new emulator database would have been filled with all of them, and without a
    /// scanner it stayed empty. The Symbol table of the emulator database is no measure either: it
    /// holds every symbol the emulator ever registered (Binance Perpetual 922, with 1m of 534).
    /// </para>
    /// </summary>
    private static List<CryptoSymbol> CollectSymbols(out List<CryptoSymbol> candidates, out int unknown, List<string> unknownInstruments)
    {
        HashSet<string> instruments = [];
        using (var candleDb = new CandleDatabase(GlobalData.ActiveExchange!))
        {
            candleDb.Open();
            ReadInstruments(candleDb.Connection, instruments);
        }

        // Only what the settings let the scanner work with: an active product (HyperLiquid's PERP,
        // not its switched off deployers) and a quote with FetchCandles on. The scanner's database
        // still holds candles of markets that were switched off later; those are not brought along.
        Dictionary<string, CryptoSymbol> byInstrument = [];
        HashSet<string> barometers = [];
        foreach (CryptoSymbol symbol in GlobalData.ActiveExchange!.SymbolListName.Values)
        {
            if (string.IsNullOrEmpty(symbol.ExchangeName))
                continue;
            // $BMP, $BMX and $BMS are no instruments of the exchange: the emulator measures their
            // candles itself (BarometerReplay). Until 25-10-2026 they were fetched like a coin, which
            // failed with "Symbol not found", after which the derivation of the higher intervals
            // overwrote the stored barometer series at every whole 30m, 1h, 4h and 1d.
            if (symbol.IsBarometerSymbol())
            {
                barometers.Add(symbol.ExchangeName);
                continue;
            }
            if (symbol.Status != 1)
                continue;
            if (!GlobalData.IsProductActive(symbol.Product))
                continue;
            if (!GlobalData.Settings.QuoteCoins.TryGetValue(symbol.Quote, out var quoteData) || !quoteData.FetchCandles)
                continue;
            byInstrument.TryAdd(symbol.ExchangeName, symbol);
        }

        List<CryptoSymbol> result = [];
        unknown = 0;
        foreach (string instrument in instruments.Order())
        {
            if (byInstrument.TryGetValue(instrument, out CryptoSymbol? symbol))
                result.Add(symbol);
            else if (!barometers.Contains(instrument))
            {
                unknown++;
                unknownInstruments.Add(instrument);
            }
        }
        candidates = byInstrument.Where(pair => !instruments.Contains(pair.Key)).OrderBy(pair => pair.Key).Select(pair => pair.Value).ToList();
        return result;
    }


    /// <summary>
    /// The symbols of <paramref name="candidates"/> that traded at least <see cref="MinimalDailyVolume"/>
    /// on one day from <paramref name="fromDate"/> up to now. Today's ticker counts first (no request);
    /// otherwise the daily candles of the period are asked, one or two requests per symbol, and the
    /// highest daily volume decides. Those candles are only looked at: they are dropped again, the sync
    /// derives 1d from 1m like every other interval.
    /// <para>
    /// The daily candle carries the quote volume, the same unit as the ticker (see EmulatorVolume),
    /// and the same value the emulator compares with MinimalVolume per replayed day. A symbol that
    /// never reached the minimum on any day could never take part in a run with that minimum either.
    /// Symbols the exchange has delisted are not in its list and cannot be found this way.
    /// </para>
    /// </summary>
    private static async Task<List<CryptoSymbol>> SelectByDailyVolumeAsync(List<CryptoSymbol> candidates, DateTime fromDate,
        CancellationToken cancellationToken)
    {
        List<CryptoSymbol> result = [];
        if (candidates.Count == 0)
            return result;

        CryptoInterval interval1d = GlobalData.IntervalListPeriod[Core.Enums.CryptoIntervalPeriod.interval1d];
        bool dailySupported = GlobalData.ActiveExchange!.IsIntervalSupported(interval1d.IntervalPeriod);
        CandleTime from = IntervalTools.StartOfIntervalCandle(CandleTime.AlignFromDateTime(fromDate, interval1d.Duration), interval1d.Duration);
        // Only whole days; today is covered by the ticker
        CandleTime until = IntervalTools.StartOfIntervalCandle(CandleTime.AlignFromDateTime(DateTime.UtcNow, interval1d.Duration), interval1d.Duration);
        if (!dailySupported)
            WriteLine($"{GlobalData.ActiveExchange!.Name} serves no daily candles: the new symbols are chosen on today's ticker volume only");

        int number = 0;
        int byTicker = 0;
        foreach (CryptoSymbol symbol in candidates)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            number++;

            if ((decimal)symbol.Volume >= MinimalDailyVolume)
            {
                byTicker++;
                result.Add(symbol);
                continue;
            }
            if (!dailySupported)
                continue;

            Status($"Checking the daily volume of {symbol.Name} ({number}/{candidates.Count}), {result.Count} reached {MinimalDailyVolume:N0} so far…");
            try
            {
                await symbol.Exchange.GetApiInstance().Candle.FetchFrom(symbol, interval1d, from, until);
                decimal highest = 0;
                foreach (CryptoCandle candle in symbol.GetSymbolInterval(interval1d.IntervalPeriod).CandleList.Values)
                {
                    if (candle.OpenTime >= from && candle.Volume > highest)
                        highest = candle.Volume;
                }
                if (highest >= MinimalDailyVolume)
                    result.Add(symbol);
                GlobalData.AddTextToLogTab($"CandleSync: volume check {symbol.Name} highest daily volume {highest:N0}" +
                    (highest >= MinimalDailyVolume ? " - taken" : ""));
            }
            catch (Exception ex)
            {
                GlobalData.AddTextToLogTab($"CandleSync: volume check {symbol.Name} FAILED ({ex.Message})");
            }
            finally
            {
                symbol.ClearCandles();
            }
        }
        GlobalData.AddTextToLogTab($"CandleSync: volume check {number}/{candidates.Count} symbol(s), {result.Count} taken, {byTicker} of them on the ticker");
        return result;
    }


    /// <summary>
    /// At most this many symbols per exchange go through the repair round in one run; the rest the next run.
    /// Since 01-12-2026 a symbol beyond this limit still goes through when all its 1m holes lie inside a
    /// period the exchange already answered: those are filled flat without a request, so they cost no limit.
    /// Since 02-12-2026 that route is gone (see GapRecheck): every symbol with holes in its 1m series has them
    /// walked page by page as long as the request budget lasts; one beyond this limit then does not join the
    /// fetch of this run, but gets DeriveFrom, so the next run derives its higher intervals from there.
    /// Since 04-12-2026 a symbol beyond this limit whose 1m holes are all closed by that walk joins the fetch
    /// of this run after all; only one with a hole still open waits for the next run.
    /// </summary>
    private const int RepairLimit = 100;


    /// <summary>
    /// The symbols in which the check (<see cref="SyncCheck"/>) found missing candles are fetched once
    /// more, from the start of the week of their first hole up to the same end as the sync. That is the
    /// same routine with an earlier start: it reads what the database has, asks the exchange for what is
    /// not there and was never asked before (EmulatorHistoryAsked) and derives every higher interval
    /// again. The check then runs again on the result. A hole in the middle of the series is NOT filled
    /// flat by this: UpdateCandleFetched stops the pointer at the first missing minute and
    /// BulkAddMissingCandles only fills up to that pointer (measured 28-11-2026 on Kraken Perpetual).
    /// That is why the holes inside the 1m series are asked of the exchange once more first, and what
    /// stays empty is filled flat (GapRecheck), before this fetch derives the higher intervals again.
    /// <para>
    /// Two causes this mends, both found on 28-11-2026 on Kraken Perpetual: a history fetch that stopped
    /// on a failed page and was never asked again (EURUSD 18-04 up to 26-10, the regular sync only starts
    /// at the week of its previous derivation), and the first candle of every interval after a listing
    /// that BulkCalculateCandles skipped until that day.
    /// </para>
    /// <para>
    /// Since 01-12-2026 the most missing candles go first instead of the alphabet, and a symbol beyond
    /// <see cref="RepairLimit"/> whose 1m holes all lie inside a period the exchange already answered goes
    /// through as well (no request needed). Until then the first 100 by name were taken every night: those
    /// had new holes again the next night (a minute without a trade on Bitvavo, Coinbase and Kucoin becomes
    /// a hole once a later trade arrives), so the same 100 came back every run and the other 300 to 550
    /// never got their turn (Bitvavo 0GEUR..DBREUR on 30-11 and 0GEUR..DATAIPEUR on 01-12-2026).
    /// </para>
    /// </summary>
    private static async Task RepairAsync(ExchangeCheck check, SqliteConnection connection, DateTime fromDate, DateTime fetchUntil,
        CancellationToken cancellationToken)
    {
        // Until 01-12-2026: .OrderBy(s => s.Name)
        List<SymbolCheck> damaged = check.Symbols.Where(s => s.Error == null && s.Missing > 0)
            .OrderByDescending(s => s.Missing).ThenBy(s => s.Name).ToList();
        if (damaged.Count == 0)
            return;
        //check.RepairPostponed = Math.Max(0, damaged.Count - RepairLimit);
        //damaged = damaged.Take(RepairLimit).ToList();

        CryptoInterval largest = GlobalData.IntervalList[^1];
        List<string> names = [];
        Dictionary<string, (DateTime From, long Missing)> before = [];
        Dictionary<string, GapRecheck.Result> rechecked = [];
        //int recheckBudget = GapRecheck.ReaskLimit;
        int recheckBudget = GapRecheck.RequestLimit;
        // --request-limit: a larger budget for a one-off repair of a whole database (since 02-12-2026)
        if (Options.TryGetValue("request-limit", out string? limitText) && int.TryParse(limitText, out int requestLimit) && requestLimit > 0)
            recheckBudget = requestLimit;
        int recheckLimit = recheckBudget;
        int limited = 0, withoutRequest = 0, postponed = 0, joinedBeyondLimit = 0;
        foreach (SymbolCheck damagedSymbol in damaged)
        {
            if (!GlobalData.ActiveExchange!.SymbolListName.TryGetValue(damagedSymbol.Name, out CryptoSymbol? symbol))
                continue;
            bool hasHoles1m = damagedSymbol.Intervals.Count > 0 && damagedSymbol.Intervals[0].Missing > 0;

            if (limited < RepairLimit)
            {
                limited++;
                // The holes inside the 1m series first: asked of the exchange once more, and what stays
                // empty filled flat, so that the fetch below derives the higher intervals over them
                if (hasHoles1m)
                {
                    Status($"Repair: asking the holes of {symbol.Name} again…");
                    GapRecheck.Result recheck = await GapRecheck.RunAsync(connection, symbol, fromDate, fetchUntil,
                        () => recheckBudget, count => recheckBudget -= count, cancellationToken);
                    if (recheck.Gaps > 0)
                        rechecked[symbol.Name] = recheck;
                    // Should the fetch below not get to this symbol (stopped, failed), the next run still
                    // derives from here; the fetch clears it again once it has (WriteSyncState)
                    if (recheck.FirstWritten.HasValue)
                        MarkDeriveFrom(connection, symbol, recheck.FirstWritten.Value);
                }
            }
            //else
            //{
            //    // Beyond the limit: only the holes inside an answered period, filled flat without a request.
            //    // The symbol joins the fetch only when that left no hole open; otherwise the next run.
            //    if (!hasHoles1m || cancellationToken.IsCancellationRequested)
            //    {
            //        postponed++;
            //        continue;
            //    }
            //    Status($"Repair: filling the answered holes of {symbol.Name} flat…");
            //    GapRecheck.Result recheck = await GapRecheck.RunAsync(connection, symbol, fromDate, fetchUntil,
            //        () => 0, _ => { }, cancellationToken);
            //    if (recheck.Gaps > 0)
            //        rechecked[symbol.Name] = recheck;
            //    // Every hole answered before, and no minute missing outside the holes (the start or the end of
            //    // the series), which the fetch below would have to ask of the exchange
            //    if (recheck.Gaps == 0 || recheck.Answered < recheck.Gaps || recheck.Minutes < damagedSymbol.Intervals[0].Missing)
            //    {
            //        postponed++;
            //        continue;
            //    }
            //    withoutRequest++;
            //}
            //else
            //{
            //    // Beyond the limit (since 02-12-2026): the holes are walked as well while the request budget
            //    // lasts, but the symbol does not join the fetch; what was written gets derived the next run
            //    if (hasHoles1m && !cancellationToken.IsCancellationRequested && recheckBudget > 0)
            //    {
            //        Status($"Repair: asking the holes of {symbol.Name} again…");
            //        GapRecheck.Result recheck = await GapRecheck.RunAsync(connection, symbol, fromDate, fetchUntil,
            //            () => recheckBudget, count => recheckBudget -= count, cancellationToken);
            //        if (recheck.FirstWritten.HasValue)
            //        {
            //            MarkDeriveFrom(connection, symbol, recheck.FirstWritten.Value);
            //            withoutRequest++;
            //        }
            //    }
            //    postponed++;
            //    continue;
            //}
            else
            {
                // Beyond the limit (since 02-12-2026): the holes are walked as well while the request budget
                // lasts. Since 04-12-2026 a symbol whose 1m holes are all closed by that walk joins the fetch
                // of this run: the minutes are known now (a candle or flat), so the higher intervals can be
                // derived at once and the exchange is asked nothing for those holes. Until then every such
                // symbol waited for the next run, while the next sync brought new minutes without a trade:
                // Bitvavo kept about 300 "postponed" symbols every run, none of them with an old hole.
                // Only a symbol with a hole still open (the budget ran out, a window left open, older than
                // the exchange keeps) waits for the next run.
                bool closed = !hasHoles1m;
                if (hasHoles1m && !cancellationToken.IsCancellationRequested && recheckBudget > 0)
                {
                    Status($"Repair: asking the holes of {symbol.Name} again…");
                    GapRecheck.Result recheck = await GapRecheck.RunAsync(connection, symbol, fromDate, fetchUntil,
                        () => recheckBudget, count => recheckBudget -= count, cancellationToken);
                    if (recheck.Gaps > 0)
                        rechecked[symbol.Name] = recheck;
                    if (recheck.FirstWritten.HasValue)
                    {
                        MarkDeriveFrom(connection, symbol, recheck.FirstWritten.Value);
                        withoutRequest++;
                    }
                    closed = recheck.NotAsked == 0 && recheck.BeyondHistory == 0;
                }
                if (!closed || cancellationToken.IsCancellationRequested)
                {
                    postponed++;
                    continue;
                }
                joinedBeyondLimit++;
            }
            DateTime firstGap = damagedSymbol.Intervals.SelectMany(i => i.Gaps).Select(g => g.From)
                .DefaultIfEmpty(damagedSymbol.First1m ?? fromDate).Min();
            CandleTime from = IntervalTools.StartOfIntervalCandle(CandleTime.AlignFromDateTime(firstGap, 1), largest.Duration);
            foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
                symbolInterval.LastCandleSynchronized = from;
            names.Add(symbol.Name);
            before[symbol.Name] = (from.ToDateTime(), damagedSymbol.Missing);
        }

        check.RepairPostponed = postponed;
        WriteLine($"Repair: {names.Count} symbol(s) with missing candles are fetched again from the week of their first hole" +
            //(withoutRequest > 0 ? $", {withoutRequest} of them beyond the limit of {RepairLimit} because their holes needed no request" : "") +
            //(withoutRequest > 0 ? $", {withoutRequest} beyond the limit of {RepairLimit} had their holes asked again and are derived the next run" : "") +
            (joinedBeyondLimit > 0 ? $", {joinedBeyondLimit} of them beyond the limit of {RepairLimit} because all their holes were closed" : "") +
            (check.RepairPostponed > 0 ? $" ({check.RepairPostponed} more the next run)" : ""));
        CandleFetchResult repair = await EmulatorCandleSync.FetchCandlesForSymbolsAsync(
            names, fromDate, fetchUntil, true, Status, cancellationToken,
            oneMinuteOnly: true, candlesAdded: added => _symbolAdded = added, symbolSaved: symbol =>
            {
                WriteSyncState(connection, symbol, fetchUntil);
                SymbolCheck again = SyncCheck.Check(connection, symbol, fromDate, fetchUntil, check.HasFundingHistory);
                (DateTime From, long Missing) old = before[symbol.Name];
                again.RepairFrom = old.From;
                again.MissingBeforeRepair = old.Missing;
                if (rechecked.TryGetValue(symbol.Name, out GapRecheck.Result? recheck))
                {
                    again.RecheckGaps = recheck.Gaps;
                    again.RecheckMinutes = recheck.Minutes;
                    again.RecheckCandlesBack = recheck.CandlesBack;
                    again.RecheckFlatFilled = recheck.FlatFilled;
                    again.RecheckNotAsked = recheck.NotAsked;
                    again.RecheckAnswered = recheck.Answered;
                    again.RecheckRequests = recheck.Requests;
                }
                int index = check.Symbols.FindIndex(s => s.Name == symbol.Name);
                if (index >= 0)
                    check.Symbols[index] = again;
                else
                    check.Symbols.Add(again);
            });

        List<SymbolCheck> repaired = check.Symbols.Where(s => s.RepairFrom.HasValue).ToList();
        WriteLine($"Repair: {repair.Done}/{repair.Total} symbol(s) fetched again, {repaired.Count(s => s.Missing == 0)} complete now, " +
            $"{repaired.Count(s => s.Missing > 0)} still missing candles ({repaired.Sum(s => s.MissingBeforeRepair ?? 0):N0} -> {repaired.Sum(s => s.Missing):N0})" +
            (repair.Error != null ? $", FAILED: {repair.Error}" : ""));
        if (rechecked.Count > 0)
            WriteLine($"Repair: holes inside the 1m series of {rechecked.Count} symbol(s) asked again in {rechecked.Values.Sum(r => r.Requests):N0} request(s) " +
                $"({recheckLimit - recheckBudget:N0} of {recheckLimit:N0} for the exchange); {rechecked.Values.Sum(r => r.Gaps):N0} hole(s) of " +
                $"{rechecked.Values.Sum(r => r.Minutes):N0} minute(s), {rechecked.Values.Sum(r => r.CandlesBack):N0} candle(s) came back, " +
                $"{rechecked.Values.Sum(r => r.FlatFilled):N0} minute(s) stayed empty and were filled flat" +
                (rechecked.Values.Sum(r => r.NotAsked) > 0 ? $", {rechecked.Values.Sum(r => r.NotAsked):N0} hole(s) left for the next run" : ""));
    }


    /// <summary>
    /// The table CandleSync and altrady_candles.py share, per symbol: up to where the higher intervals
    /// were derived (DerivedUpTo, written here) and from where 1m was added since (DeriveFrom, written
    /// by altrady_candles.py and cleared here). Both in minutes, like Candle.OpenTime. No foreign key:
    /// the emulator's own tables never notice this one.
    /// </summary>
    private const string SyncStateTable =
        "CREATE TABLE IF NOT EXISTS CandleSyncState (SymbolId INTEGER PRIMARY KEY, DerivedUpTo INTEGER, DeriveFrom INTEGER)";


    private static Dictionary<string, (long? DerivedUpTo, long? DeriveFrom)> ReadSyncState(SqliteConnection connection)
    {
        using (var create = connection.CreateCommand())
        {
            create.CommandText = SyncStateTable;
            create.ExecuteNonQuery();
        }

        Dictionary<string, (long?, long?)> state = [];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT s.ExchangeName, c.DerivedUpTo, c.DeriveFrom FROM CandleSyncState c " +
            "JOIN Symbol s ON s.SymbolId = c.SymbolId WHERE s.ExchangeName IS NOT NULL";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            state[reader.GetString(0)] = (reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2));
        return state;
    }


    /// <summary>The symbol is derived up to <paramref name="fetchUntil"/>; what altrady_candles.py added is done.</summary>
    private static void WriteSyncState(SqliteConnection connection, CryptoSymbol symbol, DateTime fetchUntil)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO CandleSyncState (SymbolId, DerivedUpTo, DeriveFrom) " +
            "SELECT SymbolId, $Until, NULL FROM Symbol WHERE ExchangeName = $Key " +
            "ON CONFLICT(SymbolId) DO UPDATE SET DerivedUpTo = excluded.DerivedUpTo, DeriveFrom = NULL";
        cmd.Parameters.AddWithValue("$Until", (long)CandleTime.AlignFromDateTime(fetchUntil, 1).Minutes);
        cmd.Parameters.AddWithValue("$Key", symbol.ExchangeName);
        cmd.ExecuteNonQuery();
    }


    /// <summary>
    /// 1m of <paramref name="symbol"/> was written from <paramref name="minutes"/> on outside the fetch (a
    /// repaired hole, a corrected candle), so the next run derives the higher intervals from there. Never
    /// later than a DeriveFrom that is already there.
    /// </summary>
    internal static void MarkDeriveFrom(SqliteConnection connection, CryptoSymbol symbol, long minutes)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO CandleSyncState (SymbolId, DerivedUpTo, DeriveFrom) " +
            "SELECT SymbolId, NULL, $From FROM Symbol WHERE ExchangeName = $Key " +
            "ON CONFLICT(SymbolId) DO UPDATE SET DeriveFrom = MIN(COALESCE(DeriveFrom, excluded.DeriveFrom), excluded.DeriveFrom)";
        cmd.Parameters.AddWithValue("$From", minutes);
        cmd.Parameters.AddWithValue("$Key", symbol.ExchangeName);
        cmd.ExecuteNonQuery();
    }


    private static void ReadInstruments(SqliteConnection connection, HashSet<string> instruments)
    {
        // Only the symbols with at least one 1m candle (the primary key makes the EXISTS a single seek)
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT s.ExchangeName FROM Symbol s WHERE s.ExchangeName IS NOT NULL " +
            "AND EXISTS (SELECT 1 FROM Candle c WHERE c.SymbolId = s.SymbolId AND c.IntervalId = $IntervalId)";
        cmd.Parameters.AddWithValue("$IntervalId", GlobalData.IntervalList[0].Id);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            instruments.Add(reader.GetString(0));
    }


    private static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        return connection;
    }


    /// <summary>
    /// Copies the scanner's 1m candles that lie after the last 1m candle the emulator database has of
    /// a symbol (and not before <paramref name="fromDate"/>). Only that tail: older candles in the
    /// emulator database are never touched, and the higher intervals are derived by the fetch that
    /// follows, from the same 1m. The scanner's candles come from the exchange itself, so they are
    /// stored as they are - the same rows the emulator's own fetch would have written.
    /// Returns per instrument the first minute that was copied, so the derivation starts there.
    /// <para>
    /// Since 02-12-2026 only for an exchange that keeps a limited history (<see cref="Retention"/>: Kraken
    /// Spot, HyperLiquid, Mexc), only the minutes before the oldest one the exchange still serves, and never
    /// a flat row (IsFilled, 0x80 of Ticks). Within that history the exchange itself is the source: the
    /// scanner's rows were never checked, and they carried its own flat fills and late trades into the
    /// emulator database (Bitvavo's last week differed, 02-12-2026). Holes before that point are filled
    /// from the scanner too, where it has real candles; nothing that is there already is overwritten.
    /// </para>
    /// </summary>
    private static Dictionary<string, long> CopyFromScanner(string scannerCandleDb, List<CryptoSymbol> symbols, DateTime fromDate)
    {
        long fromMinutes = CandleTime.AlignFromDateTime(fromDate, 1).Minutes;
        long copiedTotal = 0;
        int copiedSymbols = 0;
        Dictionary<string, long> firstCopied = [];

        using var scanner = OpenReadOnly(scannerCandleDb);
        using var candleDb = new CandleDatabase(GlobalData.ActiveExchange!);
        candleDb.Open();
        SqliteConnection target = candleDb.Connection;

        int number = 0;
        foreach (CryptoSymbol symbol in symbols)
        {
            number++;
            Status($"Copying from the scanner {symbol.Name} ({number}/{symbols.Count})…");

            // The exchange serves everything the scanner has: nothing to copy
            CandleTime? oldest = Retention.Oldest1m(symbol);
            if (!oldest.HasValue || oldest.Value.Minutes <= fromMinutes)
                continue;

            long? scannerId = Scalar(scanner, "SELECT SymbolId FROM Symbol WHERE ExchangeName = $Key", symbol.ExchangeName);
            if (scannerId == null)
                continue;

            // The symbol's row in the emulator database, registered the way CandleDatabase does it
            using (var register = target.CreateCommand())
            {
                register.CommandText = "INSERT OR IGNORE INTO Symbol (ExchangeName, Name) VALUES ($Key, $Name)";
                register.Parameters.AddWithValue("$Key", symbol.ExchangeName);
                register.Parameters.AddWithValue("$Name", symbol.Name);
                register.ExecuteNonQuery();
            }
            long targetId = Scalar(target, "SELECT SymbolId FROM Symbol WHERE ExchangeName = $Key", symbol.ExchangeName)!.Value;

            long? last;
            using (var max = target.CreateCommand())
            {
                max.CommandText = "SELECT MAX(OpenTime) FROM Candle WHERE SymbolId = $Id AND IntervalId = 1";
                max.Parameters.AddWithValue("$Id", targetId);
                object? value = max.ExecuteScalar();
                last = value is long l ? l : null;
            }
            long after = Math.Max(last ?? fromMinutes - 1, fromMinutes - 1);

            using var read = scanner.CreateCommand();
            //read.CommandText = "SELECT OpenTime, Ticks, Open, High, Low, Close, Volume FROM Candle " +
            //    "WHERE SymbolId = $Id AND IntervalId = 1 AND OpenTime > $After ORDER BY OpenTime";
            //read.Parameters.AddWithValue("$After", after);
            read.CommandText = "SELECT OpenTime, Ticks, Open, High, Low, Close, Volume FROM Candle " +
                "WHERE SymbolId = $Id AND IntervalId = 1 AND OpenTime >= $From AND OpenTime < $Oldest AND (Ticks & 128) = 0 ORDER BY OpenTime";
            read.Parameters.AddWithValue("$Id", scannerId.Value);
            read.Parameters.AddWithValue("$From", fromMinutes);
            read.Parameters.AddWithValue("$Oldest", (long)oldest.Value.Minutes);

            using var tx = target.BeginTransaction();
            using var write = target.CreateCommand();
            write.Transaction = tx;
            write.CommandText = "INSERT OR IGNORE INTO Candle (SymbolId, IntervalId, OpenTime, Ticks, Open, High, Low, Close, Volume) " +
                "VALUES ($Id, 1, $T, $Ticks, $O, $H, $L, $C, $V)";
            var pId = write.Parameters.Add("$Id", SqliteType.Integer);
            var pT = write.Parameters.Add("$T", SqliteType.Integer);
            var pTicks = write.Parameters.Add("$Ticks", SqliteType.Integer);
            var pO = write.Parameters.Add("$O", SqliteType.Integer);
            var pH = write.Parameters.Add("$H", SqliteType.Integer);
            var pL = write.Parameters.Add("$L", SqliteType.Integer);
            var pC = write.Parameters.Add("$C", SqliteType.Integer);
            var pV = write.Parameters.Add("$V", SqliteType.Real);
            pId.Value = targetId;

            int copied = 0;
            using (var reader = read.ExecuteReader())
            {
                while (reader.Read())
                {
                    pT.Value = reader.GetInt64(0);
                    pTicks.Value = reader.GetInt64(1);
                    pO.Value = reader.GetInt64(2);
                    pH.Value = reader.GetInt64(3);
                    pL.Value = reader.GetInt64(4);
                    pC.Value = reader.GetInt64(5);
                    pV.Value = reader.GetDouble(6);
                    int inserted = write.ExecuteNonQuery();
                    if (inserted > 0 && !firstCopied.ContainsKey(symbol.ExchangeName))
                        firstCopied[symbol.ExchangeName] = reader.GetInt64(0);
                    copied += inserted;
                }
            }
            tx.Commit();

            if (copied > 0)
            {
                copiedSymbols++;
                copiedTotal += copied;
            }
        }

        WriteLine($"Copied from the scanner: {copiedTotal:N0} candle(s) of 1m for {copiedSymbols} symbol(s)");
        GlobalData.AddTextToLogTab($"CandleSync: copied {copiedTotal} 1m candles of {copiedSymbols} symbols from {scannerCandleDb}");
        return firstCopied;
    }


    private static long? Scalar(SqliteConnection connection, string sql, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$Key", key);
        object? value = cmd.ExecuteScalar();
        return value is long l ? l : null;
    }


    /// <summary>--name value pairs; a name without a value is ignored.</summary>
    private static Dictionary<string, string> ParseArguments(string[] args)
    {
        Dictionary<string, string> options = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].StartsWith("--"))
            {
                options[args[i][2..]] = args[i + 1].Trim().Trim('"');
                i++;
            }
        }
        return options;
    }


    /// <summary>The page cache of a connection to the candle file, see <see cref="CandleDatabase.CacheMegabytes"/></summary>
    private const int CandleCacheMegabytes = 64;

    // Progress of the fetch, kept from the status texts and the log lines of EmulatorCandleSync. The
    // console then looks like altrady_candles.py: a bar that moves, and a line per symbol that stays.
    private static readonly Regex ApiRequest = new(@" fetch from .* received: (\d+)", RegexOptions.Compiled);
    private static readonly Regex ArchiveFile = new(@" archive \S+ \(\d+/\d+\) (\d+) candles", RegexOptions.Compiled);
    private static readonly Regex SymbolInParentheses = new(@"\s*\(\d+/\d+\)", RegexOptions.Compiled);
    private static readonly Regex SymbolDone = new(@"^Fetch candles: (\S+) — done", RegexOptions.Compiled);
    private static int _current;
    private static int _total;
    private static int _requests;
    private static int _symbolRequests;
    private static long _symbolCandles;
    private static Stopwatch? _fetchWatch;
    // How many candles of the symbol were new, from the save itself. Until 31-12-2026 every candle of the
    // symbol was counted before and after its fetch, which read its whole series from the disk twice.
    private static long _symbolAdded;


    /// <summary>
    /// Counts the requests (api calls and archive files) and the candles they brought, and writes the
    /// line that stays when a symbol is done - in the same form as altrady_candles.py.
    /// </summary>
    private static void CountProgress(string text)
    {
        Match request = ApiRequest.Match(text);
        if (!request.Success)
            request = ArchiveFile.Match(text);
        if (request.Success)
        {
            _requests++;
            _symbolRequests++;
            _symbolCandles += long.Parse(request.Groups[1].Value, CultureInfo.InvariantCulture);
            return;
        }

        Match done = SymbolDone.Match(text);
        if (done.Success && _total > 0)
        {
            double hours = (_fetchWatch?.Elapsed.TotalHours) ?? 0;
            WriteLine($"{_current}/{_total} {done.Groups[1].Value}: {_symbolRequests} requests to the exchange, {_symbolCandles:N0} candles received, " +
                $"{_symbolAdded:N0} added (all intervals, the derived ones included); " +
                $"{100.0 * _current / _total:0.0}% done after {hours:0.0} h");
            _symbolRequests = 0;
            _symbolCandles = 0;
            _symbolAdded = 0;
        }
    }


    /// <summary>
    /// The status of the fetch, on one line that is rewritten in place: a bar over all symbols, the
    /// percentage, the symbol and what happens to it, the requests so far and the time left - the same
    /// line altrady_candles.py shows. Redirected output (a log file of the task scheduler) gets plain lines.
    /// </summary>
    private static void Status(string text)
    {
        Match match = SymbolProgress.Match(text);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int current) && int.TryParse(match.Groups[2].Value, out int total) && total > 0)
        {
            _current = current;
            _total = total;
            if (text.StartsWith("Fetching candles") && _fetchWatch == null)
                _fetchWatch = Stopwatch.StartNew();
        }

        string line = text;
        if (match.Success && _total > 0)
        {
            double fraction = (_current - 1.0) / _total;
            int filled = Math.Clamp((int)(30 * fraction), 0, 30);
            string left = "";
            if (_fetchWatch != null && _current > 1)
                left = $"  ~{_fetchWatch.Elapsed.TotalHours / (_current - 1) * (_total - _current + 1):0.0} h left";
            // The symbol's own (i/n) is in the "coin" part already
            string what = SymbolInParentheses.Replace(text, "", 1).Replace("  ", " ").Trim();
            line = $"[{new string('#', filled)}{new string('-', 30 - filled)}] {100 * fraction,5:0.0}%  coin {_current}/{_total}  {what}{left}";
        }
        line = _exchangeLabel + line;
        lock (SymbolProgress)
        {
            if (Console.IsOutputRedirected)
            {
                Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}");
                return;
            }
            int width = ConsoleWidth();
            if (line.Length > width - 1)
                line = line[..(width - 1)];
            Console.Write("\r" + line.PadRight(width - 1));
            _lineOpen = true;
        }
    }


    /// <summary>A line that stays, written below the status line.</summary>
    private static void WriteLine(string text)
    {
        lock (SymbolProgress)
        {
            if (_lineOpen && !Console.IsOutputRedirected)
                Console.Write("\r" + new string(' ', ConsoleWidth() - 1) + "\r");
            _lineOpen = false;
            Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {_exchangeLabel}{text}");
        }
    }


    private static int ConsoleWidth()
    {
        try
        {
            return Math.Max(40, Console.WindowWidth);
        }
        catch
        {
            return 120;
        }
    }
}
