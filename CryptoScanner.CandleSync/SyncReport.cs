using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CandleSync;

/// <summary>
/// The HTML report of the candle syncs of one day, built from the checks every sync wrote
/// (<see cref="ExchangeCheck"/>, one JSON per exchange) and, when given, the log of candle-sync-all:
/// <para>
/// Since 30-11-2026 one page per run instead of per day (Report\yyyy-MM-dd_HHmmss.html, data and log copy
/// under the same name): candle-sync-all passes its start with --run, so a run that starts at 23:00 and
/// passes midnight stays on one page, and runs side by side each get their own. The day pages below
/// are the older ones, still listed in the index.
/// </para>
/// <list type="bullet">
/// <item>&lt;candles&gt;\CandleSync\Report\yyyy-MM-dd.html - one page per day, every exchange can be opened
/// down to its intervals and symbols;</item>
/// <item>&lt;candles&gt;\CandleSync\Report\index.html - one line per day, newest first;</item>
/// <item>&lt;candles&gt;\CandleSync\Report\logs\yyyy-MM-dd.log - a copy of the log, which candle-sync-all
/// moves aside the next night.</item>
/// </list>
/// </summary>
internal static class SyncReport
{
    /// <summary>A 1m series that ends more than this many minutes before the sync moment is behind</summary>
    //public const long LagLimitMinutes = 15;
    // Since 05-12-2026 the same limit as a fresh hole: a tail of less than 4 hours is filled by the next run
    public const long LagLimitMinutes = FreshMinutes;

    /// <summary>
    /// A hole that starts less than this many minutes before the sync moment is fresh: the minutes after
    /// the last trade, which the next run asks again and fills flat when the exchange has nothing for them.
    /// Fresh holes are no reason for attention and are not counted as missing (since 05-12-2026).
    /// </summary>
    public const long FreshMinutes = 4 * 60;


    /// <summary>
    /// The missing candles of a symbol that are not fresh (see <see cref="FreshMinutes"/>). When the gaps
    /// of an interval are not all listed (more than <see cref="SyncCheck.MaxGaps"/>), all its missing
    /// candles count, as nothing proves they are fresh.
    /// </summary>
    private static long OldMissing(ExchangeCheck check, SymbolCheck symbol) => OldMissing(check, symbol, out _);

    /// <summary>
    /// As <see cref="OldMissing(ExchangeCheck, SymbolCheck)"/>; a missing candle that touches a known gap without
    /// a source (<see cref="KnownGaps"/>) is not counted but given back in <paramref name="known"/>.
    /// </summary>
    private static long OldMissing(ExchangeCheck check, SymbolCheck symbol, out long known)
    {
        DateTime freshFrom = check.UntilUtc.AddMinutes(-FreshMinutes);
        List<KnownGap> knownGaps = KnownGapsOf(check.Exchange, symbol.Name);
        long missing = 0;
        known = 0;
        foreach (IntervalCheck interval in symbol.Intervals)
        {
            if (interval.Missing == 0)
                continue;
            if (interval.Gaps.Count >= SyncCheck.MaxGaps || interval.Gaps.Sum(g => g.Candles) < interval.Missing)
                missing += interval.Missing;
            else
            {
                //missing += interval.Gaps.Where(g => g.From < freshFrom).Sum(g => g.Candles);
                // A candle of a higher interval that ends inside the fresh window holds fresh minutes too
                // (a missing 4h candle of 20:00 because of a hole at 23:45), so only candles that end
                // before the fresh window count.
                long length = IntervalMinutes(interval.Interval);
                foreach (CandleGap gap in interval.Gaps)
                {
                    DateTime lastOld = freshFrom.AddMinutes(-length);
                    DateTime to = gap.To < lastOld ? gap.To : lastOld;
                    if (to < gap.From)
                        continue;
                    // Since 09-12-2026: a hole up to the last expected candle is the tail after the last trade,
                    // the same as being behind. It only looks like a hole because a trade came in after the sync
                    // moment, while the symbol was fetched (Bitvavo MOCAEUR 08-12 18:46 up to the sync at 23:11,
                    // a trade at 23:13). The next run walks it as a hole and fills it.
                    if (interval.ExpectedLast.HasValue && gap.To >= interval.ExpectedLast.Value)
                        continue;
                    if (!knownGaps.Any(k => k.From < to.AddMinutes(length) && k.To >= gap.From))
                    {
                        missing += Math.Min(gap.Candles, (long)(to - gap.From).TotalMinutes / length + 1);
                        continue;
                    }
                    // Candle by candle: the ones that touch a known gap hold minutes no source has
                    for (DateTime open = gap.From; open <= to; open = open.AddMinutes(length))
                    {
                        DateTime close = open.AddMinutes(length);
                        if (knownGaps.Any(k => k.From < close && k.To >= open))
                            known++;
                        else
                            missing++;
                    }
                }
            }
        }
        return missing;
    }

    /// <summary>
    /// A stretch of 1m candles that was checked against every source and that none of them has (since
    /// 06-12-2026). Kept by hand in &lt;candles&gt;\CandleSync\KnownGaps.json; From and To are the first and the
    /// last missing minute (UTC). The sync still asks these minutes every night: candles that come back
    /// close the hole, and the entry no longer matters.
    /// </summary>
    internal sealed class KnownGap
    {
        public string Exchange { get; set; } = "";
        public string Symbol { get; set; } = "";
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public string? Reason { get; set; }
    }

    private static List<KnownGap> KnownGaps = [];

    private static List<KnownGap> KnownGapsOf(string exchange, string symbol) =>
        KnownGaps.Where(k => string.Equals(k.Exchange, exchange, StringComparison.OrdinalIgnoreCase)
            && string.Equals(k.Symbol, symbol, StringComparison.OrdinalIgnoreCase)).ToList();

    public static string KnownGapsPath(string candleFolder) => Path.Combine(candleFolder, "CandleSync", "KnownGaps.json");

