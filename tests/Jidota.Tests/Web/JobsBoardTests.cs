using System.Net;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Tests.Data;
using Jidota.Web;
using Jidota.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Jidota.Tests.Web;

// Ticket 33: the jobs query of the Jobs view, on a seeded database.
[Trait("Category", "Integration")]
public sealed class JobsBoardQueryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-board-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-08T08:00:00Z");

    private static Job NewJob(string id, JobStage stage, int minutes, string? reason = null) => new()
    {
        Id = id,
        TicketUrl = $"https://github.com/owner/specs/issues/{minutes + 100}",
        TicketId = "T" + minutes,
        Key = $"#{minutes + 100}",
        Title = "Ticket " + id,
        SpecUrl = "https://github.com/owner/specs/issues/40",
        SpecTitle = "The spec",
        CodeRepository = "https://github.com/owner/repo",
        StartBranch = "main",
        Branch = "factory/" + id,
        Worktree = "/worktrees/" + id,
        Stage = stage,
        Round = 1,
        Reason = reason,
        CreatedAt = T0.AddMinutes(minutes),
        UpdatedAt = T0.AddMinutes(minutes),
    };

    private static AgentRun Run(string jobId, string agent, Guid session, decimal? cost, int minutes, RunEndStatus end = RunEndStatus.Finished) => new()
    {
        JobId = jobId,
        Agent = agent,
        Round = 1,
        SessionId = session,
        TotalCostUsd = cost,
        StartRepository = "https://github.com/owner/repo",
        StartHead = "abc123",
        StartClean = true,
        EndStatus = end,
        StartedAt = T0.AddMinutes(minutes),
    };

    private async Task<JidotaDatabase> SeededAsync()
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        await database.InTransactionAsync((db, _) =>
        {
            db.Jobs.AddRange(
                NewJob("001-t1-created", JobStage.Created, 1),
                NewJob("002-t2-build", JobStage.Build, 2),
                NewJob("003-t3-rework", JobStage.Rework, 3),
                NewJob("004-t4-review", JobStage.Review, 4),
                NewJob("005-t5-approve", JobStage.Approve, 5),
                NewJob("006-t6-pr", JobStage.Pr, 6),
                NewJob("007-t7-human", JobStage.NeedsHuman, 7, "two rework rounds, still CHANGES"),
                NewJob("008-t8-blocked", JobStage.Blocked, 8, "STATUS: BLOCKED: no test project"),
                NewJob("009-t9-done", JobStage.Done, 9),
                NewJob("010-t10-cancelled", JobStage.Cancelled, 10));
            return Task.CompletedTask;
        });

        var builder = Guid.NewGuid();
        await database.InTransactionAsync((db, _) =>
        {
            db.ReviewRounds.AddRange(
                new ReviewRound
                {
                    JobId = "007-t7-human", Number = 1,
                    Verdicts = [new() { Reviewer = "security", Verdict = Verdict.Changes }, new() { Reviewer = "code", Verdict = Verdict.Pass }],
                },
                new ReviewRound
                {
                    JobId = "007-t7-human", Number = 2,
                    Verdicts = [new() { Reviewer = "security", Verdict = Verdict.Changes }, new() { Reviewer = "code", Verdict = Verdict.Pending }],
                });
            db.PullRequests.Add(new PullRequestRecord
            {
                JobId = "006-t6-pr", Host = PullRequestHost.GitHub, Number = 12, Url = "https://github.com/owner/repo/pull/12",
            });
            db.AgentRuns.AddRange(
                // The builder, its session resumed by a rework: 1.00, then 1.80 counted from the start of the session (§11).
                Run("007-t7-human", "builder", builder, 1.00m, 10),
                Run("007-t7-human", "security-reviewer", Guid.NewGuid(), 0.50m, 20),
                Run("007-t7-human", "builder", builder, 1.80m, 30),
                // A crashed run: no cost (§5).
                Run("007-t7-human", "code-reviewer", Guid.NewGuid(), null, 40, RunEndStatus.Crashed),
                Run("004-t4-review", "builder", Guid.NewGuid(), 0.25m, 10));
            return Task.CompletedTask;
        });
        return database;
    }

    [Fact]
    public async Task The_jobs_query_returns_cards_grouped_by_stage_with_reason_round_verdicts_and_cost_so_far()
    {
        var database = await SeededAsync();
        var query = new JobsBoardQuery(database, new JidotaPaths(_root));

        var board = new JobsBoard(await query.CardsAsync(),
            new DashboardStatus(new PauseState(null, null, null, null), false, 0, 3, null));

        Assert.Equal(["001-t1-created", "002-t2-build", "003-t3-rework"], board.In(BoardColumn.Build).Select(c => c.Id));
        Assert.Equal(["004-t4-review"], board.In(BoardColumn.Review).Select(c => c.Id));
        Assert.Equal(["005-t5-approve"], board.In(BoardColumn.Approve).Select(c => c.Id));
        Assert.Equal(["006-t6-pr"], board.In(BoardColumn.Pr).Select(c => c.Id));
        Assert.Equal(["009-t9-done"], board.In(BoardColumn.Done).Select(c => c.Id));
        Assert.Equal(["010-t10-cancelled"], board.In(BoardColumn.Cancelled).Select(c => c.Id));
        Assert.Equal(["007-t7-human", "008-t8-blocked"], board.Waiting.Select(c => c.Id));

        var human = board.Waiting[0];
        Assert.Equal("two rework rounds, still CHANGES", human.Reason);
        Assert.Equal("STATUS: BLOCKED: no test project", board.Waiting[1].Reason);
        Assert.Equal([1, 2], human.Rounds.Select(r => r.Number));
        Assert.Equal([new ReviewerChip("security", Verdict.Changes), new ReviewerChip("code", Verdict.Pass)], human.Rounds[0].Verdicts);
        Assert.Equal([new ReviewerChip("security", Verdict.Changes), new ReviewerChip("code", Verdict.Pending)], human.Rounds[1].Verdicts);
        // 1.00 + 0.50 + (1.80 - 1.00); the crashed run adds nothing.
        Assert.Equal(2.30m, human.CostSoFar);
        Assert.Equal(0.25m, board.In(BoardColumn.Review)[0].CostSoFar);
        Assert.Null(board.In(BoardColumn.Approve)[0].CostSoFar);
        Assert.Equal(new PullRequestLink(12, "https://github.com/owner/repo/pull/12", PullRequestState.Open), board.In(BoardColumn.Pr)[0].PullRequest);
    }

    [Fact]
    public async Task A_job_opens_with_its_runs_their_own_cost_and_its_job_files()
    {
        var database = await SeededAsync();
        var paths = new JidotaPaths(_root);
        var folder = JobFiles.JobFolder(paths, "007-t7-human");
        Directory.CreateDirectory(Path.Combine(folder, "round-2"));
        Directory.CreateDirectory(Path.Combine(folder, "round-1"));
        foreach (var file in new[] { "decision.md", "build.md", "spec.md", "round-2/review-code.md", "round-1/review-security.md", "round-1/review-code.md", "system-builder.md" })
            await File.WriteAllTextAsync(Path.Combine(folder, file), "# " + file);

        var detail = await new JobsBoardQuery(database, paths).JobAsync("007-t7-human");

        Assert.NotNull(detail);
        Assert.Equal(["spec.md", "build.md", "round-1/review-code.md", "round-1/review-security.md", "round-2/review-code.md", "decision.md"], detail.Files);
        Assert.Equal([1.00m, 0.50m, 0.80m, null], detail.Runs.Select(r => r.Cost));
        Assert.Equal(RunEndStatus.Crashed, detail.Runs[3].EndStatus);
        Assert.Null(await new JobsBoardQuery(database, paths).JobAsync("999-t9-unknown"));
    }

    [Fact]
    public async Task The_live_feed_pushes_the_board_again_when_a_job_moves_from_build_to_review()
    {
        var database = await SeededAsync();
        var instance = Substitute.For<IInstanceControl>();
        instance.StatusAsync(Arg.Any<CancellationToken>())
            .Returns(new InstanceStatus(new PauseState(null, null, null, null), false, [], 1, 3, null));
        var data = new JobsDashboardData(new JobsBoardQuery(database, new JidotaPaths(_root)), instance, new JidotaPaths(_root),
            NullLogger<JobsDashboardData>.Instance);
        var boards = new System.Collections.Concurrent.BlockingCollection<JobsBoard>();

        using (data.Subscribe(board =>
        {
            boards.Add(board);
            return Task.CompletedTask;
        }))
        {
            Assert.True(boards.TryTake(out var first, TimeSpan.FromSeconds(10)));
            Assert.Contains(first.In(BoardColumn.Build), c => c.Id == "002-t2-build");

            await database.TransitionAsync(new JobTransition { JobId = "002-t2-build", To = JobStage.Review, Round = 1 });

            Assert.True(boards.TryTake(out var moved, TimeSpan.FromSeconds(10)));
            Assert.DoesNotContain(moved.In(BoardColumn.Build), c => c.Id == "002-t2-build");
            Assert.Contains(moved.In(BoardColumn.Review), c => c.Id == "002-t2-build");
            // Nothing changed since: nothing pushed.
            Assert.False(boards.TryTake(out _, JobsDashboardData.RefreshInterval * 2));
        }
    }
}

