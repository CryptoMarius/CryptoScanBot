using System.Text.Json.Serialization;

namespace CryptoScanner.Emulator.Engine;

/// <summary>
/// Configuration for a single emulator run. Strategies, active intervals, trend filters and
/// every other tuning knob live in <c>GlobalData.Settings</c> (the regular scanner settings) —
/// the same JSON the live scanner uses. We just need to know over what period to
/// replay; the coins are always the whole exchange (<see cref="RunSymbols"/>, since 29-12-2026 without
/// a list here). The full settings snapshot at run start is captured separately in
/// <see cref="CryptoScanner.Core.Model.CryptoEmulatorRun.SettingsJson"/>, so it deliberately does NOT live here.
/// </summary>
public class EmulatorRunConfig
{
    /// <summary>Exchange to source candles from (display name, e.g. "Binance Spot").</summary>
    /// <remarks>
    /// Note 31-10-2026: the replay does not choose its exchange from this name, it always runs on the
    /// active exchange (GlobalData.ActiveExchange, from Setup). When the two differ, ReplayRunner logs
    /// it and stores the active exchange's name on the run (EmulatorDb.CorrectRunExchangeName).
    /// </remarks>
    public string ExchangeName { get; set; } = "";

    /// <summary>
    /// Inclusive UTC start of the replay window. Higher-interval candles are aggregated from
    /// the 1m driving interval; enough 1m history is loaded before this date to fill the
    /// longest indicator lookback on the longest active interval.
    /// <para>
    /// Correction 31-10-2026: nothing is aggregated any more. The candle fetch stores every interval
    /// and the replay hands the stored candles over as they close (ReplayRunner.SymbolReplay); the
    /// warmup loads the stored candles of every interval as well (IndicatorWarmup.WarmupDepth).
    /// </para>
    /// </summary>
    [JsonConverter(typeof(DateOnlyJsonConverter))]
    public DateTime FromDate { get; set; }

    /// <summary>Inclusive UTC end of the replay window.</summary>
    /// <remarks>
    /// Correction 31-10-2026: the end is EXCLUSIVE. The replay stops at 00:00 UTC of this date (the
    /// last base candle closes there), so the day ToDate itself is not replayed; the risk metrics and
    /// the candle sync count the same way. Kept like that on purpose: a period split as
    /// 01-01..01-04 and 01-04..01-07 joins up without a gap and without a day replayed twice.
    /// To include a day, set ToDate to the day after it.
    /// </remarks>
    [JsonConverter(typeof(DateOnlyJsonConverter))]
    public DateTime ToDate { get; set; }

    /// <summary>
    /// Free-form label so the operator can spot a run in the EmulatorRun table without
    /// reading the full settings snapshot. Optional.
    /// </summary>
    public string Description { get; set; } = "";

    /// <summary>
    /// The name of <see cref="Description"/> until 02-01-2027. Only read, never written: queue files, run
    /// configurations and stored runs from before that date say "Label". A Description in the same object wins.
    /// </summary>
    public string? Label
    {
        set
        {
            if (string.IsNullOrEmpty(Description))
                Description = value ?? "";
        }
    }

    /// <summary>
    /// The algorithm names last picked in the "Run algorithms..." / sweep selection dialog.
    /// Persisted so the dialog can restore the previous choice instead of defaulting to all
    /// selected every time. Empty means "no prior choice" — the dialog then selects everything.
    /// </summary>
    public List<string> SelectedAlgorithms { get; set; } = [];

    /// <summary>
    /// Base interval for the replay loop (e.g. "1m", "5m"). The emulator steps through
    /// candles of this resolution and synthesises higher timeframes from it. A larger base
    /// interval runs proportionally faster (5m → 5× fewer iterations) at the cost of less
    /// precise order-fill timing. Intervals below the base are unavailable during the run.
    /// Default is "1m" (full precision, identical to the live scanner).
    /// <para>
    /// Correction 31-10-2026: higher timeframes are not synthesised from the base any more, and the
    /// intervals below the base are not unavailable. The replay hands over the stored candles of
    /// EVERY interval at the moment they close (ReplayRunner.SymbolReplay.AdvanceTo), so 2m..10m
    /// keep up on a 15m run as well. The base interval only sets how often the analysis runs; the
    /// order handling drops to 1m whenever an open position can be moved (ReplayRunner.ProcessPerMinuteAsync).
    /// </para>
    /// <para>
    /// The run-config window stopped offering a choice here on 29-12-2026: every run it builds is
    /// pinned to "1m". The property stays, so an older file and a queue entry that still overrides it
    /// (<c>EmulatorQueueEntry.BaseInterval</c>) keep working.
    /// </para>
    /// </summary>
    public string BaseInterval { get; set; } = "1m";

    /// <summary>
    /// Paper-trading start capital for this run, per traded quote coin. The balances are wiped and
    /// handed out again at the start of every run, so two runs of the same period start with exactly
    /// the same amount of money and stay comparable. 0 falls back to PaperAssets.DefaultStartCapital.
    /// A filled Settings.Trading.PaperAssetDefaults overrules this amount altogether.
    /// Since 26-10-2026 it no longer does: the run always starts with this amount, see ReplayRunner.
    /// <para>
    /// Later on 26-10-2026 the field itself was retired: the start capital is the Default column of
    /// Paper assets (Settings.Trading.PaperAssetDefaults) and nothing else. It is only read from a
    /// file written before that, which RunConfigFile.Load translates into the default list once and
    /// then clears; null is never written. See <see cref="EmulatorStartCapital"/>.
    /// </para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? StartCapital { get; set; }

