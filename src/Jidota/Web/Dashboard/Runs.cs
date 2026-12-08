using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jidota.Data;
using Jidota.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Web.Dashboard;

/// <summary>
/// The header of a replayed run (ticket 35): agent, model, round, session, starting commit, end status and totals.
/// <see cref="Cost"/> is its own cost (<see cref="RunCosts"/>); <see cref="TotalCostUsd"/> the value reported, cumulated over the
/// session on a <c>--resume</c> (§11). Both are estimates.
/// </summary>
internal sealed record RunHeader(
    long Id,
    string JobId,
    string Agent,
    string? Model,
    int Round,
    int Attempt,
    Guid SessionId,
    string StartRepository,
    string StartHead,
    bool StartClean,
    RunEndStatus EndStatus,
    long InputTokens,
    long OutputTokens,
    long CacheCreationTokens,
    long CacheReadTokens,
    decimal? TotalCostUsd,
    decimal? Cost,
    int? NumTurns,
    long? DurationMs,
    long? DurationApiMs,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt);

/// <summary>A tool call of the replay, from <c>tool_calls</c>: its input and result as stored, masked (ticket 14).</summary>
/// <param name="Succeeded"><c>false</c>: the result came back <c>is_error</c>; <c>null</c>: no result came back.</param>
internal sealed record ToolCallStep(int Order, string ToolName, string Input, string? Result, bool? Succeeded, DateTimeOffset StartedAt, DateTimeOffset? EndedAt)
{
    public TimeSpan? Duration => EndedAt - StartedAt;
}

/// <summary>What a step of the replay is.</summary>
internal enum ReplayStepKind
{
    /// <summary>Assistant text between the tool calls.</summary>
    Text,

    /// <summary>An assistant <c>thinking</c> block.</summary>
    Thinking,

    /// <summary>A tool call, with its result.</summary>
    Tool,

    /// <summary>A line the replay does not interpret (system, hooks, rate limit, result…), shown as stored.</summary>
    Line,
}

/// <summary>
/// One step of the replay, in the order of <c>run_lines</c>. <see cref="Line"/> is the number of the line it comes from;
/// <see cref="Label"/> is the <c>type</c> (and <c>subtype</c>) of an uninterpreted line.
/// </summary>
internal sealed record ReplayStep(int Line, ReplayStepKind Kind, string? Text, ToolCallStep? Tool, string? Label);

/// <summary>One run read back (ticket 35): its header, its steps, and the system prompt of its job folder.</summary>
/// <param name="SystemPrompt"><c>&lt;job folder&gt;/system-&lt;agent&gt;.md</c>; <c>null</c> when it is not there.</param>
internal sealed record RunReplay(RunHeader Header, IReadOnlyList<ReplayStep> Steps, string? SystemPrompt);

/// <summary>A run as the comparison lists it to be chosen.</summary>
internal sealed record RunSummary(long Id, string JobId, string Agent, int Round, int Attempt, RunEndStatus EndStatus, DateTimeOffset StartedAt);

/// <summary>
/// One run in a comparison (ticket 35): the tools it called (count per tool), its turns, its failures (failed tool calls, end
/// status), its duration and its own cost.
/// </summary>
/// <param name="DurationMs"><c>duration_ms</c>, or from its start to its end for a run that did not finish, as on Spending.</param>
internal sealed record RunComparison(
    RunSummary Run,
    IReadOnlyDictionary<string, int> ToolCounts,
    int ToolCalls,
    int FailedToolCalls,
    int? Turns,
    long DurationMs,
    decimal? Cost);

/// <summary>What the Run view reads (ticket 35), injected into its pages so they can be tested with bUnit against a fake.</summary>
internal interface IRunData
{
    Task<RunReplay?> GetReplayAsync(long runId, CancellationToken cancellationToken = default);

    /// <summary>The agents that have runs, by name.</summary>
    Task<IReadOnlyList<string>> GetAgentsAsync(CancellationToken cancellationToken = default);

