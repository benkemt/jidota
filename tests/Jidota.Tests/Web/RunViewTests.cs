using System.Net;
using Bunit;
using Jidota.Data;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Tests.Data;
using Jidota.Web;
using Jidota.Web.Dashboard;
using Microsoft.Extensions.DependencyInjection;

namespace Jidota.Tests.Web;

// Ticket 35: the replay and the comparison read back from runs recorded from the fixtures of ticket 02.
[Trait("Category", "Integration")]
public sealed class RunQueryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private const string JobId = "001-t1-first-job";
    private static readonly string FixtureFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "stream-json");
    private static readonly DateTimeOffset December = DateTimeOffset.Parse("2026-12-03T09:00:00Z");

    private readonly string _root = Directory.CreateTempSubdirectory("jidota-runs-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<JidotaDatabase> DatabaseAsync()
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        await database.InTransactionAsync((db, _) =>
        {
            db.Jobs.Add(new Job
            {
                Id = JobId, TicketUrl = "https://github.com/owner/specs/issues/41", TicketId = "T1", Title = "First job",
                SpecUrl = "https://github.com/owner/specs/issues/40", SpecTitle = "The spec", CodeRepository = "https://github.com/owner/repo",
                StartBranch = "main", Branch = "factory/" + JobId, Worktree = "/worktrees/" + JobId,
                CreatedAt = December, UpdatedAt = December,
            });
            return Task.CompletedTask;
        });
        return database;
    }

    /// <summary>A builder run recorded from <paramref name="fixture"/>, as the launcher does: row first, then every line.</summary>
    private static async Task<long> RecordAsync(JidotaDatabase database, string fixture, int minutes)
    {
        long runId = 0;
        await database.InTransactionAsync(async (db, ct) =>
        {
            var run = new AgentRun
            {
                JobId = JobId, Agent = "builder", Round = 1, SessionId = Guid.NewGuid(), StartRepository = "https://github.com/owner/repo",
                StartHead = "abc123", StartClean = true, StartedAt = December.AddMinutes(minutes),
            };
            db.AgentRuns.Add(run);
            await db.SaveChangesAsync(ct);
            runId = run.Id;
        });
        var lines = await File.ReadAllTextAsync(Path.Combine(FixtureFolder, fixture));
        await new RunRecorder(database, SecretSet.Empty).RecordAsync(runId, new StringReader(lines));
        return runId;
    }

    [Fact]
    public async Task Recording_finished_then_reading_the_replay_gives_the_tool_calls_in_the_fixture_order_with_inputs_and_results()
    {
        var database = await DatabaseAsync();
        var runId = await RecordAsync(database, "finished.jsonl", 0);
        var folder = JobFiles.JobFolder(new JidotaPaths(_root), JobId);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "system-builder.md"), "# You are the builder");

        var replay = await new RunQuery(database, new JidotaPaths(_root)).GetReplayAsync(runId);

        Assert.NotNull(replay);
        var tools = replay.Steps.Where(s => s.Kind == ReplayStepKind.Tool).Select(s => s.Tool!).ToList();
        Assert.Equal(["Read", "Write", "Bash"], tools.Select(t => t.ToolName));
        // At their line: 7, 10, 11 of finished.jsonl.
        Assert.Equal([7, 10, 11], replay.Steps.Where(s => s.Kind == ReplayStepKind.Tool).Select(s => s.Line));
        Assert.Contains("hello.txt", tools[0].Input);
        Assert.Contains("notes.md", tools[1].Input);
        Assert.Contains("git status", tools[2].Input);
        Assert.All(tools, t =>
        {
            Assert.True(t.Succeeded);
            Assert.False(string.IsNullOrEmpty(t.Result));
        });

        // Every line is somewhere: the thinking before the calls, the text after them, the others as lines, in order.
        Assert.Equal(ReplayStepKind.Thinking, replay.Steps.Single(s => s.Line == 6).Kind);
        Assert.Equal(ReplayStepKind.Text, replay.Steps.Single(s => s.Line == 14).Kind);
        Assert.Equal("system / init", replay.Steps.Single(s => s.Line == 3).Label);
        Assert.Equal("result / success", replay.Steps.Single(s => s.Line == 15).Label);
        Assert.Equal(replay.Steps.Select(s => s.Line).Order(), replay.Steps.Select(s => s.Line));
        // The tool results (lines 9, 12, 13) are with their calls, not steps of their own.
        Assert.DoesNotContain(replay.Steps, s => s.Line is 9 or 12 or 13);

        Assert.Equal(("builder", RunEndStatus.Finished, 4), (replay.Header.Agent, replay.Header.EndStatus, replay.Header.NumTurns));
        Assert.Equal("abc123", replay.Header.StartHead);
        Assert.NotNull(replay.Header.Model);
        Assert.Equal("# You are the builder", replay.SystemPrompt);
    }

    [Fact]
    public async Task Tool_error_shows_the_failed_call_as_failure()
    {
        var database = await DatabaseAsync();
        var runId = await RecordAsync(database, "tool-error.jsonl", 0);

        var replay = await new RunQuery(database, new JidotaPaths(_root)).GetReplayAsync(runId);

        var read = Assert.Single(replay!.Steps, s => s.Kind == ReplayStepKind.Tool).Tool!;
        Assert.Equal("Read", read.ToolName);
        Assert.False(read.Succeeded);
        Assert.Contains("does not exist", read.Result);
        Assert.Null(replay.SystemPrompt);
    }

    [Fact]
    public async Task Comparing_three_builder_runs_gives_per_tool_counts_turns_and_failures_equal_to_the_fixtures()
    {
        var database = await DatabaseAsync();
        var finished = await RecordAsync(database, "finished.jsonl", 0);
        var toolError = await RecordAsync(database, "tool-error.jsonl", 10);
        var denied = await RecordAsync(database, "permission-denied.jsonl", 20);
        var query = new RunQuery(database, new JidotaPaths(_root));

        Assert.Equal(["builder"], await query.GetAgentsAsync());
        var month = await query.FindRunsAsync("builder", DateTimeOffset.Parse("2026-12-01T00:00:00Z"), DateTimeOffset.Parse("2027-01-01T00:00:00Z"));
        Assert.Equal([finished, toolError, denied], month.Select(r => r.Id));
        Assert.Empty(await query.FindRunsAsync("builder", DateTimeOffset.Parse("2026-11-01T00:00:00Z"), DateTimeOffset.Parse("2026-12-01T00:00:00Z")));

        var comparison = await query.CompareAsync([finished, toolError, denied]);

        Assert.Equal([finished, toolError, denied], comparison.Select(c => c.Run.Id));
        Assert.Equal(new Dictionary<string, int> { ["Bash"] = 1, ["Read"] = 1, ["Write"] = 1 }, comparison[0].ToolCounts);
        Assert.Equal(new Dictionary<string, int> { ["Read"] = 1 }, comparison[1].ToolCounts);
        Assert.Equal(new Dictionary<string, int> { ["Bash"] = 1 }, comparison[2].ToolCounts);
        Assert.Equal([4, 2, 2], comparison.Select(c => c.Turns));
        Assert.Equal([0, 1, 1], comparison.Select(c => c.FailedToolCalls));
        Assert.Equal([RunEndStatus.Finished, RunEndStatus.Finished, RunEndStatus.PermissionDenied], comparison.Select(c => c.Run.EndStatus));
        Assert.All(comparison, c =>
        {
            Assert.True(c.DurationMs > 0);
            Assert.True(c.Cost > 0);
        });
    }
}