// Ticket 33: what the job panel may read, and the cost of each run.
[Trait("Category", "Unit")]
public sealed class JobFileListTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-files-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Only_a_listed_job_file_is_read()
    {
        var paths = new JidotaPaths(_root);
        var folder = JobFiles.JobFolder(paths, "001-t1-a");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "build.md"), "STATUS: DONE");
        await File.WriteAllTextAsync(Path.Combine(folder, "system-builder.md"), "the system prompt");
        await File.WriteAllTextAsync(Path.Combine(paths.Root, "secrets.json"), "{}");

        Assert.Equal("STATUS: DONE", await JobFileList.ReadAsync(paths, "001-t1-a", "build.md"));
        Assert.Null(await JobFileList.ReadAsync(paths, "001-t1-a", "system-builder.md"));
        Assert.Null(await JobFileList.ReadAsync(paths, "001-t1-a", "../../secrets.json"));
        Assert.Null(await JobFileList.ReadAsync(paths, "../jidota", "secrets.json"));
    }

    [Fact]
    public void A_resumed_run_costs_its_total_minus_the_previous_run_of_its_session()
    {
        var session = Guid.NewGuid();
        var t = DateTimeOffset.Parse("2026-12-08T08:00:00Z");

        var costs = RunCosts.Of([
            new RunCosts.Run(1, session, 1.00m, t),
            new RunCosts.Run(2, Guid.NewGuid(), 0.40m, t.AddMinutes(1)),
            new RunCosts.Run(3, session, null, t.AddMinutes(2)),
            new RunCosts.Run(4, session, 2.50m, t.AddMinutes(3)),
        ]);

        Assert.Equal(1.00m, costs[1]);
        Assert.Equal(0.40m, costs[2]);
        Assert.Null(costs[3]);
        Assert.Equal(1.50m, costs[4]);
    }
}