    /// <summary>
    /// Whether the paper balances constrain this run (Settings.Trading.UseAssetManagement for the
    /// duration of the run). On: an entry is paid out of the free balance and a position is only
    /// opened when the entry and its DCA levels fit, so the run can run out of money. Off: the
    /// balances are still booked - so the equity curve stays available - but nothing is refused for
    /// lack of money and every entry is the plain entry amount of the quote coin.
    /// <para>
    /// Retired on 26-10-2026 like <see cref="StartCapital"/>: the run follows the setting
    /// Settings.Trading.UseAssetManagement. Only read from an older file, which RunConfigFile.Load
    /// copies into the settings once and then clears.
    /// </para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UseAssetManagement { get; set; }

    /// <summary>
    /// Whether the trade half of every replayed minute (PositionMonitor.TradeCandleAsync: the entry,
    /// DCA and slot decisions) runs one symbol at a time in symbol order.
    /// <para>
    /// On (the default): identical runs give identical results. The trade half reads the free
    /// balance and the slots, and with all symbols of a minute in parallel the thread that happened
    /// to come first got the last slot or the last money (Session2 runs 49 and 71, 13-10-2026).
    /// Off: the whole pipeline of every symbol runs in parallel, as before 13-10-2026. Faster, and
    /// still repeatable as long as neither the money nor the slots run out during the run; once
    /// they do, the run is no longer repeatable.
    /// </para>
    /// <para>
    /// Asset management off does not make this redundant: it only takes the money out of the race,
    /// the slots (SlotsMaximalLong/Short) are still shared.
    /// </para>
    /// <para>
    /// Removed as a setting on 26-10-2026: a run is always serial, so it is always repeatable (see
    /// ReplayRunner.SerialTradeHalf). An older file that still has the field loads fine, the field is
    /// ignored and not written again.
    /// </para>
    /// </summary>
    //public bool SerialTradeHalf { get; set; } = true;

    /// <summary>
    /// Whether this run measures the market barometer while it replays.
    /// <para>
    /// On (the default) every replayed minute measures the barometer over the coins of the run, which
    /// fills the five barometer columns of every signal and position and makes a barometer condition
    /// mean something - without it such a condition is tested against a value that was never
    /// calculated. Off saves that time, and a run that has barometer conditions set then refuses to
    /// start rather than deciding silently.
    /// </para>
    /// <para>
    /// The run-config window has no checkbox for it: it is a knob for a queue entry
    /// (<c>"CalculateBarometer": false</c>) on a sweep where the time matters, and every other run
    /// gets the default.
    /// </para>
    /// </summary>
    public bool CalculateBarometer { get; set; } = true;

    /// <summary>
    /// Whether this run books the funding of the perpetuals on its open positions (FundingReplay).
    /// <para>
    /// Off by default since 25-11-2026. The settlements sit in the candle database every session of
    /// the data folder shares, and once they are fetched they would otherwise change every run of
    /// every strategy from that moment on, so no run would compare with the ones before it. A queue
    /// entry switches it on (<c>"Funding": true</c>) for a strategy where it matters, such as one that
    /// holds its positions for a week.
    /// </para>
    /// <para>
    /// Not written while off, so the configuration of a run without funding reads exactly as before
    /// the setting existed and the duplicate check still recognises the older runs. Like
    /// <see cref="CalculateBarometer"/> it has no checkbox in the run-config window.
    /// </para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BookFunding { get; set; }

    /// <summary>
    /// How far back a queue entry is compared against runs that already exist, in days. An entry
    /// whose configuration checksum matches one of them is recorded as a duplicate instead of being
    /// replayed - see <see cref="EmulatorRunFingerprint"/>.
    /// <para>
    /// The window is always at least "since the emulator was built", because an earlier run on the
    /// same build cannot produce a different answer. This number widens it beyond that, which is
    /// what makes the check useful in practice: the emulator is rebuilt often, and without it the
    /// first queue after every rebuild compares against nothing.
    /// </para>
    /// <para>
    /// The wider the window, the larger the chance that a run from before a code change is treated
    /// as the same measurement - runs 507 and 509 share their settings and produced +432.07 and
    /// +734.17. That is why a match is recorded rather than silently dropped: the row says which run
    /// it matched, and "Force": true on the queue entry replays it anyway. Fourteen days covers the
    /// current way of working (a series of experiments over a week or two). 0 = only since the
    /// build, negative = no check at all.
    /// </para>
    /// </summary>
    public int DuplicateCheckDays { get; set; } = 14;

    /// <summary>
    /// Column header text of the last user-chosen sort in the Results grid.
    /// Null/empty means default sort (StartedAt descending).
    /// </summary>
    public string? SortColumn { get; set; }

    /// <summary>True when the saved sort is descending.</summary>
    public bool SortDescending { get; set; }

    /// <summary>
    /// Set only on a row prepared by "Extend to…" for a run that still has its stored end-of-run state
    /// (database version 120, RunStateJson): the run to go on with, from where it left off, up to
    /// <see cref="ToDate"/> above. RunOnceAsync takes this run's row further in place.
    /// <para>
    /// "Extend to…" queues directly onto the extended run's OWN row (EmulatorDb.SavePreparedRun given
    /// that run's Id, 14-12-2026) - there never is a second row: its own numbers are simply overwritten
    /// once it runs again, same as any run that is re-measured. Null for a run extended WITHOUT stored
    /// state: there is nothing to go on from, so that case is an ordinary fresh replay on the same row,
    /// from the original run's own FromDate up to the new ToDate - RunOnceAsync needs no ExtendRunId for
    /// that, a plain reuseRunId is enough.
    /// </para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExtendRunId { get; set; }
}
