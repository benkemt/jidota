using System.Text.Json;
using Jidota.Data;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Recording;

/// <summary>A permission denied during a run: the tool and its input (masked JSON text).</summary>
internal sealed record PermissionDenial(string ToolName, string ToolInput);

/// <summary>
/// A <c>rate_limit_event</c> (ticket 28): <c>allowed</c>, <c>allowed_warning</c> or <c>rejected</c>. In
/// <see cref="RecordedRun"/>, the last of the run, a <c>rejected</c> one being kept over any later event; each one is
/// also given to <see cref="RunRecording.OnRateLimit"/> as it is read.
/// </summary>
/// <param name="Utilization">Only when it is at the top of <c>rate_limit_info</c>, where the reference documents it
/// (<c>Fixtures/stream-json/README.md</c>, answer 1).</param>
internal sealed record RateLimit(string Status, DateTimeOffset? ResetsAt, double? Utilization);

/// <summary>What a closed run gives the job loop (tickets 18, 23, 28).</summary>
/// <param name="EndStatus">As stored in <c>agent_runs</c>.</param>
/// <param name="HasResult">Whether a <c>result</c> line was read.</param>
/// <param name="IsError"><c>is_error</c> of <c>result</c>; <c>null</c> without one.</param>
/// <param name="Subtype"><c>subtype</c> of <c>result</c>; <c>null</c> without one.</param>
/// <param name="PermissionDenials">From <c>permission_denials</c> of <c>result</c>, which is authoritative; without a
/// <c>result</c>, from the <c>system</c> / <c>permission_denied</c> lines (best effort).</param>
/// <param name="SessionStarted">Whether a <c>system</c> / <c>init</c> line was read: a run without one never started its
/// session (a <c>--resume</c> of a session that cannot be resumed, ticket 23).</param>
internal sealed record RecordedRun(
    RunEndStatus EndStatus,
    bool HasResult,
    bool? IsError,
    string? Subtype,
    IReadOnlyList<PermissionDenial> PermissionDenials,
    RateLimit? RateLimit,
    bool SessionStarted = false);