    /// <summary>The runs of <paramref name="agent"/> started in [<paramref name="from"/>, <paramref name="to"/>), oldest first.</summary>
    Task<IReadOnlyList<RunSummary>> FindRunsAsync(string agent, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    /// <summary>The comparison of <paramref name="runIds"/>, in that order; an unknown id is left out.</summary>
    Task<IReadOnlyList<RunComparison>> CompareAsync(IReadOnlyList<long> runIds, CancellationToken cancellationToken = default);
}

/// <summary>
/// The Run view from the database (ARCHITECTURE.md §5 Tool call, Raw line; §10 <c>agent_runs</c>, <c>tool_calls</c>,
/// <c>run_lines</c>; ticket 35). The replay walks <c>run_lines</c>, the source of truth for the order and for what the
/// recorder did not interpret, and puts each tool call of <c>tool_calls</c> where its <c>tool_use</c> is: the recorder
/// numbered the tool calls in the order of the <c>tool_use</c> blocks that have an id (<see cref="Recording.RunRecording"/>),
/// and the replay counts them the same way. Everything shown is already masked (Invariant 7).
/// </summary>
internal sealed partial class RunQuery(JidotaDatabase database, JidotaPaths paths, TimeProvider? clock = null) : IRunData
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // An agent name is a plain word (AgentLauncher): only such a name becomes the file name system-<agent>.md.
    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex AgentName();