/// <summary>The data of the Run view, faked: a replay, runs to pick and their comparison.</summary>
internal sealed class FakeRunData : IRunData
{
    public RunReplay? Replay { get; set; }

    public List<RunSummary> Runs { get; } = [];

    public List<IReadOnlyList<long>> Compared { get; } = [];

    public Task<RunReplay?> GetReplayAsync(long runId, CancellationToken cancellationToken = default) => Task.FromResult(Replay);

    public Task<IReadOnlyList<string>> GetAgentsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(["approver", "builder"]);

    public Task<IReadOnlyList<RunSummary>> FindRunsAsync(string agent, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RunSummary>>([.. Runs.Where(r => r.Agent == agent && r.StartedAt >= from && r.StartedAt < to)]);

    public Task<IReadOnlyList<RunComparison>> CompareAsync(IReadOnlyList<long> runIds, CancellationToken cancellationToken = default)
    {
        Compared.Add(runIds);
        return Task.FromResult<IReadOnlyList<RunComparison>>([.. runIds.Select(id => new RunComparison(
            Runs.Single(r => r.Id == id),
            id == 1 ? new Dictionary<string, int> { ["Read"] = 2, ["Bash"] = 1 } : new Dictionary<string, int> { ["Read"] = (int)id },
            id == 1 ? 3 : (int)id,
            FailedToolCalls: (int)id - 1,
            Turns: (int)id * 10,
            DurationMs: 60_000,
            Cost: 0.5m))]);
    }
}

// Ticket 35: the Run view rendered with bUnit against a fake run service.
[Trait("Category", "Unit")]
public sealed class RunPagesTests : IDisposable
{
    private static readonly DateTimeOffset T = DateTimeOffset.Parse("2026-12-03T09:00:00Z");

