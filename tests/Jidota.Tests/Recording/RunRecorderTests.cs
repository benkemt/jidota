using System.Text.Json;
using Jidota.Data;
using Jidota.Recording;
using Jidota.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Tests.Recording;

// Ticket 15: the fixtures of ticket 02 fed to the recorder, on a real PostgreSQL (Testcontainers).
[Trait("Category", "Integration")]
public sealed class RunRecorderTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string JobId = "001-t1-first-job";
    private const string Secret = "ghp_abcdefgh123";

    private static readonly string FixtureFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "stream-json");

    private static string[] Lines(string fixture) => File.ReadAllLines(Path.Combine(FixtureFolder, fixture));

    private static JsonElement ResultOf(string fixture) =>
        Lines(fixture).Select(l => JsonDocument.Parse(l).RootElement).Single(e => e.GetProperty("type").GetString() == "result");

    private sealed record Bed(JidotaDatabase Database, RunRecorder Recorder, long RunId);

    private async Task<Bed> NewRunAsync(ISecretMasker? masker = null)
    {
        masker ??= SecretSet.Of([Secret]);
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), masker);
        await database.MigrateAsync();
        long runId = 0;
        await database.InTransactionAsync(async (db, ct) =>
        {
            db.Jobs.Add(new Job
            {
                Id = JobId, TicketUrl = "https://github.com/owner/specs/issues/41", TicketId = "T1", Title = "First job",
                SpecUrl = "https://github.com/owner/specs/issues/40", SpecTitle = "The spec", CodeRepository = "https://github.com/owner/repo",
                StartBranch = "main", Branch = "factory/" + JobId, Worktree = "/data/jidota/worktrees/" + JobId,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            // Created, running, before the process starts (Invariant 3): the recorder only closes it.
            var run = new AgentRun
            {
                JobId = JobId, Agent = "builder", SessionId = Guid.NewGuid(), StartRepository = "https://github.com/owner/repo",
                StartHead = "abc123", StartedAt = DateTimeOffset.UtcNow,
            };
            db.AgentRuns.Add(run);
            await db.SaveChangesAsync(ct);
            runId = run.Id;
        });
        return new Bed(database, new RunRecorder(database, masker), runId);
    }

    private static Task<RecordedRun> RecordAsync(Bed bed, IEnumerable<string> lines) =>
        bed.Recorder.RecordAsync(bed.RunId, new StringReader(string.Join('\n', lines) + "\n"));

    private static async Task<List<string>> StoredLinesAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        // Read back with SQL, in order (How to verify of ticket 15).
        return await db.Database.SqlQuery<string>($"SELECT line AS \"Value\" FROM run_lines WHERE run_id = {bed.RunId} ORDER BY seq").ToListAsync();
    }

    private static async Task<(AgentRun Run, List<ToolCall> Calls)> StoredRunAsync(Bed bed)
    {
        await using var db = bed.Database.CreateContext();
        var run = await db.AgentRuns.SingleAsync(r => r.Id == bed.RunId);
        var calls = await db.ToolCalls.Where(c => c.RunId == bed.RunId).OrderBy(c => c.Order).ToListAsync();
        return (run, calls);
    }

    [Fact]
    public async Task Finished_stores_every_line_pairs_the_tool_calls_and_keeps_the_totals_of_result()
    {
        var bed = await NewRunAsync();
        var lines = Lines("finished.jsonl");

        var recorded = await RecordAsync(bed, lines);

        Assert.Equal(lines, await StoredLinesAsync(bed));
        var (run, calls) = await StoredRunAsync(bed);
        Assert.Equal(["Read", "Write", "Bash"], calls.Select(c => c.ToolName));
        Assert.All(calls, c =>
        {
            Assert.True(c.Succeeded);
            Assert.NotNull(c.Result);
            Assert.NotNull(c.EndedAt);
            Assert.True(c.EndedAt >= c.StartedAt);
        });
        Assert.Contains("hello.txt", calls[0].Input);
        Assert.EndsWith("git status", JsonDocument.Parse(calls[2].Input).RootElement.GetProperty("command").GetString());

        var result = ResultOf("finished.jsonl");
        var usage = result.GetProperty("usage");
        Assert.Equal(
            (usage.GetProperty("input_tokens").GetInt64(), usage.GetProperty("output_tokens").GetInt64(),
             usage.GetProperty("cache_creation_input_tokens").GetInt64(), usage.GetProperty("cache_read_input_tokens").GetInt64()),
            (run.InputTokens, run.OutputTokens, run.CacheCreationTokens, run.CacheReadTokens));
        Assert.Equal(result.GetProperty("total_cost_usd").GetDecimal(), run.TotalCostUsd);
        Assert.Equal(result.GetProperty("num_turns").GetInt32(), run.NumTurns);
        Assert.Equal(result.GetProperty("duration_ms").GetInt64(), run.DurationMs);
        Assert.Equal(result.GetProperty("duration_api_ms").GetInt64(), run.DurationApiMs);
        Assert.Equal((6L, 542L, 1991L, 27369L, 4), (run.InputTokens, run.OutputTokens, run.CacheCreationTokens, run.CacheReadTokens, run.NumTurns!.Value));

        Assert.Equal(RunEndStatus.Finished, run.EndStatus);
        Assert.Equal(RunEndStatus.Finished, recorded.EndStatus);
        Assert.Equal((true, false, "success"), (recorded.HasResult, recorded.IsError, recorded.Subtype));
        Assert.Equal("claude-haiku-5-5", run.Model);
        Assert.Equal(Guid.Parse("11bfe33e-8a8e-40d8-a0b3-c1311eb33755"), run.SessionId);
        Assert.NotNull(run.EndedAt);
        Assert.Equal(new RateLimit("allowed", DateTimeOffset.FromUnixTimeSeconds(1796328000), null), recorded.RateLimit);
    }

    [Fact]
    public async Task Each_line_is_stored_as_it_arrives_before_the_run_is_closed()
    {
        var bed = await NewRunAsync();
        var lines = Lines("finished.jsonl");
        var recording = bed.Recorder.Start(bed.RunId);

        for (var i = 0; i < 9; i++)
            await recording.AppendAsync(lines[i]);

        // Nothing waits for the end: a crash here keeps these nine lines and the open tool call.
        Assert.Equal(lines[..9], await StoredLinesAsync(bed));
        var (run, calls) = await StoredRunAsync(bed);
        Assert.Equal(RunEndStatus.Running, run.EndStatus);
        var read = Assert.Single(calls);
        Assert.Equal(("Read", true), (read.ToolName, read.Succeeded));
    }

    [Fact]
    public async Task A_failed_tool_call_is_stored_as_a_failure()
    {
        var bed = await NewRunAsync();

        await RecordAsync(bed, Lines("tool-error.jsonl"));

        var (run, calls) = await StoredRunAsync(bed);
        var call = Assert.Single(calls);
        Assert.False(call.Succeeded);
        Assert.Contains("File does not exist", call.Result);
        Assert.Equal(RunEndStatus.Finished, run.EndStatus);
    }

    [Fact]
    public async Task A_permission_denial_ends_the_run_permission_denied_with_the_tool_and_its_input()
    {
        var bed = await NewRunAsync();

        var recorded = await RecordAsync(bed, Lines("permission-denied.jsonl"));

        Assert.Equal(RunEndStatus.PermissionDenied, recorded.EndStatus);
        Assert.Equal(RunEndStatus.PermissionDenied, (await StoredRunAsync(bed)).Run.EndStatus);
        var denial = Assert.Single(recorded.PermissionDenials);
        Assert.Equal("Bash", denial.ToolName);
        Assert.Equal("git tag spike-check", JsonDocument.Parse(denial.ToolInput).RootElement.GetProperty("command").GetString());
        // The run itself succeeded: only permission_denials shows the denial.
        Assert.Equal((false, "success"), (recorded.IsError, recorded.Subtype));
    }

    [Fact]
    public async Task A_denial_seen_only_in_the_system_line_counts_when_no_result_came()
    {
        var bed = await NewRunAsync();

        var recorded = await RecordAsync(bed, Lines("permission-denied.jsonl")[..7]);

        Assert.Equal(RunEndStatus.PermissionDenied, recorded.EndStatus);
        Assert.Contains("git tag spike-check", Assert.Single(recorded.PermissionDenials).ToolInput);
    }

    [Fact]
    public async Task A_run_stopped_by_its_budget_ends_budget()
    {
        var bed = await NewRunAsync();

        var recorded = await RecordAsync(bed, Lines("budget.jsonl"));

        Assert.Equal(RunEndStatus.Budget, recorded.EndStatus);
        var (run, _) = await StoredRunAsync(bed);
        Assert.Equal(RunEndStatus.Budget, run.EndStatus);
        Assert.Equal(ResultOf("budget.jsonl").GetProperty("total_cost_usd").GetDecimal(), run.TotalCostUsd);
    }

    [Fact]
    public async Task A_refused_session_ends_auth()
    {
        var bed = await NewRunAsync();

        var recorded = await RecordAsync(bed, Lines("auth.jsonl"));

        Assert.Equal(RunEndStatus.Auth, recorded.EndStatus);
        Assert.Equal(RunEndStatus.Auth, (await StoredRunAsync(bed)).Run.EndStatus);
    }

    // rate-limit.jsonl was never recorded (Fixtures/stream-json/README.md): every recorded event is
    // "allowed". Its rate_limit_event line (finished.jsonl line 8) is used with status and the documented
    // top-level utilization edited, the rest of the run as recorded.
    private static string[] WithRateLimit(string status, double? utilization)
    {
        var lines = Lines("finished.jsonl");
        var top = utilization is { } u ? $"\"utilization\":{u.ToString(System.Globalization.CultureInfo.InvariantCulture)}," : "";
        lines[7] = lines[7].Replace("\"rate_limit_info\":{\"status\":\"allowed\",", $"\"rate_limit_info\":{{\"status\":\"{status}\",{top}");
        Assert.Contains($"\"status\":\"{status}\"", lines[7]);
        return lines;
    }

    [Fact]
    public async Task A_rejected_rate_limit_event_ends_quota_with_its_reset_time()
    {
        var bed = await NewRunAsync();

        var recorded = await RecordAsync(bed, WithRateLimit("rejected", null));

        Assert.Equal(RunEndStatus.Quota, recorded.EndStatus);
        Assert.Equal(new RateLimit("rejected", DateTimeOffset.FromUnixTimeSeconds(1796328000), null), recorded.RateLimit);
        Assert.Equal(RunEndStatus.Quota, (await StoredRunAsync(bed)).Run.EndStatus);
    }

    [Fact]
    public async Task An_allowed_warning_is_reported_with_its_utilization_and_the_run_finishes()
    {
        var bed = await NewRunAsync();

        var recorded = await RecordAsync(bed, WithRateLimit("allowed_warning", 0.91));

        Assert.Equal(RunEndStatus.Finished, recorded.EndStatus);
        Assert.Equal(new RateLimit("allowed_warning", DateTimeOffset.FromUnixTimeSeconds(1796328000), 0.91), recorded.RateLimit);
    }

    [Fact]
    public async Task A_run_cut_before_its_result_keeps_the_tokens_of_the_turns_received_and_no_cost()
    {
        var bed = await NewRunAsync();

        var recorded = await RecordAsync(bed, Lines("finished.jsonl")[..14]);

        Assert.False(recorded.HasResult);
        var (run, _) = await StoredRunAsync(bed);
        Assert.Null(run.TotalCostUsd);
        Assert.Null(run.NumTurns);
        // One sum per API message, not per line: lines 6-7, 10-11 and 14 are three messages.
        Assert.Equal((2L + 2 + 2, 5L + 16 + 1, 1265L + 242 + 484, 8199L + 9464 + 9706),
            (run.InputTokens, run.OutputTokens, run.CacheCreationTokens, run.CacheReadTokens));
    }

    [Fact]
    public async Task Result_is_found_by_its_type_when_other_lines_follow_it()
    {
        var bed = await NewRunAsync();
        var lines = Lines("finished.jsonl").ToList();
        var result = lines[14];
        lines.RemoveAt(14);
        lines.Insert(10, result);
        lines.Add("""{"type":"system","subtype":"thinking_tokens"}""");
        lines.Add("not json at all");

        var recorded = await RecordAsync(bed, lines);

        Assert.True(recorded.HasResult);
        var (run, _) = await StoredRunAsync(bed);
        Assert.Equal(ResultOf("finished.jsonl").GetProperty("total_cost_usd").GetDecimal(), run.TotalCostUsd);
        Assert.Equal(542, run.OutputTokens);
        // A line that is not JSON is stored as is.
        Assert.Equal("not json at all", (await StoredLinesAsync(bed))[^1]);
    }

    [Fact]
    public async Task A_secret_in_a_tool_result_is_masked_in_run_lines_and_tool_calls()
    {
        var bed = await NewRunAsync();
        var lines = Lines("finished.jsonl");
        // Line 13: the result of git status, with a token in it.
        lines[12] = lines[12].Replace("On branch", $"GITHUB_TOKEN={Secret} On branch");
        Assert.Contains(Secret, lines[12]);

        await RecordAsync(bed, lines);

        var stored = await StoredLinesAsync(bed);
        Assert.DoesNotContain(stored, l => l.Contains(Secret));
        Assert.Contains("GITHUB_TOKEN=*** On branch", stored[12]);
        var (_, calls) = await StoredRunAsync(bed);
        Assert.DoesNotContain(calls, c => (c.Result ?? "").Contains(Secret) || c.Input.Contains(Secret));
        Assert.StartsWith("GITHUB_TOKEN=*** On branch", calls[2].Result);
    }

    [Fact]
    public async Task A_status_the_launcher_decides_wins_over_what_was_read()
    {
        var bed = await NewRunAsync();
        var recording = bed.Recorder.Start(bed.RunId);
        foreach (var line in Lines("finished.jsonl")[..9])
            await recording.AppendAsync(line);

        var recorded = await recording.CloseAsync(RunEndStatus.Timeout);

        Assert.Equal(RunEndStatus.Timeout, recorded.EndStatus);
        Assert.Equal(RunEndStatus.Timeout, (await StoredRunAsync(bed)).Run.EndStatus);
    }
}