/// <summary>
/// Records one agent run from the standard output of <c>claude -p --output-format stream-json --verbose</c>
/// (ARCHITECTURE.md §4 <c>Recording/</c>, §5, ticket 15). <c>Recording/</c> is the only writer of runs,
/// tool calls and raw lines, and masks before writing (Invariant 7).
/// </summary>
internal sealed class RunRecorder(JidotaDatabase database, ISecretMasker masker, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Starts recording the run <paramref name="runId"/>, whose <c>agent_runs</c> row exists (Invariant 3).</summary>
    /// <param name="onRateLimit">Called with every <c>rate_limit_event</c> read (<see cref="RunRecording.OnRateLimit"/>).</param>
    public RunRecording Start(long runId, Action<RateLimit>? onRateLimit = null) =>
        new(runId, database, masker, _clock) { OnRateLimit = onRateLimit };

    /// <summary>
    /// Closes every run still <c>running</c> in the database (ARCHITECTURE.md §7.3, step 1; ticket 30): read at the start of
    /// the instance, before any run starts, such a run has no process left: jidota stopped during it (a crash, a kill, a
    /// reboot). It ends <c>crashed</c>, with no cost and the tokens counted up to its last message (§5), read back from its
    /// stored lines, as are its session and model.
    /// </summary>
    /// <returns>The runs closed, with their job, agent and round.</returns>
    public async Task<IReadOnlyList<AgentRun>> CloseOrphanedRunsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = database.CreateContext();
        var runs = await db.AgentRuns.Where(r => r.EndStatus == RunEndStatus.Running).OrderBy(r => r.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var run in runs)
        {
            var lines = await db.RunLines.AsNoTracking().Where(l => l.RunId == run.Id).OrderBy(l => l.Order).Select(l => l.Line)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var read = RunRecording.ReadBack(lines);
            if (read.SessionId is { } sessionId)
                run.SessionId = sessionId;
            run.Model = read.Model ?? run.Model;
            (run.InputTokens, run.OutputTokens, run.CacheCreationTokens, run.CacheReadTokens) = read.Tokens;
            run.TotalCostUsd = null;
            run.EndStatus = RunEndStatus.Crashed;
            run.EndedAt = _clock.GetUtcNow();
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return runs;
    }

    /// <summary>Records every line of <paramref name="stdout"/> as it is read, then closes the run.</summary>
    public async Task<RecordedRun> RecordAsync(long runId, TextReader stdout, CancellationToken cancellationToken = default)
    {
        var recording = Start(runId);
        while (await stdout.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            await recording.AppendAsync(line, cancellationToken).ConfigureAwait(false);
        return await recording.CloseAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// One run being recorded: <see cref="AppendAsync"/> for each line in the order it arrives, then
/// <see cref="CloseAsync"/> once. Not thread-safe: one reader feeds it.
/// </summary>
internal sealed class RunRecording
{
    /// <summary>The <c>result</c> subtype of a run stopped by <c>--max-budget-usd</c> (<c>budget.jsonl</c> line 18).</summary>
    public const string BudgetSubtype = "error_max_budget_usd";

    /// <summary>
    /// The <c>error</c> of an <c>assistant</c> line when the API refused the credentials (Agent SDK
    /// <c>SDKAssistantMessage.error</c>; <c>auth.jsonl</c> line 6, HTTP 401).
    /// </summary>
    public const string AuthenticationFailed = "authentication_failed";

    private readonly long _runId;
    private readonly JidotaDatabase _database;
    private readonly ISecretMasker _masker;
    private readonly TimeProvider _clock;

    private int _lineOrder;
    private int _toolOrder;
    private readonly Dictionary<string, long> _openToolCalls = new(StringComparer.Ordinal);

    // Tool calls added by the line being saved, with their tool_use_id: their database id is known once saved.
    private readonly Dictionary<ToolCall, string> _pendingToolUseIds = new(ReferenceEqualityComparer.Instance);

    // Masked input of every tool_use, by its id: a system / permission_denied line names the tool and the
    // tool_use_id, not the input.
    private readonly Dictionary<string, string> _toolInputs = new(StringComparer.Ordinal);

    // Per API message: its last usage. One message spans several assistant lines, each repeating the
    // same message.id and usage (Fixtures/stream-json/README.md): summing per line would count it again.
    private readonly Dictionary<string, Usage> _turnUsage = new(StringComparer.Ordinal);

    private Guid? _sessionId;
    private bool _initRead;
    private string? _model;
    private ResultTotals? _result;
    private readonly List<PermissionDenial> _systemDenials = [];
    private RateLimit? _rateLimit;
    private RateLimit? _rateLimitRead;
    private bool _authenticationFailed;
    private bool _closed;

    internal RunRecording(long runId, JidotaDatabase database, ISecretMasker masker, TimeProvider clock)
    {
        _runId = runId;
        _database = database;
        _masker = masker;
        _clock = clock;
    }

    /// <summary>Whether a <c>result</c> line was read: a run that exits without one is <c>crashed</c> (ticket 18).</summary>
    public bool HasResult => _result is not null;

    /// <summary>
    /// Called with every <c>rate_limit_event</c>, once its line is stored: the quota warning of the pause controller
    /// (ticket 28) is followed as the events arrive, not when the run ends.
    /// </summary>
    public Action<RateLimit>? OnRateLimit { get; init; }

    /// <summary>
    /// Masks the line, writes it to <c>run_lines</c> at once (a crash keeps all that was received, §5), then
    /// reads it by its <c>type</c>. A line that is not JSON, or of a type not read, is stored and nothing else.
    /// </summary>
    public async Task AppendAsync(string line, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var now = _clock.GetUtcNow();
        await using var db = _database.CreateContext();
        db.RunLines.Add(new RunLine { RunId = _runId, Order = ++_lineOrder, Line = _masker.Mask(line) });

        // The raw line is read, not the masked one: a secret that happens to look like a number or a key
        // must not change a total. What is stored from it is masked below.
        var toolCallsToClose = new List<(long Id, string Result, bool Succeeded)>();
        if (Parse(line) is { } document)
        {
            using (document)
                Interpret(document.RootElement, db, now, toolCallsToClose);
        }

        foreach (var (id, result, succeeded) in toolCallsToClose)
        {
            if (await db.ToolCalls.FindAsync([id], cancellationToken).ConfigureAwait(false) is { } call)
            {
                call.Result = _masker.Mask(result);
                call.Succeeded = succeeded;
                call.EndedAt = now;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (_rateLimitRead is { } rateLimit)
        {
            _rateLimitRead = null;
            OnRateLimit?.Invoke(rateLimit);
        }

        // Ids of the tool calls opened by this line, now that they are saved.
        foreach (var entry in db.ChangeTracker.Entries<ToolCall>())
        {
            if (entry.Entity.Id != 0 && _pendingToolUseIds.Remove(entry.Entity, out var toolUseId))
                _openToolCalls[toolUseId] = entry.Entity.Id;
        }
    }


    /// <summary>
    /// Closes the run: its totals and end status in <c>agent_runs</c>. <paramref name="imposed"/> is the
    /// end status the launcher (ticket 18) decided itself (<c>timeout</c>, <c>cancelled</c>, <c>crashed</c>);
    /// otherwise it is derived from what was read (<see cref="Derive"/>).
    /// </summary>
    public async Task<RecordedRun> CloseAsync(RunEndStatus? imposed = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        _closed = true;

        var denials = _result is { } result ? result.Denials : _systemDenials;
        var endStatus = imposed ?? Derive(denials);

        await using var db = _database.CreateContext();
        var run = await db.AgentRuns.FindAsync([_runId], cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No agent run {_runId}.");

        if (_sessionId is { } sessionId)
            run.SessionId = sessionId;
        if (_model is not null)
            run.Model = _model;

        if (_result is { } totals)
        {
            // Exactly the values of result (feature success criterion); total_cost_usd is cumulated over the
            // session on a --resume (§11), and stored as reported.
            (run.InputTokens, run.OutputTokens, run.CacheCreationTokens, run.CacheReadTokens) =
                (totals.Usage.Input, totals.Usage.Output, totals.Usage.CacheCreation, totals.Usage.CacheRead);
            run.TotalCostUsd = totals.TotalCostUsd;
            run.NumTurns = totals.NumTurns;
            run.DurationMs = totals.DurationMs;
            run.DurationApiMs = totals.DurationApiMs;
        }
        else
        {
            // No result: the tokens counted up to the last message received, and no cost (§5).
            run.InputTokens = _turnUsage.Values.Sum(u => u.Input);
            run.OutputTokens = _turnUsage.Values.Sum(u => u.Output);
            run.CacheCreationTokens = _turnUsage.Values.Sum(u => u.CacheCreation);
            run.CacheReadTokens = _turnUsage.Values.Sum(u => u.CacheRead);
            run.TotalCostUsd = null;
        }

        run.EndStatus = endStatus;
        run.EndedAt = _clock.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new RecordedRun(endStatus, _result is not null, _result?.IsError, _result?.Subtype, denials, _rateLimit, _initRead);
    }

    /// <summary>What a run's stored lines say of it, for a run closed without its process (<see cref="RunRecorder.CloseOrphanedRunsAsync"/>).</summary>
    internal sealed record ReadBackRun(Guid? SessionId, string? Model, (long Input, long Output, long CacheCreation, long CacheRead) Tokens);

    /// <summary>
    /// Session, model and the tokens up to the last message, from the lines of a run as stored (masked): the per-message usage
    /// of its <c>assistant</c> lines, each message counted once, as <see cref="CloseAsync"/> does for a run without
    /// <c>result</c>.
    /// </summary>
    internal static ReadBackRun ReadBack(IEnumerable<string> lines)
    {
        Guid? sessionId = null;
        string? model = null;
        var turnUsage = new Dictionary<string, Usage>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            using var document = Parse(line);
            if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root)
                continue;
            switch (Text(root, "type"))
            {
                case "system" when Text(root, "subtype") == "init":
                    if (Guid.TryParse(Text(root, "session_id"), out var id))
                        sessionId = id;
                    model = Text(root, "model") ?? model;
                    break;
                case "assistant" when root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object:
                    if (Text(message, "id") is { } messageId && message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        turnUsage[messageId] = Usage.Of(usage);
                    break;
            }
        }
        return new ReadBackRun(sessionId, model, (
            turnUsage.Values.Sum(u => u.Input),
            turnUsage.Values.Sum(u => u.Output),
            turnUsage.Values.Sum(u => u.CacheCreation),
            turnUsage.Values.Sum(u => u.CacheRead)));
    }

    /// <summary>The end status of ticket 15, in its order: the first that applies wins.</summary>
    private RunEndStatus Derive(IReadOnlyList<PermissionDenial> denials)
    {
        if (denials.Count > 0)
            return RunEndStatus.PermissionDenied;
        if (_rateLimit is { Status: "rejected" })
            return RunEndStatus.Quota;
        if (_result is { Subtype: BudgetSubtype })
            return RunEndStatus.Budget;
        if (_authenticationFailed)
            return RunEndStatus.Auth;
        return RunEndStatus.Finished;
    }

    private void Interpret(JsonElement line, JidotaDbContext db, DateTimeOffset now, List<(long Id, string Result, bool Succeeded)> toolCallsToClose)
    {
        if (line.ValueKind != JsonValueKind.Object)
            return;
        // result is found by its type, wherever it comes in the output, never by position.
        switch (Text(line, "type"))
        {
            case "system" when Text(line, "subtype") == "init":
                _initRead = true;
                if (Guid.TryParse(Text(line, "session_id"), out var sessionId))
                    _sessionId = sessionId;
                _model = Text(line, "model") ?? _model;
                break;

            case "system" when Text(line, "subtype") == "permission_denied":
                if (Text(line, "tool_name") is { } deniedTool)
                    _systemDenials.Add(new PermissionDenial(deniedTool,
                        Text(line, "tool_use_id") is { } deniedId ? _toolInputs.GetValueOrDefault(deniedId, "") : ""));
                break;

            case "assistant":
                ReadAssistant(line, db, now);
                break;

            case "user":
                ReadToolResults(line, toolCallsToClose);
                break;

            case "rate_limit_event":
                ReadRateLimit(line);
                break;

            case "result":
                _result = ReadResult(line);
                break;
        }
    }

    private void ReadAssistant(JsonElement line, JidotaDbContext db, DateTimeOffset now)
    {
        if (Text(line, "error") == AuthenticationFailed)
            _authenticationFailed = true;
        if (!line.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
            return;

        if (Text(message, "id") is { } messageId && message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            _turnUsage[messageId] = Usage.Of(usage);

        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || Text(block, "type") != "tool_use" || Text(block, "id") is not { } toolUseId)
                continue;
            var call = new ToolCall
            {
                RunId = _runId,
                Order = ++_toolOrder,
                ToolName = Text(block, "name") ?? "",
                Input = _masker.Mask(block.TryGetProperty("input", out var input) ? input.GetRawText() : "{}"),
                StartedAt = now,
            };
            db.ToolCalls.Add(call);
            _pendingToolUseIds[call] = toolUseId;
            _toolInputs[toolUseId] = call.Input;
        }
    }

    private void ReadToolResults(JsonElement line, List<(long Id, string Result, bool Succeeded)> toolCallsToClose)
    {
        if (!line.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || Text(block, "type") != "tool_result"
                || Text(block, "tool_use_id") is not { } toolUseId || !_openToolCalls.Remove(toolUseId, out var id))
                continue;
            // A text result is kept as its text; any other content (blocks, images) as its JSON.
            var result = block.TryGetProperty("content", out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()
                : "";
            var isError = block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
            toolCallsToClose.Add((id, result, !isError));
        }
    }

    private void ReadRateLimit(JsonElement line)
    {
        if (!line.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object || Text(info, "status") is not { } status)
            return;
        // resetsAt is in seconds since the epoch (Fixtures/stream-json/README.md, answer 1).
        DateTimeOffset? resetsAt = info.TryGetProperty("resetsAt", out var resets) && resets.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
        double? utilization = info.TryGetProperty("utilization", out var used) && used.TryGetDouble(out var fraction) ? fraction : null;
        _rateLimitRead = new RateLimit(status, resetsAt, utilization);
        // A rejected event decides the end status (quota): a later event does not replace it.
        if (_rateLimit is not { Status: "rejected" })
            _rateLimit = _rateLimitRead;
    }

    private ResultTotals ReadResult(JsonElement line)
    {
        var denials = new List<PermissionDenial>();
        if (line.TryGetProperty("permission_denials", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var denial in list.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object))
            {
                var input = denial.TryGetProperty("tool_input", out var toolInput) ? toolInput.GetRawText() : "";
                denials.Add(new PermissionDenial(Text(denial, "tool_name") ?? "", _masker.Mask(input)));
            }
        }

        return new ResultTotals(
            line.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object ? Usage.Of(usage) : new Usage(0, 0, 0, 0),
            line.TryGetProperty("total_cost_usd", out var cost) && cost.TryGetDecimal(out var usd) ? usd : null,
            Int(line, "num_turns") is { } turns ? (int)turns : null,
            Int(line, "duration_ms"),
            Int(line, "duration_api_ms"),
            line.TryGetProperty("is_error", out var isError) && isError.ValueKind is JsonValueKind.True or JsonValueKind.False ? isError.GetBoolean() : null,
            Text(line, "subtype"),
            denials);
    }

    private static JsonDocument? Parse(string line)
    {
        try
        {
            return JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;

    private sealed record Usage(long Input, long Output, long CacheCreation, long CacheRead)
    {
        public static Usage Of(JsonElement usage) => new(
            Int(usage, "input_tokens") ?? 0,
            Int(usage, "output_tokens") ?? 0,
            Int(usage, "cache_creation_input_tokens") ?? 0,
            Int(usage, "cache_read_input_tokens") ?? 0);
    }

    private sealed record ResultTotals(
        Usage Usage,
        decimal? TotalCostUsd,
        int? NumTurns,
        long? DurationMs,
        long? DurationApiMs,
        bool? IsError,
        string? Subtype,
        IReadOnlyList<PermissionDenial> Denials);
}