    private readonly BunitContext _context = new();
    private readonly FakeRunData _data = new();

    public RunPagesTests() => _context.Services.AddSingleton<IRunData>(_data);

    public void Dispose() => _context.Dispose();

    private static ToolCallStep Tool(int order, string name, string input, string result, bool succeeded) =>
        new(order, name, input, result, succeeded, T.AddSeconds(order), T.AddSeconds(order + 1));

    private static RunReplay Replay(params ReplayStep[] steps) => new(
        new RunHeader(7, "001-t1-a", "builder", "claude-haiku-5-5", 1, 1, Guid.Parse("11111111-2222-3333-4444-555555555555"),
            "https://github.com/owner/repo", "abc123", true, RunEndStatus.Finished, 1000, 100, 50, 2000, 0.5m, 0.5m, 4, 60_000, 30_000,
            T, T.AddMinutes(1)),
        steps,
        "# Builder\n\n<b>Read CLAUDE.md first</b>");

    private IRenderedComponent<RunPage> RenderReplay(RunReplay replay)
    {
        _data.Replay = replay;
        return _context.Render<RunPage>(p => p.Add(x => x.RunId, 7));
    }

    private static readonly ReplayStep[] ThreeSteps =
    [
        new(3, ReplayStepKind.Line, """{"type":"system","subtype":"init"}""", null, "system / init"),
        new(7, ReplayStepKind.Tool, null, Tool(1, "Read", """{"file_path":"hello.txt"}""", "hello from the repo", true), null),
        new(10, ReplayStepKind.Tool, null, Tool(2, "Write", """{"file_path":"notes.md","content":"a long note"}""", "File created", true), null),
        new(14, ReplayStepKind.Text, "I read hello.txt and wrote notes.md.", null, null),
    ];

    [Fact]
    public void The_replay_renders_the_steps_in_order_and_expanding_a_step_shows_its_full_input_and_result()
    {
        var page = RenderReplay(Replay(ThreeSteps));

        var steps = page.FindAll("ol.steps > li");
        Assert.Equal(["line", "tool", "tool", "text"], steps.Select(s => s.ClassList.First(c => c != "step")));
        Assert.Equal(["Read", "Write"], page.FindAll("li.tool .tool-name").Select(e => e.TextContent));
        Assert.Empty(page.FindAll("li.tool pre.input"));

        page.Find("li[data-step='2'] button.expand").Click();

        var input = page.Find("li[data-step='2'] pre.input").TextContent;
        Assert.Contains("\"file_path\": \"notes.md\"", input);
        Assert.Contains("\"content\": \"a long note\"", input);
        Assert.Equal("File created", page.Find("li[data-step='2'] pre.result").TextContent);
        Assert.Empty(page.FindAll("li[data-step='1'] pre.input"));
        Assert.Contains("I read hello.txt", page.Find("li.text").TextContent);
    }

    [Fact]
    public void A_failed_tool_call_is_rendered_as_a_failure()
    {
        var page = RenderReplay(Replay(
            new ReplayStep(9, ReplayStepKind.Tool, null, Tool(1, "Read", """{"file_path":"missing.txt"}""", "File does not exist.", false), null)));

        var step = page.Find("li.step.tool");
        Assert.Equal("failure", step.GetAttribute("data-outcome"));
        Assert.Contains("failure", step.ClassList);
        Assert.Equal("failed", step.QuerySelector(".outcome")!.TextContent);
    }

    [Fact]
    public void The_system_prompt_panel_shows_the_system_file_of_the_run_as_text()
    {
        var page = RenderReplay(Replay(ThreeSteps));

        var panel = page.Find("details.system-prompt");
        Assert.Contains("system-builder.md", panel.QuerySelector("summary")!.TextContent);
        Assert.Equal("# Builder\n\n<b>Read CLAUDE.md first</b>", panel.QuerySelector("pre")!.TextContent);
        Assert.Empty(panel.QuerySelectorAll("b"));
    }