    public async Task<RunReplay?> GetReplayAsync(long runId, CancellationToken cancellationToken = default)
    {
        AgentRun? run;
        List<string> lines;
        List<ToolCall> calls;
        decimal? cost;
        await using (var db = database.CreateContext())
        {
            run = await db.AgentRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
            if (run is null)
                return null;
            lines = await db.RunLines.AsNoTracking().Where(l => l.RunId == runId).OrderBy(l => l.Order).Select(l => l.Line)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            calls = await db.ToolCalls.AsNoTracking().Where(c => c.RunId == runId).OrderBy(c => c.Order)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            cost = (await CostsAsync(db, [run.SessionId], cancellationToken).ConfigureAwait(false))[run.Id];
        }

        var header = new RunHeader(run.Id, run.JobId, run.Agent, run.Model, run.Round, run.Attempt, run.SessionId,
            run.StartRepository, run.StartHead, run.StartClean, run.EndStatus,
            run.InputTokens, run.OutputTokens, run.CacheCreationTokens, run.CacheReadTokens,
            run.TotalCostUsd, cost, run.NumTurns, run.DurationMs, run.DurationApiMs, run.StartedAt, run.EndedAt);
        return new RunReplay(header, Steps(lines, calls), await SystemPromptAsync(run, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The steps of a run, in the order of its lines (<see cref="RunQuery"/>).</summary>
    public static IReadOnlyList<ReplayStep> Steps(IReadOnlyList<string> lines, IReadOnlyList<ToolCall> calls)
    {
        var byOrder = calls.ToDictionary(c => c.Order);
        var placed = new HashSet<int>();
        var toolOrder = 0;
        var steps = new List<ReplayStep>();
        for (var i = 0; i < lines.Count; i++)
        {
            var number = i + 1;
            JsonDocument? document = null;
            try
            {
                document = JsonDocument.Parse(lines[i]);
            }
            catch (JsonException)
            {
                // Not JSON: stored as received, shown as it is.
            }

            using (document)
            {
                if (document?.RootElement is not { ValueKind: JsonValueKind.Object } line)
                {
                    steps.Add(new ReplayStep(number, ReplayStepKind.Line, lines[i], null, "not JSON"));
                    continue;
                }
                var type = Text(line, "type");
                var content = line.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                              && message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array
                    ? c
                    : (JsonElement?)null;

                if (type == "assistant" && content is { } blocks)
                {
                    foreach (var block in blocks.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object))
                    {
                        switch (Text(block, "type"))
                        {
                            case "text":
                                steps.Add(new ReplayStep(number, ReplayStepKind.Text, Text(block, "text") ?? "", null, null));
                                break;
                            case "thinking":
                                steps.Add(new ReplayStep(number, ReplayStepKind.Thinking, Text(block, "thinking") ?? "", null, null));
                                break;
                            // Counted as the recorder counts them: a tool_use with an id.
                            case "tool_use" when Text(block, "id") is not null:
                                toolOrder++;
                                if (byOrder.TryGetValue(toolOrder, out var call))
                                {
                                    steps.Add(new ReplayStep(number, ReplayStepKind.Tool, null, Step(call), null));
                                    placed.Add(toolOrder);
                                }
                                break;
                        }
                    }
                    continue;
                }

                // A user line of tool results only: each result is shown with its call.
                if (type == "user" && content is { } results && results.GetArrayLength() > 0
                    && results.EnumerateArray().All(b => b.ValueKind == JsonValueKind.Object && Text(b, "type") == "tool_result"))
                    continue;

                var subtype = Text(line, "subtype");
                steps.Add(new ReplayStep(number, ReplayStepKind.Line, lines[i], null, subtype is null ? type ?? "line" : $"{type} / {subtype}"));
            }
        }

        // A tool call whose tool_use line is not found (it should not happen): shown last rather than lost.
        steps.AddRange(calls.Where(c => !placed.Contains(c.Order)).Select(c => new ReplayStep(0, ReplayStepKind.Tool, null, Step(c), null)));
        return steps;
    }

    private static ToolCallStep Step(ToolCall call) =>
        new(call.Order, call.ToolName, call.Input, call.Result, call.Succeeded, call.StartedAt, call.EndedAt);

    /// <summary>
    /// <c>&lt;job folder&gt;/system-&lt;agent&gt;.md</c>, the system prompt the launcher assembled (§4 One agent run). It is
    /// written again at each run of the agent in the job, from the same agent file and header: it is the one of the latest
    /// run of that agent, and a <c>--resume</c> run was sent the one of the first launch of its session (§11).
    /// </summary>
    private async Task<string?> SystemPromptAsync(AgentRun run, CancellationToken cancellationToken)
    {
        if (!JobNaming.IsJobId(run.JobId) || !AgentName().IsMatch(run.Agent))
            return null;
        var file = Path.Combine(JobFiles.JobFolder(paths, run.JobId), $"system-{run.Agent}.md");
        return File.Exists(file) ? await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false) : null;
    }

    public async Task<IReadOnlyList<string>> GetAgentsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = database.CreateContext();
        return await db.AgentRuns.AsNoTracking().Select(r => r.Agent).Distinct().OrderBy(a => a)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RunSummary>> FindRunsAsync(string agent, DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        await using var db = database.CreateContext();
        return await db.AgentRuns.AsNoTracking()
            .Where(r => r.Agent == agent && r.StartedAt >= from && r.StartedAt < to)
            .OrderBy(r => r.StartedAt).ThenBy(r => r.Id)
            .Select(r => new RunSummary(r.Id, r.JobId, r.Agent, r.Round, r.Attempt, r.EndStatus, r.StartedAt))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RunComparison>> CompareAsync(IReadOnlyList<long> runIds, CancellationToken cancellationToken = default)
    {
        await using var db = database.CreateContext();
        var ids = runIds.Distinct().ToList();
        var runs = (await db.AgentRuns.AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(r => r.Id);
        var calls = (await db.ToolCalls.AsNoTracking().Where(c => ids.Contains(c.RunId))
                .Select(c => new { c.RunId, c.ToolName, c.Succeeded })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(c => c.RunId);
        var costs = await CostsAsync(db, [.. runs.Values.Select(r => r.SessionId).Distinct()], cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow();

        return [.. ids.Where(runs.ContainsKey).Select(id =>
        {
            var run = runs[id];
            var own = calls[id].ToList();
            return new RunComparison(
                new RunSummary(run.Id, run.JobId, run.Agent, run.Round, run.Attempt, run.EndStatus, run.StartedAt),
                own.GroupBy(c => c.ToolName, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
                own.Count,
                // A call that came back is_error; one without result is not counted as failed: it may have been cut by the end of the run.
                own.Count(c => c.Succeeded == false),
                run.NumTurns,
                run.DurationMs ?? (long)Math.Max(0, ((run.EndedAt ?? now) - run.StartedAt).TotalMilliseconds),
                costs[id]);
        })];
    }

    /// <summary>The own cost of every run of <paramref name="sessions"/>: a resumed run needs the previous run of its session (§11).</summary>
    private static async Task<IReadOnlyDictionary<long, decimal?>> CostsAsync(JidotaDbContext db, IReadOnlyList<Guid> sessions,
        CancellationToken cancellationToken)
    {
        var runs = await db.AgentRuns.AsNoTracking().Where(r => sessions.Contains(r.SessionId))
            .Select(r => new RunCosts.Run(r.Id, r.SessionId, r.TotalCostUsd, r.StartedAt))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return RunCosts.Of(runs);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A tool input as the page shows it: its JSON indented, or as stored when it is not JSON.</summary>
    public static string Pretty(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, PrettyJson);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        // Shown as text by Blazor, which encodes it: no need to escape <, > and & in the JSON itself.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The first line of a text, cut to <paramref name="length"/> characters: the summary of a step.</summary>
    public static string Preview(string? text, int length = 120)
    {
        var line = (text ?? "").ReplaceLineEndings("\n").Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        return line.Length <= length ? line : string.Create(CultureInfo.InvariantCulture, $"{line[..length]}…");
    }
}
