using Bunit;
using Jidota.Data;
using Jidota.Jobs;
using Jidota.Web;
using Jidota.Web.Dashboard;
using Microsoft.Extensions.DependencyInjection;

namespace Jidota.Tests.Web;

/// <summary>The data of the Jobs view, faked: a board the test sets, and the live feed it pushes by hand.</summary>
internal sealed class FakeDashboardData : IJobsDashboardData
{
    public JobsBoard Board { get; set; } = JobsPageTests.Board([]);

    public Func<JobsBoard, Task>? Push { get; private set; }

    public Task<JobsBoard> GetBoardAsync(CancellationToken cancellationToken = default) => Task.FromResult(Board);

    public Task<JobDetail?> GetJobAsync(string jobId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Board.Jobs.FirstOrDefault(j => j.Id == jobId) is { } card
            ? new JobDetail(card, "main", $"factory/{jobId}", ["spec.md", "build.md"], [])
            : null);

    public Task<string?> ReadFileAsync(string jobId, string file, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>($"# {file}\n\n<b>not bold</b>");

    public IDisposable Subscribe(Func<JobsBoard, Task> onChange)
    {
        Push = onChange;
        return new Unsubscribe(() => Push = null);
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

/// <summary>The API client, faked: it records every call, and answers with <see cref="Answer"/>.</summary>
internal sealed class FakeApi : ILocalApiClient
{
    public List<(string Path, object? Body)> Calls { get; } = [];

    public Func<string, ApiCallResult> Answer { get; set; } = _ => new ApiCallResult(200, new ApiResponse("done", "done"));

    public Task<ApiCallResult> PostAsync(string path, object? body = null, CancellationToken cancellationToken = default)
    {
        Calls.Add((path, body));
        return Task.FromResult(Answer(path));
    }
}

// Ticket 33: the Jobs view rendered with bUnit against a fake data service and a fake API client.
[Trait("Category", "Unit")]
public sealed class JobsPageTests : IDisposable
{
    private readonly BunitContext _context = new();
    private readonly FakeDashboardData _data = new();
    private readonly FakeApi _api = new();

    public JobsPageTests()
    {
        _context.Services.AddSingleton<IJobsDashboardData>(_data);
        _context.Services.AddSingleton<ILocalApiClient>(_api);
    }

    public void Dispose() => _context.Dispose();

    internal static JobCard Card(string id, JobStage stage, string? reason = null, decimal? cost = null,
        IReadOnlyList<RoundChips>? rounds = null) =>
        new(id, "T1", "#41", "A ticket", "https://github.com/owner/specs/issues/41", "The spec", "https://github.com/owner/specs/issues/40",
            "https://github.com/owner/repo", stage, 1, reason, rounds ?? [], null, cost, DateTimeOffset.Parse("2026-12-08T10:00:00Z"));

    internal static JobsBoard Board(IReadOnlyList<JobCard> jobs, PauseState? pause = null, int running = 0, int limit = 3) =>
        new(jobs, new DashboardStatus(pause ?? new PauseState(null, null, null, null), false, running, limit, null));

    private IRenderedComponent<JobsPage> Render(params JobCard[] jobs)
    {
        _data.Board = Board(jobs);
        return _context.Render<JobsPage>();
    }

    private static string Job(string id) => $"[data-job='{id}']";

    [Fact]
    public void Clicking_cancel_shows_a_confirmation_and_confirming_calls_the_cancel_route()
    {
        var page = Render(Card("001-t1-a", JobStage.Build));

        page.Find($"{Job("001-t1-a")} button.cancel").Click();

        Assert.Contains("Cancel 001-t1-a?", page.Find($"{Job("001-t1-a")} .confirm").TextContent);
        Assert.Empty(_api.Calls);

        page.Find($"{Job("001-t1-a")} button.confirm-cancel").Click();

        var call = Assert.Single(_api.Calls);
        Assert.Equal("/api/jobs/001-t1-a/cancel", call.Path);
        Assert.Null(call.Body);
        Assert.Empty(page.FindAll(".confirm"));
    }

    [Fact]
    public void Dismissing_the_cancel_confirmation_calls_nothing()
    {
        var page = Render(Card("001-t1-a", JobStage.Review));

        page.Find($"{Job("001-t1-a")} button.cancel").Click();
        page.Find($"{Job("001-t1-a")} button.dismiss-cancel").Click();

        Assert.Empty(_api.Calls);
        Assert.Empty(page.FindAll(".confirm"));
    }

    [Fact]
    public void Rework_sends_the_typed_note_verbatim()
    {
        const string note = "  Keep `--force` out of the push.\n<b>Add</b> a test for the empty list.  ";
        var page = Render(Card("002-t2-b", JobStage.NeedsHuman, "rework rounds exhausted"));

        page.Find($"{Job("002-t2-b")} button.rework").Click();
        page.Find($"{Job("002-t2-b")} textarea.note").Input(note);
        page.Find($"{Job("002-t2-b")} button.send-rework").Click();

        var call = Assert.Single(_api.Calls);
        Assert.Equal("/api/jobs/002-t2-b/rework", call.Path);
        Assert.Equal(new ReworkBody(note), call.Body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n ")]
    public void Rework_with_an_empty_note_sends_nothing(string note)
    {
        var page = Render(Card("002-t2-b", JobStage.Blocked, "STATUS: BLOCKED"));

        page.Find($"{Job("002-t2-b")} button.rework").Click();
        page.Find($"{Job("002-t2-b")} textarea.note").Input(note);
        page.Find($"{Job("002-t2-b")} button.send-rework").Click();

        Assert.Empty(_api.Calls);
        Assert.Contains("The note is empty", page.Find($"{Job("002-t2-b")} .refusal").TextContent);
    }

    [Fact]
    public void Approve_is_shown_only_on_a_needs_human_card_and_calls_the_approve_route()
    {
        var page = Render(
            Card("001-t1-a", JobStage.Build),
            Card("002-t2-b", JobStage.NeedsHuman, "approver escalated"),
            Card("003-t3-c", JobStage.Blocked, "blocked"),
            Card("004-t4-d", JobStage.Pr),
            Card("005-t5-e", JobStage.Done));

        Assert.Single(page.FindAll("button.approve"));
        Assert.Empty(page.FindAll($"{Job("001-t1-a")} button.approve"));
        Assert.Empty(page.FindAll($"{Job("003-t3-c")} button.approve"));
        Assert.Empty(page.FindAll($"{Job("004-t4-d")} button.approve"));

        page.Find($"{Job("002-t2-b")} button.approve").Click();

        var call = Assert.Single(_api.Calls);
        Assert.Equal("/api/jobs/002-t2-b/approve", call.Path);
    }

    [Fact]
    public void Starting_a_ticket_the_API_refuses_with_422_shows_the_refusal_and_the_dependencies_not_Done()
    {
        _api.Answer = _ => new ApiCallResult(422, new ApiResponse("not-eligible", "dependencies not Done: T1 is Ready")
        {
            Dependencies =
            [
                new DependencyStatus("T1", "https://github.com/owner/specs/issues/41", "Ready"),
                new DependencyStatus("T2", "https://github.com/owner/specs/issues/42", "Done"),
            ],
        });
        var page = Render();

        page.Find("#start-target").Input("https://github.com/owner/specs/issues/43");
        page.Find("form.start").Submit();

        var call = Assert.Single(_api.Calls);
        Assert.Equal("/api/jobs", call.Path);
        Assert.Equal(new RunBody("https://github.com/owner/specs/issues/43"), call.Body);
        var refusal = page.Find(".start-result .refusal");
        Assert.Contains("dependencies not Done: T1 is Ready", refusal.TextContent);
        var dependency = Assert.Single(refusal.QuerySelectorAll("li.dependency"));
        Assert.Contains("T1", dependency.TextContent);
        Assert.Contains("Ready", dependency.TextContent);
    }

    [Fact]
    public void A_job_update_pushed_by_the_data_service_moves_the_card_from_build_to_review_without_a_reload()
    {
        var page = Render(Card("001-t1-a", JobStage.Build));
        Assert.Single(page.FindAll($"[data-column='build'] {Job("001-t1-a")}"));

        var verdicts = new RoundChips(1, false, [new ReviewerChip("security", Verdict.Pending), new ReviewerChip("code", Verdict.Pass)]);
        page.InvokeAsync(() => _data.Push!(Board([Card("001-t1-a", JobStage.Review, rounds: [verdicts])])));

        page.WaitForAssertion(() =>
        {
            Assert.Empty(page.FindAll($"[data-column='build'] {Job("001-t1-a")}"));
            var card = page.Find($"[data-column='review'] {Job("001-t1-a")}");
            Assert.Contains("code PASS", card.TextContent);
            Assert.Contains("security pending", card.TextContent);
        });
    }

    [Fact]
    public void Running_jobs_against_the_limit_and_a_quota_pause_are_rendered_from_the_status()
    {
        _data.Board = Board([], new PauseState(PauseReason.Quota, DateTimeOffset.Parse("2026-12-08T14:30:00Z"),
            new QuotaWarning(DateTimeOffset.Parse("2026-12-08T13:00:00Z"), 0.92, null, Holds: true), 0.9), running: 2, limit: 3);

        var page = _context.Render<JobsPage>();

        Assert.Equal("running 2 / 3", page.Find("#running").TextContent);
        Assert.Equal("paused: quota until 2026-12-08 14:30:00Z", page.Find("#pause").TextContent);
        Assert.Equal("quota warning at 2026-12-08 13:00:00Z: 92 % used, above the threshold: no new run starts",
            page.Find("#quota-warning").TextContent);
    }

    [Fact]
    public void An_auth_pause_is_rendered()
    {
        _data.Board = Board([], new PauseState(PauseReason.Auth, null, null, null));

        var page = _context.Render<JobsPage>();

        Assert.Equal("paused: auth", page.Find("#pause").TextContent);
    }

    [Fact]
    public void Jobs_that_wait_for_a_human_stand_out_with_their_reason_and_cost_is_labelled_as_an_estimate()
    {
        var page = Render(
            Card("002-t2-b", JobStage.NeedsHuman, "PR closed without merge", cost: 1.5m),
            Card("003-t3-c", JobStage.Blocked, "the ticket names no test project"),
            Card("004-t4-d", JobStage.Pr));

        var waiting = page.Find("[data-column='waiting']");
        Assert.Contains("PR closed without merge", waiting.QuerySelector(Job("002-t2-b"))!.QuerySelector(".reason")!.TextContent);
        Assert.Contains("the ticket names no test project", waiting.QuerySelector(Job("003-t3-c"))!.QuerySelector(".reason")!.TextContent);
        Assert.Null(waiting.QuerySelector(Job("004-t4-d")));
        Assert.Equal("cost so far: $1.50 (estimate)", page.Find($"{Job("002-t2-b")} .cost").TextContent);
    }

    [Fact]
    public void Opening_a_card_shows_its_job_files_as_text()
    {
        var page = Render(Card("001-t1-a", JobStage.Build));

        page.Find($"{Job("001-t1-a")} button.open").Click();

        var panel = page.Find("[data-panel='001-t1-a']");
        Assert.Equal(["spec.md", "build.md"], panel.QuerySelectorAll(".tabs button").Select(b => b.TextContent));
        // The last file is opened; its markdown and HTML are shown as text.
        var file = panel.QuerySelector("pre.file")!;
        Assert.Equal("# build.md\n\n<b>not bold</b>", file.TextContent);
        Assert.Empty(file.QuerySelectorAll("b"));
    }
}
