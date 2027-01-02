using CryptoScanner.Core.Const;

using NLog;

namespace CryptoScanner.Core.Core;

public class ScannerLog
{
    // The global logger class
    public static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// One line for an exception that reached a global handler, carrying the facts that make a log
    /// somebody sends in actually usable.
    ///
    /// "Global Thread Exception" on its own answered none of the first questions. Four handlers wrote
    /// that same name - the unobserved task exception of the task scheduler, the unhandled exception
    /// of the UI dispatcher, and the one of the AppDomain, in both user interfaces - so which of them
    /// fired was not in the log at all. And the message shown was the OUTER exception while the reason
    /// sits in the innermost one: on the night of 22/23-08-2026 the line read "IOException: Unable to
    /// read data from the transport connection", where the point was SocketException 995
    /// (OperationAborted), a socket closed while a read was still pending during the hourly
    /// subscription rebuild. Neither the socket code nor the handler nor the exchange was visible.
    ///
    /// The full stacktrace still follows on the next line; NLog appends it through ${onexception}.
    /// </summary>
    /// <param name="exception">The exception as the handler received it, aggregate and all.</param>
    /// <param name="source">Which handler fired, for example "unobserved task".</param>
    public static void LogGlobalException(Exception exception, string source)
    {
        // An unobserved task exception always arrives wrapped in an AggregateException, and sometimes
        // more than one level deep. Walk to the bottom: the innermost exception is the one that says
        // what actually happened.
        Exception innermost = exception;
        List<string> chain = [];
        while (true)
        {
            chain.Add(innermost.GetType().Name);
            Exception? next = innermost is AggregateException aggregate
                ? aggregate.InnerExceptions.FirstOrDefault()
                : innermost.InnerException;
            if (next is null)
                break;
            innermost = next;
        }

        List<string> parts = [$"source={source}"];
        if (GlobalData.ActiveExchange?.Name is string exchangeName)
            parts.Add($"exchange={exchangeName}");
        parts.Add($"chain={string.Join(" -> ", chain)}");
        parts.Add($"reason={innermost.Message}");
        // The socket code is what identifies these: 995 (OperationAborted) is a read cancelled because
        // the socket was being closed, which is a teardown race and not a broken connection. Naming it
        // separates that case from a genuine ConnectionReset without having to read the prose.
        if (innermost is System.Net.Sockets.SocketException socketException)
            parts.Add($"socket={socketException.SocketErrorCode} ({socketException.ErrorCode})");
        if (innermost.TargetSite is not null)
            parts.Add($"at={innermost.TargetSite.DeclaringType?.Name}.{innermost.TargetSite.Name}");

        // OperationAborted is a read that was cancelled because the socket was being closed. That is a
        // race inside the reconnect of the exchange library and not something of ours that broke: on
        // 26-08-2026 all six of these (BitMart Perpetual four, Bitvavo Spot two) followed a
        // "connection lost" that was restored within three seconds, and neither exchange missed a
        // single minute of candles. The task belongs to the socket client of the package, so there is
        // no await of ours to put it behind - this handler IS where we get to see it.
        //
        // It stays in the normal log at warning level, so a count that suddenly multiplies is still
        // visible, but it leaves the error log - that file is the list which decides whether a night
        // was good. Deliberately narrow: only OperationAborted. A ConnectionReset or a timeout still
        // counts as an error, because those are not the teardown race.
        bool isTeardownRace = innermost is System.Net.Sockets.SocketException
        {
            SocketErrorCode: System.Net.Sockets.SocketError.OperationAborted
        };

        string message = "Global Thread Exception " + string.Join(", ", parts);
        if (isTeardownRace)
            Logger.Warn(exception, message);
        else
            Logger.Error(exception, message);
    }

    // ${onexception} appends the full exception (incl. stacktrace) only on calls like Logger.Error(ex, "...") -
    // without it, every Logger.Error(exception, ...) call in the codebase silently drops the stacktrace.
    private const string ScannerLogLayout = "${longdate}|${level:uppercase=true}|${logger}|${message}${onexception:${newline}${exception:format=ToString}}";
    private const string EmulatorLogLayout = "${simtime}|${level:uppercase=true}|${logger}|${message}${onexception:${newline}${exception:format=ToString}}";

    /// <summary>
    /// When true, log lines use the simulated candle time instead of the wall-clock.
    /// Set this before calling <see cref="InitializeLogging"/>.
    /// </summary>
    private static bool UseSimulatedTime { get; set; }

    /// <summary>
    /// When false (default), per-run Trace log files are NOT created during emulator runs.
    /// Set to true before a run to capture Trace-level detail (~300+ MB per run).
    /// </summary>
    public static bool EnableRunTraceLog { get; set; }
    private static string LogLayout => UseSimulatedTime ? EmulatorLogLayout : ScannerLogLayout;