    private static void LoadKnownGaps(string candleFolder)
    {
        string path = KnownGapsPath(candleFolder);
        if (!File.Exists(path))
            return;
        try
        {
            using FileStream stream = File.OpenRead(path);
            KnownGaps = JsonSerializer.Deserialize<List<KnownGap>>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            foreach (KnownGap gap in KnownGaps)
            {
                gap.From = DateTime.SpecifyKind(gap.From.ToUniversalTime(), DateTimeKind.Utc);
                gap.To = DateTime.SpecifyKind(gap.To.ToUniversalTime(), DateTimeKind.Utc);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{path} cannot be read, known gaps are counted as missing: {ex.Message}");
            KnownGaps = [];
        }
    }

    /// <summary>The length of an interval named like 1m, 4h, 1d or 1w, in minutes</summary>
    private static long IntervalMinutes(string interval)
    {
        long count = long.Parse(interval[..^1], CultureInfo.InvariantCulture);
        return interval[^1] switch
        {
            'm' => count,
            'h' => count * 60,
            'd' => count * 24 * 60,
            'w' => count * 7 * 24 * 60,
            _ => 1,
        };
    }

    private static readonly CultureInfo Nl = CultureInfo.GetCultureInfo("nl-NL");

    /// <summary>
    /// The texts of the pages, in the language of the one who reads them (SyncReport.nl.json, next to the
    /// exe). The code only names them by key; a key without a text shows as the key itself.
    /// </summary>
    private static readonly Lazy<Dictionary<string, string>> Texts = new(() =>
    {
        string path = Path.Combine(AppContext.BaseDirectory, "SyncReport.nl.json");
        if (!File.Exists(path))
        {
            Console.WriteLine($"The texts of the report are missing ({path}), the page shows their keys");
            return [];
        }
        using FileStream stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
    });

    /// <summary>The text of <paramref name="key"/>, its {0}.. filled in with Dutch number and date formats</summary>
    private static string T(string key, params object?[] args)
    {
        string text = Texts.Value.TryGetValue(key, out string? value) ? value : key;
        return args.Length == 0 ? text : string.Format(Nl, text, args);
    }

    /// <summary>A second folder with candle databases (--report ... --candles), null when they are all in one</summary>
    public static string? OtherCandleFolder { get; set; }

    /// <summary>The candle databases of every exchange, also the ones that are in the other folder</summary>
    private static IEnumerable<string> DatabaseFiles(string candleFolder)
    {
        IEnumerable<string> files = Directory.GetFiles(candleFolder, "*.db");
        if (Directory.Exists(OtherCandleFolder))
            files = files.Concat(Directory.GetFiles(OtherCandleFolder, "*.db"));
        return files;
    }


    public static string ReportFolder(string candleFolder) => Path.Combine(candleFolder, "CandleSync", "Report");


    public static int Run(string candleFolder, string? logPath, string? runText, string? dayText)
    {
        DateTime day = DateTime.Today;
        if (!string.IsNullOrEmpty(dayText) && !DateTime.TryParseExact(dayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
        {
            Console.WriteLine($"--day {dayText} is not a date (yyyy-mm-dd)");
            return 2;
        }

        string reportFolder = ReportFolder(candleFolder);
        Directory.CreateDirectory(reportFolder);
        LoadKnownGaps(candleFolder);

        // Since 30-11-2026 one page per run: a run that starts at 23:00 passes midnight, and a page per
        // day split it over two pages. --run names the run; --day still rebuilds an older day page;
        // without either the newest run is taken.
        string name;
        if (!string.IsNullOrEmpty(runText))
        {
            if (!ExchangeCheck.TryParseRunStamp(runText, out DateTime runStarted))
            {
                Console.WriteLine($"--run {runText} is not a moment (yyyyMMddHHmmss)");
                return 2;
            }
            name = ExchangeCheck.RunName(runStarted);
        }
        else if (!string.IsNullOrEmpty(dayText))
            name = day.ToString(ExchangeCheck.DayNameFormat);
        else
            name = PageNames(candleFolder).FirstOrDefault(n => ParseName(n).IsRun) ?? day.ToString(ExchangeCheck.DayNameFormat);

        string? logCopy = null;
        if (!string.IsNullOrEmpty(logPath) && File.Exists(logPath))
        {
            string logFolder = Path.Combine(reportFolder, "logs");
            Directory.CreateDirectory(logFolder);
            logCopy = Path.Combine(logFolder, name + ".log");
            // The tee of candle-sync-all may still hold the file open
            using FileStream source = new(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using FileStream target = new(logCopy, FileMode.Create, FileAccess.Write);
            source.CopyTo(target);
        }
        else
        {
            string existing = Path.Combine(reportFolder, "logs", name + ".log");
            if (File.Exists(existing))
                logCopy = existing;
        }

        string dayPage = Path.Combine(reportFolder, name + ".html");
        File.WriteAllText(dayPage, BuildDayPage(candleFolder, name, logCopy), new UTF8Encoding(false));
        string index = Path.Combine(reportFolder, "index.html");
        File.WriteAllText(index, BuildIndex(candleFolder), new UTF8Encoding(false));
        Console.WriteLine($"Report: {dayPage}");
        Console.WriteLine($"Index:  {index}");
        return 0;
    }


    // ───── Verdict ─────────────────────────────────────────────────────────────────────────────────

    private sealed class Verdict
    {
        public int Checked;
        public int Complete;
        public long Missing;
        public int WithGaps;
        public int Behind;
        /// <summary>Missing candles inside a known gap without a source: shown, but no reason for attention</summary>
        public long Known;
        public int WithKnown;
        public int Errors;
        public int WithoutFunding;
        //public List<string> Reasons = [];
        public List<Reason> Reasons = [];
        public bool Attention => Reasons.Count > 0;
    }


    /// <summary>Why an exchange asks for attention, with the amount that is laid next to the run before (see <see cref="Advise"/>)</summary>
    private sealed class Reason(string key, long amount, string text, bool showAmount = true)
    {
        public readonly string Key = key;
        public readonly long Amount = amount;
        public readonly string Text = text;
        /// <summary>False when the amount is measured in something else than the text names</summary>
        public readonly bool ShowAmount = showAmount;
        /// <summary>Someone has to do something: the sync does not solve this by itself</summary>
        public bool Act;
        /// <summary>What that is based on</summary>
        public string Why = "";
    }


    private static Verdict Judge(ExchangeCheck check)
    {
        Verdict v = new();
        foreach (SymbolCheck symbol in check.Symbols)
        {
            v.Checked++;
            if (symbol.Error != null)
            {
                v.Errors++;
                continue;
            }
            //long missing = symbol.Intervals.Sum(i => i.Missing);
            long missing = OldMissing(check, symbol, out long known);
            v.Missing += missing;
            v.Known += known;
            if (known > 0)
                v.WithKnown++;
            if (missing > 0)
                v.WithGaps++;
            bool behind = symbol.LagMinutes > LagLimitMinutes;
            if (behind)
                v.Behind++;
            if (check.HasFundingHistory && (symbol.FundingCount ?? 0) == 0)
                v.WithoutFunding++;
            // Since 06-12-2026 behind is information only: the tail after the last candle fills itself on the
            // next run, and when it does not, it turns into a hole that counts as missing.
            //if (missing == 0 && !behind)
            if (missing == 0)
                v.Complete++;
        }

        if (check.Error != null)
            v.Reasons.Add(new("failed", 1, T("reason.failed", check.Error), false));
        if (check.Cancelled)
            v.Reasons.Add(new("stopped", 1, T("reason.stopped"), false));
        if (check.Done < check.Total)
            v.Reasons.Add(new("notSynced", check.Total - check.Done, T("reason.notSynced", check.Total - check.Done)));
        if (v.Checked < check.Done)
            v.Reasons.Add(new("notChecked", check.Done - v.Checked, T("reason.notChecked", check.Done - v.Checked)));
        if (v.Errors > 0)
            v.Reasons.Add(new("errors", v.Errors, T("reason.errors", v.Errors)));
        if (v.WithGaps > 0)
            v.Reasons.Add(new("missing", v.Missing, T("reason.missing", v.Missing, v.WithGaps)));
        //if (v.Behind > 0)
        //    v.Reasons.Add(T("reason.behind", v.Behind));
        if (v.WithoutFunding > 0)
            v.Reasons.Add(new("withoutFunding", v.WithoutFunding, T("reason.withoutFunding", v.WithoutFunding)));
        if (check.RepairPostponed > 0)
            // The queue of coins can stay as long while the missing candles become less, so those are the measure
            v.Reasons.Add(new("postponed", v.Missing, T("reason.postponed", check.RepairPostponed), false));
        if (check.Content != null && check.Content.Attention)
            v.Reasons.Add(new("content", check.Content.Missing + check.Content.FlatButTraded + check.Content.Different - check.Content.Corrected,
                T("reason.content", check.Content.Missing + check.Content.FlatButTraded + check.Content.Different,
                check.Content.HourDifferent, check.Content.FlatRemoved), false));
        if (check.DayCheck != null && check.DayCheck.NewProblems > 0)
            v.Reasons.Add(new("newDays", check.DayCheck.NewProblems, T("reason.newDays", check.DayCheck.NewProblems)));
        // Since 02-01-2027: the same exchange stood as no in one table and as OK in the other (Coinbase Spot, HyperLiquid Spot)
        if (check.DayCheck != null && !check.DayCheck.Usable)
            v.Reasons.Add(new("notUsable", check.DayCheck.Problems.Sum(p => (long)p.Days),
                T("reason.notUsable", DayCheck.RunFrom.ToString("dd-MM-yyyy", Nl), DayCheck.RunUntil.ToString("dd-MM-yyyy", Nl)), false));
        return v;
    }


    /// <summary>
    /// Says per reason whether the sync solves it by itself or someone has to act (since 02-01-2027). Every run asks
    /// for what is missing or wrong again, so a reason solves itself when it is new or became less since the run
    /// before; one that did not become less will not go away by waiting. Wrong days of which not one could be asked
    /// again never solve themselves: the exchange no longer serves that 1m (HyperLiquid Spot on 01-01-2027).
    /// </summary>
    private static void Advise(string candleFolder, string pageName, ExchangeCheck check, Verdict v)
    {
        if (v.Reasons.Count == 0)
            return;
        ExchangeCheck? before = CheckBefore(candleFolder, pageName, check, false);
        ExchangeCheck? wholeBefore = before == null || IsWhole(before) ? before : CheckBefore(candleFolder, pageName, check, true);
        List<Reason> reasonsBefore = before == null ? [] : Judge(before).Reasons;
        List<Reason> wholeReasonsBefore = wholeBefore == null ? [] : ReferenceEquals(before, wholeBefore) ? reasonsBefore : Judge(wholeBefore).Reasons;
        foreach (Reason reason in v.Reasons)
        {
            if (reason.Key is "newDays" or "notUsable" && check.DayCheck!.AskedAgain == 0)
            {
                reason.Act = true;
                reason.Why = T("advice.notAsked");
                continue;
            }
            // A run that broke off says nothing about the amounts, only about breaking off
            bool brokeOff = reason.Key is "failed" or "stopped" or "notSynced";
            Reason? earlier = (brokeOff ? reasonsBefore : wholeReasonsBefore).FirstOrDefault(r => r.Key == reason.Key);
            if (earlier == null)
                reason.Why = T("advice.new");
            else if (reason.Amount < earlier.Amount)
                reason.Why = reason.ShowAmount ? T("advice.less", earlier.Amount) : T("advice.lessPlain");
            else
            {
                reason.Act = true;
                if (reason.Key is "failed" or "stopped")
                    reason.Why = T("advice.again");
                else
                {
                    string key = reason.Amount > earlier.Amount ? "advice.more" : "advice.same";
                    reason.Why = reason.ShowAmount ? T(key, earlier.Amount) : T(key + "Plain");
                }
            }
        }
    }


    private static bool IsWhole(ExchangeCheck check) => check.Error == null && !check.Cancelled && check.Done >= check.Total;


    /// <summary>The check of this exchange in the last run before this page; a run over a few coins only is passed over</summary>
    private static ExchangeCheck? CheckBefore(string candleFolder, string pageName, ExchangeCheck check, bool whole)
    {
        foreach (string name in PageNames(candleFolder).Where(n => string.CompareOrdinal(n, pageName) < 0))
        {
            string path = Path.Combine(ExchangeCheck.DataFolder(candleFolder, name), check.Exchange + ".json");
            if (!File.Exists(path))
                continue;
            ExchangeCheck? before = ExchangeCheck.Load(path);
            if (before != null && before.Total >= check.Total * 0.9 && (!whole || IsWhole(before)))
                return before;
        }
        return null;
    }


    private static string AdviceHtml(bool act, string text, string why)
        => $"<div><span class=\"{(act ? "bad" : "good")}\">{T(act ? "advice.act" : "advice.self")}</span>: {Html(text)}{(why.Length > 0 ? $" <span class=\"muted\">({Html(why)})</span>" : "")}</div>";


    // ───── Usable for a run ────────────────────────────────────────────────────────────────────────

    /// <summary>The first run that has to hold a day check; the older pages are judged as they were</summary>
    private static readonly DateTime UsableSince = new(2027, 1, 1, 20, 0, 0);

    /// <summary>
    /// An exchange without a sync in the run still counts when another run did it at most this long before: an
    /// instance started just before (Okx Perpetual on 31-12-2026). The night before is always longer ago.
    /// </summary>
    private const int OtherRunHours = 12;

    /// <summary>The one answer per exchange: can an emulator run be done on it, and if not why</summary>
    private sealed class Usability
    {
        public string Exchange = "";
        public bool Usable;
        public string Interval = "";
        public DateTime? From;
        public List<string> Without = [];
        public string Why = "";
    }


    private static bool HasUsability(string pageName)
    {
        var (valid, isRun, start) = ParseName(pageName);
        return valid && isRun && start >= UsableSince;
    }


    /// <summary>
    /// The exchanges that have to be in every run: each one with a candle database or an earlier verdict. Until
    /// 01-01-2027 an exchange that was not in the run at all did not count: HyperLiquid Perpetual stayed away ten
    /// nights (14 up to 23-12-2026) under a report that said OK.
    /// </summary>
    private static SortedSet<string> ExpectedExchanges(string candleFolder)
    {
        SortedSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (string file in DatabaseFiles(candleFolder))
            names.Add(Path.GetFileNameWithoutExtension(file));
        if (Directory.Exists(DayCheckResult.Folder(candleFolder)))
        {
            foreach (string file in Directory.GetFiles(DayCheckResult.Folder(candleFolder), "*.json"))
                names.Add(Path.GetFileNameWithoutExtension(file));
        }
        return names;
    }


    private static List<Usability> JudgeUsability(string candleFolder, string pageName, List<ExchangeCheck> checks)
    {
        DateTime runStarted = ParseName(pageName).Start.ToUniversalTime();
        List<Usability> result = [];
        SortedSet<string> names = ExpectedExchanges(candleFolder);
        foreach (ExchangeCheck check in checks)
            names.Add(check.Exchange);
        foreach (string name in names)
        {
            ExchangeCheck? check = checks.FirstOrDefault(c => c.Exchange.Equals(name, StringComparison.OrdinalIgnoreCase));
            DayCheckResult? days = check?.DayCheck;
            Usability usability = new() { Exchange = name };
            result.Add(usability);
            if (check == null)
            {
                days = DayCheckResult.Load(candleFolder, name);
                if (days == null || days.CheckedUtc < runStarted.AddHours(-OtherRunHours))
                {
                    usability.Why = days == null ? T("usable.notInRun") : T("usable.notInRunSince", Local(days.CheckedUtc));
                    continue;
                }
            }
            else if (check.Error != null || check.Cancelled || check.Done < check.Total)
            {
                usability.Why = check.Error != null ? T("reason.failed", check.Error)
                    : check.Cancelled ? T("reason.stopped") : T("reason.notSynced", check.Total - check.Done);
                continue;
            }
            if (days == null || days.Symbols == 0 || days.Cancelled)
            {
                usability.Why = T("usable.notCompared");
                continue;
            }

            bool oneMinute = days.OneMinute.Usable || !days.FiveMinutes.Usable;
            UsableResult best = oneMinute ? days.OneMinute : days.FiveMinutes;
            // Coins with missing candles are no more usable than coins with wrong ones (since 02-01-2027)
            List<string> holes = check == null ? [] : check.Symbols.Where(s => HasHole(check, s, days.RunFrom, days.RunUntil)).Select(s => s.Name).ToList();
            int holesLater = check == null ? 0 : check.Symbols.Count(s => !holes.Contains(s.Name) && OldMissing(check, s) > 0);
            List<string> without = best.Without.Union(holes).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            bool tooManyHoles = holes.Count > 0 && without.Count > days.Symbols * CandleUsability.LeftOutPercentage / 100;
            usability.Usable = days.Usable && !tooManyHoles;
            usability.Interval = oneMinute ? "1m" : "5m";
            usability.From = best.From;
            usability.Without = without;
            if (days.Usable && tooManyHoles)
                usability.Why = T("usable.holes", holes.Count);
            else if (!days.Usable)
                usability.Why = best.From.HasValue ? T("usable.startsLate", best.From.Value.ToString("dd-MM-yyyy", Nl)) : T("usable.neverRight");
            else
            {
                List<string> notes = [];
                if (!oneMinute)
                    notes.Add(T("usable.only5m"));
                if (best.From > days.RunFrom)
                    notes.Add(T("usable.from", best.From.Value.ToString("dd-MM-yyyy", Nl)));
                if (without.Count > 0)
                    notes.Add(T("usable.without", without.Count, string.Join(", ", without)));
                if (holesLater > 0)
                    notes.Add(T("usable.holesLater", holesLater));
                usability.Why = notes.Count == 0 ? T("usable.everything") : string.Join("; ", notes);
            }
            // The corrected 1m is there, the higher intervals are derived from it by the next sync
            //if (days.Corrected > 0)
            //    usability.Why += " " + T("usable.corrected", days.Corrected);
            // Since 02-01-2027 in the same run; only a check from before that, or a run that did not get to it, still waits
            if (days.Corrected > 0)
                usability.Why += " " + T(check?.DerivedAgain == null || check.NotDerived > 0 ? "usable.corrected" : "usable.correctedAll", days.Corrected);
            string noteKey = "usable.note." + name;
            if (Texts.Value.ContainsKey(noteKey))
                usability.Why += " " + T(noteKey);
        }
        return result;
    }


    /// <summary>A missing candle that touches the period of the run, in any interval (not in a known gap without a source)</summary>
    private static bool HasHole(ExchangeCheck check, SymbolCheck symbol, DateTime from, DateTime until)
    {
        // The gaps are listed from the oldest on, so a list that was cut off still holds the ones of the period
        List<KnownGap> knownGaps = KnownGapsOf(check.Exchange, symbol.Name);
        foreach (IntervalCheck interval in symbol.Intervals)
        {
            long length = IntervalMinutes(interval.Interval);
            if (interval.Gaps.Any(g => g.From < until && g.To.AddMinutes(length) > from && !knownGaps.Any(k => k.From < g.To.AddMinutes(length) && k.To >= g.From)))
                return true;
        }
        return false;
    }


    private static void AppendUsability(StringBuilder html, List<Usability> usability)
    {
        html.Append($"<h2>{T("usable.title")}</h2><p>{T("usable.explain", DayCheck.RunFrom.ToString("dd-MM-yyyy", Nl), DayCheck.RunUntil.ToString("dd-MM-yyyy", Nl))}</p>" +
            $"<table><tr><th>{T("th.exchange")}</th><th>{T("usable.th.usable")}</th><th>{T("usable.th.interval")}</th><th>{T("usable.th.from")}</th><th>{T("usable.th.why")}</th></tr>");
        foreach (Usability u in usability)
            html.Append($"<tr><td><a href=\"#{Anchor(u.Exchange)}\">{Html(u.Exchange)}</a></td>" +
                $"<td><span class=\"{(u.Usable ? "ok" : "att")}\">{T(u.Usable ? "usable.yes" : "usable.no")}</span></td>" +
                $"<td>{(u.Usable ? u.Interval : "-")}</td><td>{(u.Usable && u.From.HasValue ? u.From.Value.ToString("dd-MM-yyyy", Nl) : "-")}</td><td>{Html(u.Why)}</td></tr>");
        html.Append("</table>");
    }


    private static void AppendDayCheck(StringBuilder html, DayCheckResult days)
    {
        html.Append($"<h3>{T("days.title")}</h3><p>{T("days.explain")}</p><p>{T("days.result", days.Days, days.Symbols, days.ProblemSymbols, days.NewProblems, days.AskedAgain, days.Corrected)}" +
            (days.NotAnswered.Count > 0 ? " " + T("days.notAnswered", days.NotAnswered.Count, Html(string.Join(", ", days.NotAnswered.Take(20)))) : "") + "</p>");
        if (days.RoundedAsked + days.RoundedOpen + days.RoundedTooOld > 0)
            html.Append($"<p>{T("days.rounded", days.RoundedAsked, days.Rounded)}" + (days.RoundedOpen > 0 ? " " + T("days.roundedOpen", days.RoundedOpen) : "") +
                (days.RoundedTooOld > 0 ? " " + T("days.roundedTooOld", days.RoundedTooOld) : "") + "</p>");
        if (days.HigherDays > 0)
            html.Append($"<p>{T("days.higher", days.HigherDays, days.HigherSymbols)}</p>");
        if (days.Problems.Count == 0)
            return;
        html.Append($"<details class=\"sym\"><summary>{T("days.summary", days.ProblemSymbols)}</summary><table><tr><th>{T("content.th.symbol")}</th><th>{T("days.th.days")}</th>" +
            $"<th>{T("days.th.right5m")}</th><th>{T("days.th.first")}</th><th>{T("days.th.last")}</th><th>{T("days.th.what")}</th><th>{T("days.th.example")}</th></tr>");
        foreach (DayCheckProblem p in days.Problems)
            html.Append($"<tr data-s=\"{Html(p.Symbol.ToUpperInvariant())}\"><td>{Html(p.Symbol)}</td><td class=\"r\">{p.Days}</td><td class=\"r\">{p.Right5m}</td>" +
                $"<td>{p.First.ToString("dd-MM-yyyy", Nl)}</td><td>{p.Last.ToString("dd-MM-yyyy", Nl)}</td>" +
                $"<td>{string.Join(", ", p.Kinds.Select(k => $"{k.Value}x {T("days.kind." + k.Key)}"))}</td><td>{Html(p.Example)}</td></tr>");
        html.Append("</table></details>");
    }


    /// <summary>The names of the data folders (runs, and the days of the older pages), newest first</summary>
    private static List<string> PageNames(string candleFolder)
    {
        string dataFolder = Path.Combine(ReportFolder(candleFolder), "data");
        if (!Directory.Exists(dataFolder))
            return [];
        return Directory.GetDirectories(dataFolder)
            .Select(Path.GetFileName)
            .Where(n => n != null && ParseName(n).Valid)
            .Select(n => n!)
            .OrderByDescending(n => n, StringComparer.Ordinal)
            .ToList();
    }


    /// <summary>A data folder name: a run (yyyy-MM-dd_HHmmss, its local start) or a day (yyyy-MM-dd, the older pages)</summary>
    private static (bool Valid, bool IsRun, DateTime Start) ParseName(string name)
    {
        if (DateTime.TryParseExact(name, ExchangeCheck.RunNameFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime start))
            return (true, true, start);
        if (DateTime.TryParseExact(name, ExchangeCheck.DayNameFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
            return (true, false, start);
        return (false, false, default);
    }


    /// <summary>"29-11-2026 23:00 - 30-11 04:25" for a run (up to the last sync that finished), "29-11-2026" for a day</summary>
    private static string PageLabel(string name, List<ExchangeCheck> checks)
    {
        var (_, isRun, start) = ParseName(name);
        if (!isRun)
            return start.ToString("dd-MM-yyyy", Nl);
        string label = start.ToString("dd-MM-yyyy HH:mm", Nl);
        if (checks.Count > 0)
        {
            DateTime end = checks.Max(c => c.FinishedUtc).ToLocalTime();
            label += " - " + end.ToString(end.Date == start.Date ? "HH:mm" : "dd-MM HH:mm", Nl);
        }
        return label;
    }


    private static List<ExchangeCheck> LoadDay(string candleFolder, string name)
    {
        string folder = ExchangeCheck.DataFolder(candleFolder, name);
        if (!Directory.Exists(folder))
            return [];
        return Directory.GetFiles(folder, "*.json")
            .Select(ExchangeCheck.Load)
            .Where(c => c != null)
            .Select(c => c!)
            .OrderBy(c => c.Exchange, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }


    // ───── Day page ────────────────────────────────────────────────────────────────────────────────

    private static string BuildDayPage(string candleFolder, string pageName, string? logCopy)
    {
        List<ExchangeCheck> checks = LoadDay(candleFolder, pageName);
        string title = T(ParseName(pageName).IsRun ? "page.runTitle" : "page.dayTitle", PageLabel(pageName, checks));
        Dictionary<string, Verdict> verdicts = checks.ToDictionary(c => c.Exchange, Judge);
        foreach (ExchangeCheck check in checks)
            Advise(candleFolder, pageName, check, verdicts[check.Exchange]);
        LogInfo log = LogInfo.Read(logCopy);

        // Every exchange that has a candle database, a check or a line in the log
        SortedSet<string> exchanges = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, long> databases = new(StringComparer.OrdinalIgnoreCase);
        foreach (string file in DatabaseFiles(candleFolder))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            databases[name] = new FileInfo(file).Length;
            exchanges.Add(name);
        }
        foreach (ExchangeCheck check in checks)
            exchanges.Add(check.Exchange);
        foreach (string name in log.SummaryRows.Keys)
            exchanges.Add(name);

        int ok = verdicts.Values.Count(v => !v.Attention);
        int attention = verdicts.Values.Count(v => v.Attention);
        int notChecked = exchanges.Count(e => !verdicts.ContainsKey(e));
        //bool allOk = attention == 0 && checks.Count > 0 && log.Verdict != "ATTENTION";
        // Since 01-01-2027 an exchange that was not in the run, or that no run can be done on, counts as well
        List<Usability> usability = HasUsability(pageName) ? JudgeUsability(candleFolder, pageName, checks) : [];
        bool allOk = attention == 0 && checks.Count > 0 && log.Verdict != "ATTENTION" && usability.All(u => u.Usable);

        // What has to be done, per exchange (since 02-01-2027)
        Dictionary<string, string> advice = new(StringComparer.OrdinalIgnoreCase);
        List<string> act = [];
        List<string> self = [];
        foreach (string name in exchanges)
        {
            if (!verdicts.TryGetValue(checks.FirstOrDefault(c => c.Exchange.Equals(name, StringComparison.OrdinalIgnoreCase))?.Exchange ?? "", out Verdict? v))
            {
                // Not in this run, and no other run did it just before either
                Usability? absent = usability.FirstOrDefault(u => u.Exchange.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (absent == null || absent.Usable)
                    continue;
                advice[name] = AdviceHtml(true, absent.Why, "");
                act.Add(name);
                continue;
            }
            if (v.Attention)
            {
                advice[name] = string.Concat(v.Reasons.OrderByDescending(r => r.Act).Select(r => AdviceHtml(r.Act, r.Text, r.Why)));
                (v.Reasons.Any(r => r.Act) ? act : self).Add(name);
            }
            else if (log.SummaryRows.TryGetValue(name, out string? said) && said != "ok")
            {
                advice[name] = AdviceHtml(false, T("advice.logOnly", said), "");
                self.Add(name);
            }
        }

        StringBuilder html = new();
        PageStart(html, title);
        html.Append($"<p class=\"nav\"><a href=\"index.html\">{T("nav.allDays")}</a></p>");
        html.Append($"<h1>{Html(title)} {Badge(allOk)}</h1>");

        // In short
        html.Append($"<div class=\"explain\"><b>{T("short.title")}</b> ");
        if (checks.Count == 0)
            html.Append(T("short.none"));
        else
        {
            if (usability.Count > 0)
                html.Append(T("short.usable", usability.Count(u => u.Usable), usability.Count));
            html.Append(T("short.summary", checks.Count, ok, attention));
            if (notChecked > 0)
                html.Append(T("short.notChecked", notChecked));
            if (log.Verdict != null)
                html.Append(T("short.log", Html(T("verdict." + log.Verdict))));
            html.Append("<br>" + (act.Count > 0 ? $"<span class=\"bad\">{T("advice.act")}</span>: {Html(string.Join(", ", act))}." : T("advice.nothing")));
            if (self.Count > 0)
                html.Append($"<br><span class=\"good\">{T("advice.self")}</span>: {Html(string.Join(", ", self))}.");
        }
        html.Append("</div>");

        // Exchange table, by name
        html.Append($"<h2>{T("h.exchanges")}</h2><table><tr>" + Th("exchange") + Th("database") + Th("synced") + Th("symbolsSynced") +
            Th("complete") + Th("missing") + Th("behind", LagLimitMinutes) + Th("leftOut") + Th("funding") + Th("log") + Th("result") + Th("advice") + "</tr>");
        foreach (string name in exchanges)
        {
            ExchangeCheck? check = checks.FirstOrDefault(c => c.Exchange.Equals(name, StringComparison.OrdinalIgnoreCase));
            string db = databases.TryGetValue(name, out long size) ? (size / 1073741824.0).ToString("N1", Nl) + " GB" : $"<span class=\"bad\">{T("db.missing")}</span>";
            string logResult = log.SummaryRows.TryGetValue(name, out string? row) ? Html(row) : "-";
            if (check == null)
            {
                html.Append($"<tr><td>{Html(name)}</td><td class=\"r\">{db}</td><td colspan=\"7\" class=\"muted\">{T("noSync")}</td>" +
                    $"<td>{logResult}</td><td>-</td><td>{advice.GetValueOrDefault(name, "-")}</td></tr>");
                continue;
            }
            Verdict v = verdicts[check.Exchange];
            string funding = check.HasFundingHistory
                ? $"{check.Symbols.Count(s => (s.FundingCount ?? 0) > 0)}/{check.Symbols.Count}"
                : $"<span class=\"muted\">{T("na")}</span>";
            html.Append($"<tr><td><a href=\"#{Anchor(check.Exchange)}\">{Html(check.Exchange)}</a></td><td class=\"r\">{db}</td>" +
                $"<td>{Local(check.FinishedUtc)}</td><td class=\"r\">{check.Done}/{check.Total}</td>" +
                $"<td class=\"r\">{v.Complete}/{v.Checked}</td><td class=\"r{(v.Missing > 0 ? " bad" : "")}\">{N(v.Missing)}</td>" +
                $"<td class=\"r\">{v.Behind}</td><td class=\"r\">{check.LeftOut.Count}</td>" +
                $"<td class=\"r{(v.WithoutFunding > 0 ? " bad" : "")}\">{funding}</td><td>{logResult}</td><td>{Badge(!v.Attention)}</td>" +
                $"<td>{advice.GetValueOrDefault(check.Exchange, "-")}</td></tr>");
        }
        html.Append("</table>");

        html.Append($"<div class=\"explain\"><b>{T("explain.title")}</b> {T("explain.intro")}<br><br>{T("explain.columns")}<ul>" +
            $"<li>{T("explain.col.exchange")}</li><li>{T("explain.col.database")}</li><li>{T("explain.col.synced")}</li>" +
            $"<li>{T("explain.col.symbols")}</li><li>{T("explain.col.complete")}</li><li>{T("explain.col.missing")}</li>" +
            $"<li>{T("explain.col.behind", LagLimitMinutes)}</li><li>{T("explain.col.leftOut")}</li><li>{T("explain.col.funding")}</li>" +
            $"<li>{T("explain.col.log")}</li><li>{T("explain.col.result")}</li><li>{T("explain.col.advice")}</li></ul>{T("explain.filled")}</div>");

        // The log
        html.Append($"<h2>{T("h.log")}</h2>");
        if (logCopy == null)
            html.Append($"<p class=\"muted\">{T("log.none")}</p>");
        else
        {
            html.Append($"<p>{T("log.full")}<a href=\"logs/{Path.GetFileName(logCopy)}\">{Html(Path.GetFileName(logCopy))}</a></p>");
            if (log.Summary.Count > 0)
                html.Append("<pre>" + Html(string.Join("\n", log.Summary)) + "</pre>");
            html.Append($"<details><summary>{T("log.notable", log.Notable.Count)}</summary>");
            html.Append(log.Notable.Count == 0 ? $"<p class=\"muted\">{T("log.notableNone")}</p>" : "<pre>" + Html(string.Join("\n", log.Notable.Take(500))) + "</pre>");
            html.Append("</details>");
        }

        // Per exchange
        html.Append($"<h2>{T("h.perExchange")}</h2><p>{T("perExchange.filter")}</p>" +
            $"<input id=\"filter\" placeholder=\"{T("filter.placeholder")}\" oninput=\"filterRows(this.value)\">");
        foreach (ExchangeCheck check in checks)
            AppendExchange(html, check, verdicts[check.Exchange]);

        // At the very end (since 02-01-2027): the overview of the exchanges comes first
        if (usability.Count > 0)
            AppendUsability(html, usability);

        html.Append("<script>function filterRows(t){t=t.toUpperCase();document.querySelectorAll('tr[data-s]').forEach(function(r){" +
            "r.style.display=r.getAttribute('data-s').indexOf(t)>=0?'':'none';});" +
            "if(t){document.querySelectorAll('details.sym').forEach(function(d){d.open=true;});}}</script>");
        PageEnd(html);
        return html.ToString();
    }


    private static void AppendContent(StringBuilder html, ContentResult c)
    {
        html.Append($"<h3>{T("content.title")}</h3><p>{T("content.explain")}</p><p>" +
            T("content.result", c.Symbols, c.Pages, c.Compared) +
            (c.Failed > 0 ? T("content.failed", c.Failed) : "") + "</p>");
        html.Append($"<table><tr><th>{T("content.th.what")}</th><th>{T("content.th.count")}</th></tr>" +
            $"<tr><td>{T("content.missing")}</td><td class=\"r{(c.Missing > 0 ? " bad" : "")}\">{N(c.Missing)}</td></tr>" +
            $"<tr><td>{T("content.flat")}</td><td class=\"r{(c.FlatButTraded > 0 ? " bad" : "")}\">{N(c.FlatButTraded)}</td></tr>" +
            $"<tr><td>{T("content.different")}</td><td class=\"r{(c.Different > 0 ? " bad" : "")}\">{N(c.Different)}</td></tr>" +
            $"<tr><td>{T("content.corrected")}</td><td class=\"r\">{N(c.Corrected)}</td></tr>" +
            $"<tr><td>{T("content.extra")}</td><td class=\"r\">{N(c.Extra)}</td></tr>" +
            $"<tr><td>{T("content.hours", c.HourChecked)}</td><td class=\"r{(c.HourDifferent > 0 ? " bad" : "")}\">{N(c.HourDifferent)}</td></tr>" +
            $"<tr><td>{T("content.flatRuns")}</td><td class=\"r\">{N(c.FlatRuns.Count)}</td></tr>" +
            $"<tr><td>{T("content.flatRemoved")}</td><td class=\"r{(c.FlatRemoved > 0 ? " bad" : "")}\">{N(c.FlatRemoved)}</td></tr></table>");
        if (c.FlatRuns.Count > 0)
        {
            html.Append($"<details class=\"sym\"><summary>{T("content.runsSummary", c.FlatRuns.Count)}</summary><table><tr><th>{T("content.th.symbol")}</th>" +
                $"<th>{T("content.th.from")}</th><th>{T("content.th.length")}</th><th>{T("content.th.traded")}</th><th>{T("content.th.removed")}</th></tr>");
            foreach (FlatRun run in c.FlatRuns)
                html.Append($"<tr data-s=\"{Html(run.Symbol.ToUpperInvariant())}\"><td>{Html(run.Symbol)}</td><td>{Local(run.From)}</td>" +
                    $"<td class=\"r\">{Duration(run.Minutes)}</td>" +
                    $"<td class=\"r{(run.TradedAtStart > 0 ? " bad" : "")}\">{(run.TradedAtStart.HasValue ? N(run.TradedAtStart.Value) : (run.Checkable ? "-" : T("content.beyondHistory")))}</td>" +
                    $"<td class=\"r\">{N(run.Removed)}</td></tr>");
            html.Append("</table></details>");
        }
        if (c.Findings.Count > 0)
        {
            html.Append($"<details class=\"sym\"><summary>{T("content.findingsSummary", c.Findings.Count)}</summary><table><tr><th>{T("content.th.symbol")}</th>" +
                $"<th>{T("content.th.minute")}</th><th>{T("content.th.kind")}</th><th>{T("content.th.database")}</th><th>{T("content.th.exchange")}</th></tr>");
            foreach (ContentFinding f in c.Findings)
                html.Append($"<tr data-s=\"{Html(f.Symbol.ToUpperInvariant())}\"><td>{Html(f.Symbol)}</td><td>{Local(f.Minute)}</td>" +
                    $"<td>{T("content.kind." + f.Kind)}</td><td>{Html(f.Database)}</td><td>{Html(f.Exchange)}</td></tr>");
            html.Append("</table></details>");
        }
    }


    private static void AppendExchange(StringBuilder html, ExchangeCheck check, Verdict v)
    {
        html.Append($"<details class=\"ex\" id=\"{Anchor(check.Exchange)}\"{(v.Attention ? " open" : "")}><summary>{Html(check.Exchange)} {Badge(!v.Attention)}");
        html.Append(v.Attention ? " <span class=\"muted\">" + Html(string.Join("; ", v.Reasons.Select(r => r.Text))) + "</span>" : "");
        if (v.Known > 0)
            html.Append(" <span class=\"muted\">" + Html(T("note.known", v.Known, v.WithKnown)) + "</span>");
        // Since 01-01-2027: a 1m series that starts after the coin began to trade. Information only: the
        // exchange no longer serves that 1m, so it would stand here as attention every night.
        List<SymbolCheck> lateStart = check.Symbols.Where(s => s.TradedSince.HasValue)
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (lateStart.Count > 0)
            html.Append(" <span class=\"muted\">" + Html(T("note.lateStart", lateStart.Count)) + "</span>");
        html.Append("</summary>");
        html.Append("<p>" + T("exchange.syncLine", Local(check.StartedUtc), Local(check.FinishedUtc), check.FromUtc.ToString("dd-MM-yyyy", Nl),
            Local(check.UntilUtc), check.Done, check.Total) + (check.Cancelled ? T("exchange.stopped") : "") +
            (check.Error != null ? T("exchange.error", Html(check.Error)) : "") + ".</p>");

        // Per interval: proof that every interval is there
        List<string> intervalNames = check.Symbols.SelectMany(s => s.Intervals).Select(i => i.Interval).Distinct().ToList();
        html.Append($"<table><tr><th>{T("interval.th.interval")}</th>" + Th("checked", "interval.") + Th("complete", "interval.") +
            Th("expected", "interval.") + Th("present", "interval.") + Th("missing", "interval.") + Th("newest", "interval.") + "</tr>");
        foreach (string name in intervalNames)
        {
            List<IntervalCheck> list = check.Symbols.Where(s => s.Error == null).Select(s => s.Intervals.FirstOrDefault(i => i.Interval == name))
                .Where(i => i != null).Select(i => i!).ToList();
            long expected = list.Sum(i => i.Expected);
            long present = list.Sum(i => Math.Min(i.Count, i.Expected));
            long missing = list.Sum(i => i.Missing);
            DateTime? oldestNewest = list.Where(i => i.Last.HasValue).Select(i => i.Last!.Value).DefaultIfEmpty().Min();
            html.Append($"<tr><td>{Html(name)}</td><td class=\"r\">{list.Count}</td><td class=\"r\">{list.Count(i => i.Missing == 0)}</td>" +
                $"<td class=\"r\">{N(expected)}</td><td class=\"r\">{N(present)}</td><td class=\"r{(missing > 0 ? " bad" : "")}\">{N(missing)}</td>" +
                $"<td>{(oldestNewest.HasValue && oldestNewest.Value != default ? Local(oldestNewest.Value) : "-")}</td></tr>");
        }
        html.Append("</table>");

        // The repair round: symbols with holes after the sync, fetched once more from the week of their first hole
        List<SymbolCheck> repaired = check.Symbols.Where(s => s.RepairFrom.HasValue).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (repaired.Count > 0 || check.RepairPostponed > 0)
        {
            html.Append($"<h3>{T("repair.title", repaired.Count)}</h3><p>" + T("repair.explain") +
                (repaired.Any(s => s.RecheckGaps > 0)
                    ? T("repair.recheck", repaired.Sum(s => s.RecheckGaps ?? 0), repaired.Sum(s => s.RecheckMinutes ?? 0),
                        //repaired.Sum(s => s.RecheckCandlesBack ?? 0), repaired.Sum(s => s.RecheckFlatFilled ?? 0), repaired.Sum(s => s.RecheckAnswered ?? 0)) +
                        repaired.Sum(s => s.RecheckCandlesBack ?? 0), repaired.Sum(s => s.RecheckFlatFilled ?? 0), repaired.Sum(s => s.RecheckRequests ?? 0)) +
                      (repaired.Sum(s => s.RecheckNotAsked ?? 0) > 0 ? T("repair.notAsked", repaired.Sum(s => s.RecheckNotAsked ?? 0)) : "") + ". "
                    : "") +
                T("repair.result", repaired.Count(s => s.Missing == 0), repaired.Count(s => s.Missing > 0),
                    repaired.Sum(s => s.MissingBeforeRepair ?? 0), repaired.Sum(s => s.Missing)) +
                (check.RepairPostponed > 0 ? T("repair.postponed", check.RepairPostponed) : "") + "</p>");
            html.Append($"<details class=\"sym\"><summary>{T("repair.summary")}</summary><table><tr><th>{T("repair.th.symbol")}</th><th>{T("repair.th.from")}</th>" +
                $"<th>{T("repair.th.before")}</th><th>{T("repair.th.after")}</th><th>{T("repair.th.gaps")}</th><th>{T("repair.th.back")}</th><th>{T("repair.th.flat")}</th></tr>");
            foreach (SymbolCheck s in repaired)
                html.Append($"<tr data-s=\"{Html(s.Name.ToUpperInvariant())}\"><td>{Html(s.Name)}</td><td>{Local(s.RepairFrom)}</td>" +
                    $"<td class=\"r\">{N(s.MissingBeforeRepair ?? 0)}</td><td class=\"r{(s.Missing > 0 ? " bad" : " good")}\">{N(s.Missing)}</td>" +
                    $"<td class=\"r\">{N(s.RecheckGaps ?? 0)}</td><td class=\"r\">{N(s.RecheckCandlesBack ?? 0)}</td><td class=\"r\">{N(s.RecheckFlatFilled ?? 0)}</td></tr>");
            html.Append("</table></details>");
        }

        if (check.DayCheck != null)
            AppendDayCheck(html, check.DayCheck);

        // The content check: a sample of the stored candles laid next to the exchange
        if (check.Content != null)
            AppendContent(html, check.Content);

        // The symbols with a problem
        //List<SymbolCheck> problems = check.Symbols.Where(s => s.Error != null || s.LagMinutes > LagLimitMinutes || s.Intervals.Any(i => i.Missing > 0))
        //List<SymbolCheck> problems = check.Symbols.Where(s => s.Error != null || s.LagMinutes > LagLimitMinutes || OldMissing(s, check.UntilUtc) > 0)
        List<SymbolCheck> problems = check.Symbols.Where(s => s.Error != null || OldMissing(check, s) > 0)
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        html.Append($"<h3>{T("problems.title", problems.Count)}</h3>");
        if (problems.Count == 0)
            html.Append($"<p class=\"good\">{T("problems.none")}</p>");
        else
        {
            html.Append($"<table><tr><th>{T("problems.th.symbol")}</th><th>{T("problems.th.problem")}</th><th>{T("problems.th.details")}</th></tr>");
            foreach (SymbolCheck s in problems)
            {
                List<string> what = [];
                List<string> details = [];
                if (s.Error != null)
                    what.Add(T("problem.notChecked", s.Error));
                if (s.LagMinutes > LagLimitMinutes)
                {
                    what.Add(T("problem.behind"));
                    details.Add(T("problem.behindDetail", Local(s.Last1m), Duration(s.LagMinutes)));
                }
                foreach (IntervalCheck i in s.Intervals.Where(i => i.Missing > 0))
                {
                    what.Add(T("problem.missing", i.Interval, i.Missing));
                    details.Add($"{i.Interval}: " + string.Join(", ", i.Gaps.Take(5).Select(g => g.Candles == 1 ? Local(g.From) : $"{Local(g.From)} - {Local(g.To)} ({N(g.Candles)})"))
                        + (i.Gaps.Count > 5 ? T("problem.gaps", i.Gaps.Count, i.Gaps.Count >= SyncCheck.MaxGaps ? "+" : "") : ""));
                }
                html.Append($"<tr data-s=\"{Html(s.Name.ToUpperInvariant())}\"><td>{Html(s.Name)}</td><td>{Html(string.Join("; ", what))}</td>" +
                    $"<td>{Html(string.Join(" | ", details))}</td></tr>");
            }
            html.Append("</table>");
        }

        // The symbols whose 1m starts late, with what is there instead
        if (lateStart.Count > 0)
        {
            html.Append($"<details class=\"sym\"><summary>{T("lateStart.summary", lateStart.Count)}</summary><p>{T("lateStart.explain")}</p>" +
                $"<table><tr><th>{T("lateStart.th.symbol")}</th><th>{T("lateStart.th.traded")}</th><th>{T("lateStart.th.first")}</th><th>{T("lateStart.th.instead")}</th></tr>");
            foreach (SymbolCheck s in lateStart)
                html.Append($"<tr data-s=\"{Html(s.Name.ToUpperInvariant())}\"><td>{Html(s.Name)}</td><td>{Local(s.TradedSince)}</td><td>{Local(s.First1m)}</td>" +
                    $"<td>{(s.InsteadOf1m != null ? T("lateStart.instead", s.InsteadOf1m, Local(s.InsteadOf1mFrom)) : T("lateStart.nothing"))}</td></tr>");
            html.Append("</table></details>");
        }

        // Left out
        if (check.LeftOut.Count > 0)
        {
            html.Append($"<details class=\"sym\"><summary>{T("leftOut.summary", check.LeftOut.Count)}</summary>" +
                $"<table><tr><th>{T("leftOut.th.symbol")}</th><th>{T("leftOut.th.instrument")}</th><th>{T("leftOut.th.first")}</th><th>{T("leftOut.th.last")}</th></tr>");
            foreach (LeftOutSymbol s in check.LeftOut)
                html.Append($"<tr data-s=\"{Html((s.Name ?? s.Instrument).ToUpperInvariant())}\"><td>{Html(s.Name ?? "-")}</td><td>{Html(s.Instrument)}</td><td>{Local(s.First1m)}</td><td>{Local(s.Last1m)}</td></tr>");
            html.Append("</table></details>");
        }

        // Every symbol
        html.Append($"<details class=\"sym\"><summary>{T("all.summary", check.Symbols.Count)}</summary>" +
            $"<table><tr><th>{T("all.th.symbol")}</th><th>{T("all.th.first")}</th><th>{T("all.th.last")}</th>" + Th("behind", "all.") + Th("intervals", "all.") +
            $"<th>{T("all.th.candles")}</th><th>{T("all.th.filled")}</th>" +
            (check.HasFundingHistory ? $"<th>{T("all.th.funding")}</th><th>{T("all.th.lastFunding")}</th>" : "") + "</tr>");
        foreach (SymbolCheck s in check.Symbols.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            IntervalCheck? oneMinute = s.Intervals.FirstOrDefault();
            int complete = s.Intervals.Count(i => i.Missing == 0);
            bool behind = s.LagMinutes > LagLimitMinutes;
            html.Append($"<tr data-s=\"{Html(s.Name.ToUpperInvariant())}\"><td>{Html(s.Name)}</td><td>{Local(s.First1m)}</td><td>{Local(s.Last1m)}</td>" +
                $"<td class=\"r\">{(s.Error != null ? "-" : Duration(s.LagMinutes))}</td>" +
                $"<td class=\"r{(s.Error == null && complete < s.Intervals.Count ? " bad" : "")}\">{(s.Error != null ? Html(s.Error) : $"{complete}/{s.Intervals.Count}")}</td>" +
                $"<td class=\"r\">{(oneMinute != null ? oneMinute.Count.ToString("N0", Nl) : "-")}</td><td class=\"r\">{N(s.Filled1m)}</td>" +
                (check.HasFundingHistory
                    ? $"<td class=\"r{((s.FundingCount ?? 0) == 0 ? " bad" : "")}\">{s.FundingCount ?? 0}</td><td>{Local(s.FundingLast)}</td>"
                    : "") + "</tr>");
        }
        html.Append("</table></details></details>");
    }


    // ───── Index ───────────────────────────────────────────────────────────────────────────────────

    private static string BuildIndex(string candleFolder)
    {
        string reportFolder = ReportFolder(candleFolder);
        List<string> names = PageNames(candleFolder);

        StringBuilder html = new();
        PageStart(html, T("index.title"));
        html.Append($"<h1>{Html(T("index.title"))}</h1>");
        html.Append($"<div class=\"explain\">{T("index.explain")}</div>");
        html.Append($"<table><tr><th>{T("index.th.day")}</th>" + Th("usable", "index.") + $"<th>{T("index.th.exchanges")}</th><th>{T("index.th.ok")}</th><th>{T("index.th.attention")}</th>" +
            $"<th>{T("index.th.checked")}</th><th>{T("index.th.complete")}</th>" + Th("missing", "index.") +
            $"<th>{T("index.th.behind")}</th><th>{T("index.th.log")}</th><th>{T("index.th.result")}</th></tr>");
        foreach (string name in names)
        {
            List<ExchangeCheck> checks = LoadDay(candleFolder, name);
            List<Verdict> verdicts = checks.Select(Judge).ToList();
            string page = name + ".html";
            bool hasPage = File.Exists(Path.Combine(reportFolder, page));
            LogInfo log = LogInfo.Read(Path.Combine(reportFolder, "logs", name + ".log"));
            //bool allOk = verdicts.Count > 0 && verdicts.All(v => !v.Attention) && log.Verdict != "ATTENTION";
            List<Usability> usability = HasUsability(name) ? JudgeUsability(candleFolder, name, checks) : [];
            bool allOk = verdicts.Count > 0 && verdicts.All(v => !v.Attention) && log.Verdict != "ATTENTION" && usability.All(u => u.Usable);
            string usable = usability.Count == 0 ? "-" : $"{usability.Count(u => u.Usable)}/{usability.Count}";
            string label = Html(PageLabel(name, checks)) + (ParseName(name).IsRun ? "" : $" <span class=\"muted\">{T("index.day")}</span>");
            string dayText = hasPage ? $"<a href=\"{page}\">{label}</a>" : label;
            html.Append($"<tr><td>{dayText}</td><td class=\"r{(usability.Any(u => !u.Usable) ? " bad" : "")}\">{usable}</td><td class=\"r\">{checks.Count}</td><td class=\"r\">{verdicts.Count(v => !v.Attention)}</td>" +
                $"<td class=\"r{(verdicts.Any(v => v.Attention) ? " bad" : "")}\">{verdicts.Count(v => v.Attention)}</td>" +
                $"<td class=\"r\">{N(verdicts.Sum(v => v.Checked))}</td><td class=\"r\">{N(verdicts.Sum(v => v.Complete))}</td>" +
                $"<td class=\"r\">{N(verdicts.Sum(v => v.Missing))}</td><td class=\"r\">{N(verdicts.Sum(v => v.Behind))}</td>" +
                $"<td>{Html(log.Verdict != null ? T("verdict." + log.Verdict) : "-")}</td><td>{Badge(allOk)}</td></tr>");
        }
        html.Append("</table>");
        if (names.Count == 0)
            html.Append($"<p class=\"muted\">{T("index.none")}</p>");
        PageEnd(html);
        return html.ToString();
    }


    // ───── The log of candle-sync-all ──────────────────────────────────────────────────────────────

    private sealed class LogInfo
    {
        public List<string> Summary = [];
        public List<string> Notable = [];
        public Dictionary<string, string> SummaryRows = new(StringComparer.OrdinalIgnoreCase);
        public string? Verdict;


        /// <summary>
        /// The Result column of a summary row: everything after the count of failed fetches, which can be
        /// more than one word ("NOT FINISHED", "skipped (another instance finished it at ...)")
        /// </summary>
        private static string ResultOfRow(string rest)
        {
            string[] words = rest.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int failed = Array.FindLastIndex(words, w => w.All(char.IsDigit));
            if (failed < 0 || failed == words.Length - 1)
                return words.LastOrDefault() ?? "";
            return string.Join(' ', words[(failed + 1)..]);
        }


        public static LogInfo Read(string? path)
        {
            LogInfo info = new();
            if (path == null || !File.Exists(path))
                return info;

            string[] lines;
            using (FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new(stream, Encoding.UTF8))
                lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

            // The last summary block (candle-sync-summary.ps1 appends it)
            int start = Array.FindLastIndex(lines, l => l.StartsWith(" SUMMARY: "));
            if (start >= 0)
            {
                info.Verdict = lines[start].Contains("ATTENTION") ? "ATTENTION" : "OK";
                bool rows = false;
                for (int i = Math.Max(0, start - 1); i < lines.Length; i++)
                {
                    string line = lines[i];
                    info.Summary.Add(line);
                    if (line.StartsWith(" Exchange "))
                    {
                        rows = true;
                        continue;
                    }
                    // " Binance Perpetual           517/517   00:14:42       0  ok": name in the first 24 characters
                    if (rows && line.Length > 25)
                        info.SummaryRows[line.Substring(1, 24).Trim()] = ResultOfRow(line[25..]);
                }
            }

            foreach (string line in lines)
            {
                if (line.Contains("FAILED") || line.Contains("ERROR") || line.Contains("SKIPPED") || line.Contains("skipped,") || line.Contains("ATTENTION"))
                {
                    if (!line.StartsWith(" SUMMARY: "))
                        info.Notable.Add(line);
                }
            }
            return info;
        }
    }


    // ───── Html helpers ────────────────────────────────────────────────────────────────────────────

    private static string Html(string text) => WebUtility.HtmlEncode(text);

    private static string Anchor(string text) => new(text.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());

    private static string Local(DateTime? utc)
        => utc.HasValue ? DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime().ToString("dd-MM-yyyy HH:mm", Nl) : "-";

    private static string Duration(long minutes)
    {
        if (minutes < 60)
            return T("duration.minutes", minutes);
        if (minutes < 48 * 60)
            return T("duration.hours", minutes / 60.0);
        return T("duration.days", minutes / 1440.0);
    }

    private static string Badge(bool ok) => ok ? $"<span class=\"ok\">{T("badge.ok")}</span>" : $"<span class=\"att\">{T("badge.attention")}</span>";

    /// <summary>A whole number with Dutch digit grouping</summary>
    private static string N(long value) => value.ToString("N0", Nl);

    /// <summary>
    /// A column header with its explanation as a tooltip: the text of "{prefix}th.{key}" and the tooltip of
    /// "{prefix}tip.{key}" (with <paramref name="tipArgs"/> filled in), so the meaning of a column never has
    /// to be guessed.
    /// </summary>
    private static string ThWith(string key, string prefix, params object?[] tipArgs)
        => $"<th title=\"{Html(T(prefix + "tip." + key, tipArgs))}\">{T(prefix + "th." + key)}</th>";

    private static string Th(string key, string prefix = "") => ThWith(key, prefix);

    private static string Th(string key, long tipArg) => ThWith(key, "", tipArg);


    private static void PageStart(StringBuilder html, string title)
    {
        html.Append("<!DOCTYPE html><html lang=\"nl\"><head><meta charset=\"utf-8\">" +
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            $"<title>{Html(title)}</title><style>" +
            "body{font-family:Segoe UI,Arial,sans-serif;font-size:15px;margin:24px;background:#fafafa;color:#222}" +
            "h1{font-size:24px}h2{font-size:20px;margin-top:32px}h3{font-size:16px}" +
            "table{border-collapse:collapse;margin:8px 0 16px;background:#fff}" +
            "th,td{border:1px solid #ddd;padding:5px 9px;text-align:left;vertical-align:top}th{background:#eef1f5}" +
            "td.r{text-align:right;white-space:nowrap}.bad{color:#b00020;font-weight:600}.good{color:#1b7f3b}.muted{color:#777}" +
            "th[title]{cursor:help;text-decoration:underline dotted}" +
            ".ok{background:#1b7f3b;color:#fff;padding:2px 8px;border-radius:4px;font-size:13px}" +
            ".att{background:#b00020;color:#fff;padding:2px 8px;border-radius:4px;font-size:13px}" +
            ".explain{background:#eef4fb;border-left:4px solid #3b73b9;padding:10px 14px;margin:12px 0;max-width:1100px}" +
            "details.ex{background:#fff;border:1px solid #ddd;border-radius:6px;padding:8px 14px;margin:10px 0}" +
            "details.ex>summary{font-size:17px;font-weight:600;cursor:pointer}details.sym>summary{cursor:pointer;margin:8px 0}" +
            "pre{background:#fff;border:1px solid #ddd;padding:10px;overflow-x:auto;font-size:13px}" +
            "#filter{font-size:15px;padding:5px 8px;width:260px}.nav a{text-decoration:none}" +
            "</style></head><body>");
    }


    private static void PageEnd(StringBuilder html)
    {
        html.Append($"<p class=\"muted\">{T("page.made", DateTime.Now.ToString("dd-MM-yyyy HH:mm", Nl))}</p></body></html>");
    }
}