/// <summary>The instance's web pipeline in a test server: the token check, the API, and the dashboard over a fake data service.</summary>
internal sealed class DashboardFactory(JidotaPaths paths, IJobsDashboardData data) : WebApplicationFactory<ApiToken>
{
    protected override IHostBuilder CreateHostBuilder() =>
        new HostBuilder().ConfigureWebHost(web => web
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddSingleton(paths);
                services.AddSingleton(new LocalSecrets(paths));
                services.AddSingleton(LocalApiTests.Config);
                services.AddLocalApi();
                services.AddDashboard();
                services.AddSingleton(Substitute.For<IHumanActions>());
                services.AddSingleton(Substitute.For<IInstanceControl>());
                // The fakes win over the registrations of AddDashboard: the last one is the one resolved.
                services.AddSingleton(data);
                services.AddSingleton<ISpendingData>(new FakeSpendingData());
                services.AddSingleton<IRunData>(new FakeRunData());
            })
            .Configure(app => app.UseLocalApiAndDashboard()));
}

// Ticket 33: the dashboard page behind the token cookie, and its text encoded.
[Trait("Category", "Integration")]
public sealed class DashboardPageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-dashboard-").FullName;
    private readonly FakeDashboardData _data = new();
    private readonly DashboardFactory _factory;

    public DashboardPageTests()
    {
        _factory = new DashboardFactory(new JidotaPaths(_root), _data);
    }

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private (HttpClient Client, string Token) Started()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        return (client, new LocalSecrets(new JidotaPaths(_root)).ReadApiToken()!);
    }

    private static HttpRequestMessage Page(string path, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null)
            request.Headers.Add("Cookie", $"{LocalApi.TokenCookie}={cookie}");
        return request;
    }

    [Fact]
    public async Task The_page_without_the_cookie_is_401_and_with_it_200()
    {
        var (client, token) = Started();
        using (client)
        {
            using var without = await client.SendAsync(Page("/"));
            using var wrong = await client.SendAsync(Page("/", "wrong"));
            using var with = await client.SendAsync(Page("/", token));

            Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.Equal(HttpStatusCode.OK, with.StatusCode);
            Assert.Contains("running 0 / 3", await with.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task The_spending_page_without_the_cookie_is_401_and_with_it_200()
    {
        var (client, token) = Started();
        using (client)
        {
            using var without = await client.SendAsync(Page("/spending"));
            using var with = await client.SendAsync(Page("/spending", token));

            Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
            Assert.Equal(HttpStatusCode.OK, with.StatusCode);
            var html = await with.Content.ReadAsStringAsync();
            Assert.Contains("an estimate, not a bill", html);
            Assert.Contains("href=\"spending\"", html);
        }
    }

    [Fact]
    public async Task The_dashboard_url_of_jidota_status_opens_the_page_and_sets_the_cookie()
    {
        var (client, token) = Started();
        using (client)
        {
            using var response = await client.SendAsync(Page($"/?{LocalApi.TokenQuery}={Uri.EscapeDataString(token)}"));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains(response.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith($"{LocalApi.TokenCookie}=", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_ticket_title_holding_a_script_appears_encoded_in_the_HTML()
    {
        _data.Board = JobsPageTests.Board([
            JobsPageTests.Card("001-t1-a", JobStage.NeedsHuman, reason: "<img src=x onerror=alert(2)>") with { Title = "<script>alert(1)</script>" },
        ]);
        var (client, token) = Started();
        using (client)
        {
            using var response = await client.SendAsync(Page("/", token));
            var html = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
            Assert.DoesNotContain("<script>alert(1)</script>", html);
            Assert.Contains("&lt;img src=x onerror=alert(2)&gt;", html);
            Assert.DoesNotContain("<img src=x", html);
        }
    }
}
