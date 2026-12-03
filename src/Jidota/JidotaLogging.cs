using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Formatting.Compact;
// Serilog has its own ILogger: the helpers below extend the Microsoft.Extensions.Logging one.
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Jidota;

/// <summary>Settings of the log files (ARCHITECTURE.md §10.1).</summary>
internal sealed class LoggingOptions
{
    /// <summary>
    /// The logs folder, <c>&lt;data&gt;/jidota/logs/</c>. Taken as a parameter until ticket 04 resolves
    /// the <c>&lt;data&gt;</c> folder.
    /// </summary>
    public required string Folder { get; init; }

    /// <summary>
    /// Lowest level written. <c>Information</c> by default, the Microsoft.Extensions.Logging
    /// default: the <c>Debug</c> lines (every CLI command run) are written when it is lowered.
    /// </summary>
    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;

    /// <summary>
    /// How many daily files to keep; <c>null</c> keeps every file. Log file retention is Not decided
    /// (§8.3): it stays a setting, so a limit can be set later without a code change.
    /// </summary>
    public int? RetainedFileCountLimit { get; init; }

    /// <summary>
    /// Length an untrusted value is cut to before it is logged (§9.2 "the value is logged
    /// truncated"); see <see cref="UntrustedValue.Truncate"/>. The architecture gives no length:
    /// 200 characters shows the start of a ticket value without copying a ticket body into the log.
    /// </summary>
    public int UntrustedValueMaxLength { get; init; } = 200;
}

/// <summary>
/// The one logging setup of jidota: Microsoft.Extensions.Logging with Serilog as its only provider,
/// compact JSON, one file per day in the logs folder (ARCHITECTURE.md §2.2, §10.1). Modules log
/// through <c>ILogger&lt;T&gt;</c> and follow these rules:
/// <list type="table">
/// <item><term>Information</term><description>poll done (tickets seen, started), each transition,
/// each human action, each Status write, pause and resume</description></item>
/// <item><term>Warning</term><description>retried CLI call, Status restored after a manual change,
/// ticket ignored and why</description></item>
/// <item><term>Error</term><description>failed CLI call after retries, run ended other than
/// <c>finished</c></description></item>
/// <item><term>Debug</term><description>the CLI commands run, arguments only, never their output
/// (<see cref="LogCommand"/>)</description></item>
/// </list>
/// Never logged: secrets, the output of agent runs (it is in <c>run_lines</c>), ticket bodies. An
/// untrusted value goes through <see cref="UntrustedValue.Truncate"/> first.
/// There is no tracing system (§10.2): <c>job_id</c>, <c>run_id</c> and <c>session_id</c>, added by
/// <see cref="BeginJobScope"/> and <see cref="BeginRunScope{TRunId}"/>, are the correlation.
/// </summary>
internal static class JidotaLogging
{
    /// <summary>File name before the date Serilog inserts: <c>jidota-20261203.json</c>.</summary>
    public const string FileNamePattern = "jidota-.json";

    /// <summary>
    /// Makes Serilog the only provider: the console and debug providers of the generic host are
    /// removed, so nothing is logged to the terminal (§9.3).
    /// </summary>
    public static ILoggingBuilder AddJidotaLogging(this ILoggingBuilder builder, LoggingOptions options)
    {
        builder.ClearProviders();
        // AddSerilog lets every level through to Serilog: the minimum level is applied there.
        builder.AddSerilog(CreateSerilogLogger(options), dispose: true);
        builder.Services.AddSingleton(options);
        return builder;
    }

    /// <summary>For the commands that do not build the host (e.g. <c>jidota init</c>, the ported scripts).</summary>
    public static ILoggerFactory CreateLoggerFactory(LoggingOptions options) =>
        LoggerFactory.Create(builder => builder.AddJidotaLogging(options));

    private static Serilog.Core.Logger CreateSerilogLogger(LoggingOptions options) =>
        new LoggerConfiguration()
            .MinimumLevel.Is(ToSerilogLevel(options.MinimumLevel))
            .WriteTo.File(
                new CompactJsonFormatter(),
                Path.Combine(options.Folder, FileNamePattern),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: options.RetainedFileCountLimit)
            .CreateLogger();

    private static Serilog.Events.LogEventLevel ToSerilogLevel(LogLevel level) => level switch
    {
        LogLevel.Trace => Serilog.Events.LogEventLevel.Verbose,
        LogLevel.Debug => Serilog.Events.LogEventLevel.Debug,
        LogLevel.Information => Serilog.Events.LogEventLevel.Information,
        LogLevel.Warning => Serilog.Events.LogEventLevel.Warning,
        LogLevel.Error => Serilog.Events.LogEventLevel.Error,
        // Critical and None: only the most severe lines.
        _ => Serilog.Events.LogEventLevel.Fatal,
    };

    /// <summary>Every line written inside the scope carries <c>job_id</c>.</summary>
    public static IDisposable? BeginJobScope(this ILogger logger, string jobId) =>
        logger.BeginScope(new Dictionary<string, object> { ["job_id"] = jobId });

    /// <summary>
    /// Every line written inside the scope carries <c>job_id</c>, <c>run_id</c> and <c>session_id</c>.
    /// The job id is repeated so a run line has it even outside a job scope. The run id keeps the type
    /// of the <c>agent_runs</c> key, which ticket 11 defines.
    /// </summary>
    public static IDisposable? BeginRunScope<TRunId>(
        this ILogger logger, string jobId, TRunId runId, string sessionId)
        where TRunId : notnull =>
        logger.BeginScope(new Dictionary<string, object>
        {
            ["job_id"] = jobId,
            ["run_id"] = runId,
            ["session_id"] = sessionId,
        });

    /// <summary>
    /// The <c>Debug</c> line of a CLI command run (ticket 07): the executable and its arguments only.
    /// It takes no output by design: stdout and stderr never reach the log (§10.1), and the output of
    /// agent runs is in <c>run_lines</c>.
    /// </summary>
    public static void LogCommand(
        this ILogger logger, string fileName, IReadOnlyList<string> arguments)
    {
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Run {command} {arguments}", fileName, arguments);
    }
}

/// <summary>Cuts an untrusted value before it is logged (§9.2).</summary>
internal static class UntrustedValue
{
    /// <summary>Marks a value that was cut.</summary>
    public const string Ellipsis = "…";

    /// <summary>
    /// Returns <paramref name="value"/> unchanged when it fits, otherwise its start followed by
    /// <see cref="Ellipsis"/>, <paramref name="maxLength"/> characters in all; <c>null</c> gives an
    /// empty string. A surrogate pair is never split.
    /// </summary>
    public static string Truncate(string? value, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, Ellipsis.Length + 1);
        if (value is null)
            return "";
        if (value.Length <= maxLength)
            return value;

        var keep = maxLength - Ellipsis.Length;
        if (char.IsHighSurrogate(value[keep - 1]))
            keep--;
        return string.Concat(value.AsSpan(0, keep), Ellipsis);
    }
}