    static private NLog.Targets.Target CreateTarget(string name, string extra)
    {
        string logName = GlobalData.LogName == "" ? Constants.AppName : GlobalData.LogName;
        string filename = Path.Combine(GlobalData.AppDataFolder, "Log", logName);

        // Inner synchronous file target (the actual writer).
        var fileTarget = new NLog.Targets.FileTarget
        {
            Name = name + "_file",
            KeepFileOpen = true,
            MaxArchiveDays = 7,
            FileName = filename + extra + ".log",
            ArchiveEvery = NLog.Targets.FileArchivePeriod.Day,
            ArchiveFileName = filename + " {#}" + extra + ".log",
            ArchiveSuffixFormat = @"_{1:yyyyMMdd}",
            Layout = LogLayout,
        };

        // Wrap in async so Logger.Info() on the run thread never blocks on disk I/O.
        // Queue size 50000 is far above the typical run's log volume; Block prevents line loss.
        return new NLog.Targets.Wrappers.AsyncTargetWrapper(fileTarget, 50000, NLog.Targets.Wrappers.AsyncTargetWrapperOverflowAction.Block)
        {
            Name = name,
        };
    }

    // The shared trace target/rule created by InitializeLogging (DEBUG builds only).
    // StartRunLog detaches it so the global Trace.log does not grow during emulator runs
    // (per-run trace files capture the same data); StopRunLog reattaches it.
    private static NLog.Targets.Target? sharedTraceTarget = null;
    private static NLog.Config.LoggingRule? sharedTraceRule = null;

    // The dynamically attached per-run target/rule (emulator). Held so StopRunLog can detach the
    // exact same instances it added; null when no run log is active.
    // Stored as the outer AsyncTargetWrapper so config.RemoveTarget uses the right name.
    private static NLog.Targets.Target? runFileTarget;
    private static NLog.Config.LoggingRule? runLoggingRule;

    // The per-run trace target/rule. The shared "* at Trace" trace target (see InitializeLogging)
    // grows without bound across every run; this splits the Trace-level detail per run into its own
    // "<base> Run <id> Trace.log" so a single backtest stays readable. Unlike the shared trace target
    // it is NOT gated on DEBUG, so it also works when the emulator runs in Release.
    private static NLog.Targets.Target? runTraceTarget;
    private static NLog.Config.LoggingRule? runTraceRule;

    /// <summary>
    /// Attaches a dedicated log file for a single emulator run, named after its run id
    /// (e.g. "&lt;base&gt; Run 42.log") in the same Log folder as the default/error/trace targets.
    /// While active every Info-or-above line is ALSO written to this file, on top of the regular
    /// targets, so each run keeps its own isolated, reproducible log. Reapplying the configuration
    /// is how NLog picks up the new target/rule at runtime. Pair with <see cref="StopRunLog"/>.
    /// </summary>
    public static void StartRunLog(int runId)
    {
        if (LogManager.Configuration == null)
            return;

        // Defensive: if a previous run log somehow stayed attached, detach it before adding a new one.
        StopRunLog();

        string logName = GlobalData.LogName == "" ? Constants.AppName : GlobalData.LogName;
        string filename = Path.Combine(GlobalData.AppDataFolder, "Log", $"{logName} Run {runId}.log");

        var innerTarget = new NLog.Targets.FileTarget
        {
            Name = $"run-{runId}_file",
            KeepFileOpen = true,
            // Per-run log files are kept, never deleted: run ids auto-increment and are unique, so each
            // run gets its own file. (After a DB reset the ids restart at 1; NLog then appends to the
            // existing "Run 1.log" rather than deleting it, so earlier content is preserved.)
            FileName = filename,
            Layout = LogLayout,
        };

        // Async wrapper so Logger.Info() on the TickRunner thread never blocks on disk I/O.
        runFileTarget = new NLog.Targets.Wrappers.AsyncTargetWrapper(innerTarget, 50000, NLog.Targets.Wrappers.AsyncTargetWrapperOverflowAction.Block)
        {
            Name = $"run-{runId}",
        };

        var config = LogManager.Configuration;
        config.AddTarget(runFileTarget);
        runLoggingRule = new NLog.Config.LoggingRule("*", LogLevel.Info, runFileTarget);
        config.LoggingRules.Add(runLoggingRule);

        if (EnableRunTraceLog)
        {
            // Split the (otherwise ever-growing) trace log per run as well: a dedicated Trace-level file
            // for this run only, named with the run id exactly like the Info file above. Every
            // Trace-or-above line is written here. Not gated on DEBUG, so it also works in Release.
            string traceFilename = Path.Combine(GlobalData.AppDataFolder, "Log", $"{logName} Run {runId} Trace.log");

            var innerTraceTarget = new NLog.Targets.FileTarget
            {
                Name = $"run-{runId}-trace_file",
                KeepFileOpen = true,
                FileName = traceFilename,
                Layout = LogLayout,
            };

            runTraceTarget = new NLog.Targets.Wrappers.AsyncTargetWrapper(innerTraceTarget, 50000, NLog.Targets.Wrappers.AsyncTargetWrapperOverflowAction.Block)
            {
                Name = $"run-{runId}-trace",
            };

            config.AddTarget(runTraceTarget);
            runTraceRule = new NLog.Config.LoggingRule("*", LogLevel.Trace, runTraceTarget);
            config.LoggingRules.Add(runTraceRule);
        }

        // Detach the shared trace target so the global Trace.log does not grow during emulator runs.
        if (sharedTraceRule != null)
            config.LoggingRules.Remove(sharedTraceRule);
        if (sharedTraceTarget != null)
            config.RemoveTarget(sharedTraceTarget.Name);

        LogManager.Configuration = config;
    }