    [Fact]
    public void A_tool_result_holding_an_img_tag_is_rendered_as_text()
    {
        const string attack = "<img src=x onerror=alert(1)>";
        var page = RenderReplay(Replay(
            new ReplayStep(7, ReplayStepKind.Tool, null, Tool(1, "Read", $$"""{"file_path":"{{attack}}"}""", attack, true), null),
            new ReplayStep(8, ReplayStepKind.Text, attack, null, null),
            new ReplayStep(9, ReplayStepKind.Line, attack, null, "not JSON")));

        page.Find("li[data-step='0'] button.expand").Click();
        page.Find("li[data-step='2'] button.expand").Click();

        Assert.Equal(attack, page.Find("li[data-step='0'] pre.result").TextContent);
        Assert.Contains(attack, page.Find("li[data-step='0'] pre.input").TextContent);
        Assert.Equal(attack, page.Find("li.text .assistant-text").TextContent);
        Assert.Equal(attack, page.Find("li[data-step='2'] pre.raw").TextContent);
        Assert.Empty(page.FindAll("img"));
        Assert.DoesNotContain("<img", page.Markup);
    }

    [Fact]
    public void Selecting_three_runs_in_the_comparison_renders_one_column_per_run_with_tools_turns_and_failures()
    {
        for (var id = 1; id <= 4; id++)
            _data.Runs.Add(new RunSummary(id, "001-t1-a", "builder", 1, id, id == 3 ? RunEndStatus.PermissionDenied : RunEndStatus.Finished,
                DateTimeOffset.Parse("2026-11-10T09:00:00Z").AddDays(id)));
        var page = _context.Render<RunsComparePage>(p => p.Add(x => x.Clock, new FixedClock(DateTimeOffset.Parse("2026-12-08T10:00:00Z"))));
        Assert.Equal("builder", page.Find("#agent").GetAttribute("value"));
        Assert.Empty(page.FindAll("input.pick"));

        page.Find("#month").Change("2026-11");
        Assert.Equal(4, page.FindAll("input.pick").Count);

        page.Find("input.pick[data-run='1']").Change(true);
        page.Find("input.pick[data-run='2']").Change(true);
        page.Find("input.pick[data-run='3']").Change(true);

        Assert.Equal([1L, 2L, 3L], _data.Compared[^1]);
        Assert.Equal(["1", "2", "3"], page.FindAll("table.compare thead th[data-run]").Select(th => th.GetAttribute("data-run")));
        Assert.Equal(["10", "20", "30"], page.FindAll("tr[data-row='turns'] td").Select(td => td.TextContent));
        Assert.Equal(["0", "1", "2"], page.FindAll("tr[data-row='failed-tool-calls'] td").Select(td => td.TextContent));
        Assert.Equal(["finished", "finished", "permission-denied"], page.FindAll("tr[data-row='end-status'] td").Select(td => td.TextContent));
        Assert.Equal(["2", "2", "3"], page.FindAll("tr[data-tool='Read'] td").Select(td => td.TextContent));
        Assert.Equal(["1", "0", "0"], page.FindAll("tr[data-tool='Bash'] td").Select(td => td.TextContent));

        page.Find("input.pick[data-run='2']").Change(false);
        Assert.Equal(["1", "3"], page.FindAll("table.compare thead th[data-run]").Select(th => th.GetAttribute("data-run")));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

// Ticket 35: the run pages behind the token cookie.
[Trait("Category", "Integration")]
public sealed class RunPageAccessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-run-page-").FullName;
    private readonly DashboardFactory _factory;

    public RunPageAccessTests() => _factory = new DashboardFactory(new JidotaPaths(_root), new FakeDashboardData());

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("/runs/1")]
    [InlineData("/runs")]
    public async Task The_run_page_without_the_cookie_is_401_and_with_it_200(string path)
    {
        using var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });
        var token = new LocalSecrets(new JidotaPaths(_root)).ReadApiToken()!;

        using var without = await client.GetAsync(path);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", $"{LocalApi.TokenCookie}={token}");
        using var with = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
        Assert.Equal(HttpStatusCode.OK, with.StatusCode);
    }
}
