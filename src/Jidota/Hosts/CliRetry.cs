using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;

namespace Jidota.Hosts;

/// <summary>How a CLI call failed, after its retries (ARCHITECTURE.md §7.1).</summary>
internal enum CliFailureKind
{
    /// <summary>Network error, timeout, HTTP 5xx, rate limit: retried, then the caller decides.</summary>
    Transient,

    /// <summary>HTTP 401 or 403: never retried, access does not come back by retrying.</summary>
    AccessDenied,

    /// <summary>HTTP 404: never retried.</summary>
    NotFound,

    /// <summary>Any other non-zero exit: not retried.</summary>
    Failed,
}

/// <summary>The typed failure and its message; what to do next is the caller's (poll skipped, needs-human…).</summary>
internal sealed record CliFailure(CliFailureKind Kind, string Message);

/// <summary>A host call that failed after its retries, thrown by host methods that return a value (ticket 09).</summary>
internal sealed class CliFailureException(CliFailure failure) : Exception(failure.Message)
{
    public CliFailure Failure { get; } = failure;
}

/// <summary>The result of a command that succeeded, or its failure.</summary>
internal sealed record CliOutcome(ProcessResult Result, CliFailure? Failure)
{
    public bool Succeeded => Failure is null;
}

/// <summary>One row of <see cref="CliErrors.Table"/>: a pattern of a CLI's standard error and what it means.</summary>
internal sealed record CliErrorPattern(string Name, CliFailureKind Kind, Regex Pattern);

/// <summary>
/// Classifies a failed command from its standard error. The architecture does not say how a CLI
/// shows a 5xx or a 401 (ticket 07), so the patterns of <c>gh</c>, <c>az</c> and <c>git</c> are in this
/// one table; each row has a recorded sample in <c>tests/Jidota.Tests/Fixtures/cli-errors/</c> (its
/// README says how they were recorded). Rows are tried in order; no match is <see cref="CliFailureKind.Failed"/>.
/// </summary>
/// <remarks>
/// <c>az</c> shows the HTTP code only when the response has no message: with the JSON error body
/// Azure DevOps sends, it prints the server's message alone (<c>ERROR: TF401019: …</c>), which no row
/// can type. Such a failure is <see cref="CliFailureKind.Failed"/>, which is not retried either, as
/// 401, 403 and 404 are not: only its kind is less precise. <c>az</c> retries a 5xx itself before
/// failing (<c>too many 502 error responses</c>), and the retry here comes on top.
/// </remarks>
internal static class CliErrors
{
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    public static readonly IReadOnlyList<CliErrorPattern> Table =
    [
        // GitHub answers a rate limit with HTTP 403 or 429: these rows come before the 403 ones.
        new("rate limit", CliFailureKind.Transient, new(@"\brate limit\b", Options | RegexOptions.IgnoreCase)),
        new("http 429", CliFailureKind.Transient, new(@"\(HTTP 429\)|Operation returned a 429 status code|returned error: 429\b", Options)),

        new("gh http 5xx", CliFailureKind.Transient, new(@"\(HTTP 5\d\d\)", Options)),
        new("az http 5xx", CliFailureKind.Transient, new(@"too many 5\d\d error responses", Options)),
        new("git http 5xx", CliFailureKind.Transient, new(@"The requested URL returned error: 5\d\d\b", Options)),

        new("gh http 401 403", CliFailureKind.AccessDenied, new(@"\(HTTP 40[13]\)", Options)),
        new("az http 401", CliFailureKind.AccessDenied, new(@"The requested resource requires user authentication", Options)),
        new("az http 403", CliFailureKind.AccessDenied, new(@"Operation returned a 40[13] status code", Options)),
        new("git http 401", CliFailureKind.AccessDenied, new(@"fatal: Authentication failed for ", Options)),
        new("git http 403", CliFailureKind.AccessDenied, new(@"The requested URL returned error: 40[13]\b", Options)),
        new("git ssh denied", CliFailureKind.AccessDenied, new(@"Permission denied \(publickey", Options)),

        new("gh http 404", CliFailureKind.NotFound, new(@"\(HTTP 404\)", Options)),
        new("gh graphql not found", CliFailureKind.NotFound, new(@"GraphQL: Could not resolve to an? ", Options)),
        new("az http 404", CliFailureKind.NotFound, new(@"Operation returned a 404 status code", Options)),
        new("git http 404", CliFailureKind.NotFound, new(@"fatal: repository '[^']*' not found", Options)),

        new("gh network", CliFailureKind.Transient, new(@"\berror connecting to |: dial tcp ", Options)),
        new("az network", CliFailureKind.Transient, new(@"\bConnectionError: ", Options)),
        new("git network", CliFailureKind.Transient, new(@"Could not resolve host: |Could not connect to server|ssh: Could not resolve hostname ", Options)),
    ];