    /// <summary>
    /// Detaches the per-run log file attached by <see cref="StartRunLog"/> (flushing it as part of
    /// the configuration reapply) and forgets it. No-op when no run log is active.
    /// </summary>
    public static void StopRunLog()
    {
        if (LogManager.Configuration == null || runLoggingRule == null)
            return;

        var config = LogManager.Configuration;
        config.LoggingRules.Remove(runLoggingRule);
        if (runFileTarget != null)
            config.RemoveTarget(runFileTarget.Name);

        if (runTraceRule != null)
            config.LoggingRules.Remove(runTraceRule);
        if (runTraceTarget != null)
            config.RemoveTarget(runTraceTarget.Name);

        // Reattach the shared trace target so the scanner keeps writing to the global Trace.log.
        if (sharedTraceTarget != null && sharedTraceRule != null)
        {
            config.AddTarget(sharedTraceTarget);
            config.LoggingRules.Add(sharedTraceRule);
        }

        LogManager.Configuration = config;

        runFileTarget = null;
        runLoggingRule = null;
        runTraceTarget = null;
        runTraceRule = null;
    }

    /// <summary>
    /// Whether the emulator is replaying candles right now, so its log lines get the simulated candle
    /// time. ReplayRunner switches it on when it sets the clock and off when the replay ends. Outside a
    /// replay nothing moves the emulator clock: everything that was logged between two runs got the time
    /// the last run finished, so a queue file that was picked up minutes late could not be seen in the log
    /// (01-01-2027).
    /// </summary>
    public static volatile bool ReplayActive;


    /// <summary>The time of a log line of the emulator (UTC): simulated during a replay, otherwise the real time.</summary>
    internal static DateTime EmulatorLogTime() => ReplayActive ? GlobalData.Clock.UtcNow : DateTime.UtcNow;


    public static void InitializeLogging(bool fromEmulator)
    {
        UseSimulatedTime = fromEmulator;
        // ${simtime} renders GlobalData.Clock's current time. The scanner never uses it (its layout
        // uses ${longdate} only), but the emulator's layout replaces ${longdate} with ${simtime} so
        // log lines show the simulated candle time instead of the wall-clock.
        // Only during a replay since 01-01-2027; between two runs it is the real time (UTC), see ReplayActive.
        //LogManager.Setup().SetupExtensions(ext =>
        //    ext.RegisterLayoutRenderer("simtime", _ => GlobalData.Clock.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.ffff")));
        LogManager.Setup().SetupExtensions(ext =>
            ext.RegisterLayoutRenderer("simtime", _ => EmulatorLogTime().ToString("yyyy-MM-dd HH:mm:ss.ffff")));

        // Create configuration object
        var config = new NLog.Config.LoggingConfiguration();

        var fileTarget = CreateTarget("default", "");
        var rule = new NLog.Config.LoggingRule("*", LogLevel.Info, fileTarget);
        config.LoggingRules.Add(rule);

        fileTarget = CreateTarget("errors", " Error");
        rule = new NLog.Config.LoggingRule("*", LogLevel.Error, fileTarget);
        config.LoggingRules.Add(rule);

#if DEBUG
        // Shared trace target for the live scanner. During emulator runs StartRunLog detaches
        // this (per-run trace files capture the same data); StopRunLog reattaches it.
        sharedTraceTarget = CreateTarget("trace", " Trace");
        sharedTraceRule = new NLog.Config.LoggingRule("*", LogLevel.Trace, sharedTraceTarget);
        config.LoggingRules.Add(sharedTraceRule);

        //fileTarget = CreateTarget("debug", " Debug");
        //rule = new NLog.Config.LoggingRule("*", LogLevel.Debug, fileTarget);
        //config.LoggingRules.Add(rule);
#endif

        LogManager.Configuration = config;
    }
}