    /// <summary><c>null</c> when the command succeeded; a command killed on its timeout is transient.</summary>
    public static CliFailureKind? Classify(ProcessResult result)
    {
        if (result.TimedOut)
            return CliFailureKind.Transient;
        if (result.ExitCode == 0)
            return null;
        return Match(result.Stderr)?.Kind ?? CliFailureKind.Failed;
    }

    /// <summary>The first row whose pattern is in <paramref name="stderr"/>.</summary>
    public static CliErrorPattern? Match(string stderr) => Table.FirstOrDefault(row => row.Pattern.IsMatch(stderr));

    public static string Message(ProcessResult result) =>
        result.TimedOut ? "timed out"
        : result.Stderr.Trim() is { Length: > 0 } stderr ? stderr
        : $"exit code {result.ExitCode}";
}

/// <summary>Attempts and delays of <see cref="CliRetry"/>.</summary>
internal sealed record CliRetryOptions
{
    /// <summary>3 attempts (§7.1).</summary>
    public int Attempts { get; init; } = 3;

    /// <summary>
    /// The architecture says "increasing delay" with no value: 1 s, then 2 s (exponential), enough
    /// for a brief network or 5xx blip without holding a poll for long.
    /// </summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// The retry policy of §7.1, applied by the host methods that make network calls (tickets 08–10):
/// transient failures get <see cref="CliRetryOptions.Attempts"/> attempts with an increasing delay;
/// 401, 403, 404 and other failures are returned at once.
/// </summary>
internal sealed class CliRetry
{
    private readonly IProcessRunner _runner;
    private readonly ResiliencePipeline<ProcessResult> _pipeline;

    public CliRetry(IProcessRunner runner, ILogger<CliRetry> logger, CliRetryOptions options)
    {
        _runner = runner;
        _pipeline = new ResiliencePipelineBuilder<ProcessResult>()
            .AddRetry(new RetryStrategyOptions<ProcessResult>
            {
                MaxRetryAttempts = options.Attempts - 1,
                Delay = options.BaseDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = false,
                // Only results are retried: an exception (executable missing) is not a network failure.
                ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Result is { } result && CliErrors.Classify(result) == CliFailureKind.Transient),
                OnRetry = args =>
                {
                    // §10.1: a retried CLI call is a Warning; the command name only, never its output.
                    logger.LogWarning("Retrying {command} (attempt {attempt} of {attempts}) after a transient failure",
                        args.Context.Properties.GetValue(CommandKey, "?"), args.AttemptNumber + 2, options.Attempts);
                    return ValueTask.CompletedTask;
                },
            })
            .Build();
    }

    private static readonly ResiliencePropertyKey<string> CommandKey = new("jidota.command");

    /// <summary>
    /// One attempt, classified as <see cref="RunAsync"/> classifies it: for a call that must not be made twice, such as
    /// creating an issue, where a 5xx or a timeout may come after GitHub created it (ticket 38).
    /// </summary>
    public async Task<CliOutcome> RunOnceAsync(ProcessRequest request, CancellationToken cancellationToken = default)
    {
        var result = await _runner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        return CliErrors.Classify(result) is { } kind
            ? new CliOutcome(result, new CliFailure(kind, CliErrors.Message(result)))
            : new CliOutcome(result, null);
    }

    public async Task<CliOutcome> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
    {
        var context = ResilienceContextPool.Shared.Get(cancellationToken);
        context.Properties.Set(CommandKey, request.FileName);
        try
        {
            var result = await _pipeline.ExecuteAsync(
                static (ctx, state) => new ValueTask<ProcessResult>(state.Runner.RunAsync(state.Request, ctx.CancellationToken)),
                context,
                (Runner: _runner, Request: request)).ConfigureAwait(false);

            return CliErrors.Classify(result) is { } kind
                ? new CliOutcome(result, new CliFailure(kind, CliErrors.Message(result)))
                : new CliOutcome(result, null);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }
}
